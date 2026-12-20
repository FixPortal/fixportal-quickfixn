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

    /// <summary>Connects a client and returns the finished accept, as the listener would pass it to the callback.</summary>
    private static IAsyncResult AcceptOne(TcpListener listener, TcpClient client)
    {
        listener.Start();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        return TaskToAsyncResult.Begin(Task.FromResult(listener.AcceptTcpClient()), callback: null, listener);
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
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var client = new TcpClient();
        IAsyncResult accept = AcceptOne(listener, client);
        var reactor = CreateReactor(new SocketSettings(), loggers);
        reactor.Start();

        Task callback = Task.Run(() => reactor.AcceptTcpClientCallback(accept, start: 1));
        Assert.That(loggers.Accepting.Wait(TimeSpan.FromSeconds(30)), Is.True, "the connection was never accepted");
        var shutdown = new Thread(reactor.Shutdown);
        shutdown.Start();
        // Shutdown waits for the callback, or has finished if nothing makes it wait.
        Assert.That(SpinWait.SpinUntil(
            () => (shutdown.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0,
            TimeSpan.FromSeconds(30)), Is.True);
        loggers.Release.Set();
        Assert.That(callback.Wait(TimeSpan.FromSeconds(30)), Is.True, "the callback never finished");
        Assert.That(shutdown.Join(TimeSpan.FromSeconds(30)), Is.True, "Shutdown never finished");

        AssertDisconnected(client);
    }

    [Test]
    public void ClientWhoseCallbackRunsAfterShutdownIsDisconnected()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var client = new TcpClient();
        IAsyncResult accept = AcceptOne(listener, client);
        var reactor = CreateReactor(new SocketSettings(), NoLogs());
        reactor.Start();
        reactor.Shutdown();

        reactor.AcceptTcpClientCallback(accept, start: 1);

        AssertDisconnected(client);
    }

    [Test]
    public void CallbackFromBeforeARestartIsIgnored()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var client = new TcpClient();
        IAsyncResult accept = AcceptOne(listener, client);
        var reactor = CreateReactor(new SocketSettings(), NoLogs());
        reactor.Start();
        reactor.Shutdown();
        reactor.Start();
        try
        {
            // Taking the client would also begin a second accept, beside the one from the restart.
            reactor.AcceptTcpClientCallback(accept, start: 1);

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
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var client = new TcpClient();
        IAsyncResult accept = AcceptOne(listener, client);
        // SSL without a certificate fails before the handshake starts.
        var ssl = new SettingsDictionary();
        ssl.SetBool(SessionSettings.SSL_ENABLE, true);
        var settings = new SocketSettings();
        settings.Configure(ssl);
        var reactor = CreateReactor(settings, NoLogs());
        reactor.Start();
        try
        {
            reactor.AcceptTcpClientCallback(accept, start: 1);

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
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        closed.Stop();
        IAsyncResult accept = TaskToAsyncResult.Begin(
            Task.FromException<TcpClient>(new ObjectDisposedException(nameof(TcpListener))), callback: null, closed);
        var reactor = CreateReactor(new SocketSettings(), NoLogs());
        reactor.Start();
        try
        {
            Assert.DoesNotThrow(() => reactor.AcceptTcpClientCallback(accept, start: 1));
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
