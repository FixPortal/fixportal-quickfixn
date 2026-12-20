using NUnit.Framework;
using QuickFix;
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuickFix.Logger;

namespace UnitTests;

[TestFixture]
public class ThreadedSocketReactorTests
{
    static TcpListener? _tcpListener;

    private int OccupyAPort()
    {
        Random random = new();
        for (int i = 0; i < 10; i++)
        {
            try
            {
                int randomPort = random.Next(5000, 6000);
                _tcpListener = new TcpListener(IPAddress.Loopback, randomPort);
                _tcpListener.Start();

                return randomPort;
            }
            catch { }
        }

        throw new Exception("Could not occupy a port in 10 attempts");
    }

    static StringWriter GetStdOut()
    {
        var stringWriter = new StringWriter();
        Console.SetOut(stringWriter);
        return stringWriter;
    }

    [Test]
    public void TestStartOnBusyPort()
    {
        var port = OccupyAPort();

        var settings = new SocketSettings();
        var testingObject = new ThreadedSocketReactor(
            new IPEndPoint(IPAddress.Loopback, port),
            settings,
            acceptorSocketDescriptor: null,
            new LogFactoryAdapter(new ScreenLogFactory(true, true, true)));

        var stdOut = GetStdOut();
        var ex = Assert.Throws<SocketException>(delegate { testingObject.Start(); })!;

        Assert.That(stdOut.ToString(), Does.StartWith("<event> Error starting listener"));
        Assert.That(ex.SocketErrorCode, Is.EqualTo(SocketError.AddressAlreadyInUse));
    }

    /// <summary>Holds the accept callback while it builds the client handler.</summary>
    private sealed class HeldAcceptLoggerFactory : IQuickFixLoggerFactory, IDisposable
    {
        public ManualResetEventSlim Accepting { get; } = new();
        public ManualResetEventSlim Release { get; } = new();

        public ILogger CreateSessionLogger(SessionID sessionId) => NullLogger.Instance;

        public ILogger CreateNonSessionLogger<T>()
        {
            if (typeof(T) == typeof(SocketReader))
            {
                Accepting.Set();
                Release.Wait(TimeSpan.FromSeconds(30));
            }
            return NullLogger.Instance;
        }

        public void Dispose()
        {
            Accepting.Dispose();
            Release.Dispose();
        }
    }

    private static ThreadedSocketReactor CreateReactor(SocketSettings settings, IQuickFixLoggerFactory loggers) =>
        new(new IPEndPoint(IPAddress.Loopback, 0), settings, acceptorSocketDescriptor: null, loggers);

    private static LogFactoryAdapter NoLogs() => new(new NullLogFactory());

    /// <summary>A finished accept of the connected client, as the reactor's listener would pass it to the callback.</summary>
    private static IAsyncResult AcceptOne(ThreadedSocketReactor reactor, TcpClient client)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        return TaskToAsyncResult.Begin(Task.FromResult(listener.AcceptTcpClient()), callback: null, reactor.Listener);
    }

    private static void AssertDisconnected(TcpClient client)
    {
        client.ReceiveTimeout = 10_000;
        Assert.That(client.GetStream().Read(new byte[1]), Is.Zero, "the client should see the connection close");
    }

    [Test]
    public void ClientAcceptedDuringShutdownIsDisconnected()
    {
        using var loggers = new HeldAcceptLoggerFactory();
        using var client = new TcpClient();
        var reactor = CreateReactor(new SocketSettings(), loggers);
        reactor.Start();
        IAsyncResult accept = AcceptOne(reactor, client);

        Task callback = Task.Run(() => reactor.AcceptTcpClientCallback(accept));
        Assert.That(loggers.Accepting.Wait(TimeSpan.FromSeconds(30)), Is.True, "the connection was never accepted");
        bool stopped = Task.Run(reactor.Shutdown).Wait(TimeSpan.FromSeconds(20));
        loggers.Release.Set();
        Assert.That(stopped, Is.True, "Shutdown must not wait for a logger factory, which can be user code");
        Assert.That(callback.Wait(TimeSpan.FromSeconds(30)), Is.True, "the callback never finished");

        AssertDisconnected(client);
    }

    [Test]
    public void ClientWhoseCallbackRunsAfterShutdownIsDisconnected()
    {
        using var client = new TcpClient();
        var reactor = CreateReactor(new SocketSettings(), NoLogs());
        reactor.Start();
        IAsyncResult accept = AcceptOne(reactor, client);
        reactor.Shutdown();

        reactor.AcceptTcpClientCallback(accept);

        AssertDisconnected(client);
    }

    [Test]
    public void CallbackFromBeforeARestartIsIgnored()
    {
        using var client = new TcpClient();
        var reactor = CreateReactor(new SocketSettings(), NoLogs());
        reactor.Start();
        IAsyncResult accept = AcceptOne(reactor, client);
        reactor.Shutdown();
        reactor.Start();
        try
        {
            // Taking the client would also begin a second accept, beside the one from the restart.
            reactor.AcceptTcpClientCallback(accept);

            AssertDisconnected(client);
        }
        finally
        {
            reactor.Shutdown();
        }
    }

    [Test]
    public void ClientThatCannotBeSetUpIsDisconnected()
    {
        using var client = new TcpClient();
        // SSL without a certificate fails before the handshake starts.
        var ssl = new SettingsDictionary();
        ssl.SetBool(SessionSettings.SSL_ENABLE, true);
        var settings = new SocketSettings();
        settings.Configure(ssl);
        var reactor = CreateReactor(settings, NoLogs());
        reactor.Start();
        try
        {
            reactor.AcceptTcpClientCallback(AcceptOne(reactor, client));

            AssertDisconnected(client);
        }
        finally
        {
            reactor.Shutdown();
        }
    }

    [Test]
    public void ListenerClosedBeforeTheNextAcceptDoesNotThrow()
    {
        // The callback runs on a pool thread, so an exception that leaves it ends the process.
        var reactor = CreateReactor(new SocketSettings(), NoLogs());
        reactor.Start();
        reactor.Listener.Stop();
        IAsyncResult accept = TaskToAsyncResult.Begin(
            Task.FromException<TcpClient>(new ObjectDisposedException(nameof(TcpListener))), callback: null, reactor.Listener);
        try
        {
            Assert.DoesNotThrow(() => reactor.AcceptTcpClientCallback(accept));
        }
        finally
        {
            reactor.Shutdown();
        }
    }

    [TearDown]
    public void TearDown() {
        _tcpListener?.Stop();
    }
}
