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

    [Test]
    public void ClientAcceptedDuringShutdownIsDisconnected()
    {
        int port = OccupyAPort();
        _tcpListener!.Stop();
        using var loggers = new HeldAcceptLoggerFactory();
        var reactor = new ThreadedSocketReactor(
            new IPEndPoint(IPAddress.Loopback, port), new SocketSettings(), acceptorSocketDescriptor: null, loggers);
        reactor.Start();
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, port);
        Assert.That(loggers.Accepting.Wait(TimeSpan.FromSeconds(30)), Is.True, "the connection was never accepted");

        reactor.Shutdown();
        loggers.Release.Set();

        client.ReceiveTimeout = 10_000;
        Assert.That(client.GetStream().Read(new byte[1]), Is.Zero, "the client should see the connection close");
    }

    [Test]
    public void ListenerClosedBeforeTheNextAcceptDoesNotThrow()
    {
        // The callback runs on a pool thread, so an exception that leaves it ends the process.
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        closed.Stop();
        var reactor = new ThreadedSocketReactor(
            new IPEndPoint(IPAddress.Loopback, 0), new SocketSettings(), acceptorSocketDescriptor: null,
            new LogFactoryAdapter(new NullLogFactory()));
        reactor.Start();
        try
        {
            Assert.DoesNotThrow(() => reactor.AcceptTcpClientCallback(new TaskCompletionSource(closed).Task));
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
