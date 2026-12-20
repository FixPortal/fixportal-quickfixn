using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Transport;

namespace UnitTests;

/// <summary>An acceptor must not let a client that stalls in the SSL handshake hold up anything else.</summary>
[TestFixture]
public class AcceptorSslHandshakeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Reports when the engine begins a handshake, and when it gets a message for an unknown session.</summary>
    private sealed class EngineLog : IQuickFixLoggerFactory, ILogger
    {
        public TaskCompletionSource HandshakeStarted { get; } = new();
        public ManualResetEventSlim MayContinue { get; } = new(initialState: true);
        public TaskCompletionSource<string> UnknownSession { get; } = new();

        public ILogger CreateSessionLogger(SessionID sessionId) => this;

        public ILogger CreateNonSessionLogger<T>()
        {
            if (typeof(T) == typeof(SslStreamFactory))
            {
                HandshakeStarted.TrySetResult();
                MayContinue.Wait(Limit);
            }
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string text = formatter(state, exception);
            if (text.Contains("unknown session"))
                UnknownSession.TrySetResult(text);
        }
    }

    private EngineLog _logs = null!;
    private string _certificatePath = "unset";
    private ThreadedSocketReactor? _reactor;

    [SetUp]
    public void SetUp()
    {
        _logs = new EngineLog();
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate =
            request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        _certificatePath = Path.Join(TestContext.CurrentContext.TestDirectory, $"acceptor-ssl-{Guid.NewGuid():N}.pfx");
        File.WriteAllBytes(_certificatePath, certificate.Export(X509ContentType.Pfx, "pw"));
    }

    [TearDown]
    public void TearDown()
    {
        _reactor?.Shutdown();
        File.Delete(_certificatePath);
    }

    private SocketSettings CreateSettings(TimeSpan? handshakeTimeout = null)
    {
        var ssl = new SettingsDictionary();
        ssl.SetString(SessionSettings.SSL_CERTIFICATE, _certificatePath);
        ssl.SetString(SessionSettings.SSL_CERTIFICATE_PASSWORD, "pw");
        ssl.SetBool(SessionSettings.SSL_REQUIRE_CLIENT_CERTIFICATE, false);
        ssl.SetBool(SessionSettings.SSL_VALIDATE_CERTIFICATES, false);
        var settings = new SocketSettings();
        settings.Configure(ssl);
        if (handshakeTimeout is not null)
            settings.SslHandshakeTimeout = handshakeTimeout.Value;
        return settings;
    }

    private void StartReactor(TimeSpan? handshakeTimeout = null)
    {
        _reactor = new ThreadedSocketReactor(
            new IPEndPoint(IPAddress.Loopback, 0), CreateSettings(handshakeTimeout), acceptorSocketDescriptor: null, _logs);
        _reactor.Start();
    }

    private TcpClient Connect(TcpListener listener)
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        client.ReceiveTimeout = (int)Limit.TotalMilliseconds;
        return client;
    }

    /// <summary>Connects a client that never sends anything, and waits until the engine is in its handshake.</summary>
    private TcpClient ConnectSilentClient()
    {
        TcpClient client = Connect(_reactor!.Listener);
        Assert.That(_logs.HandshakeStarted.Task.Wait(Limit), Is.True, "the handshake never started");
        return client;
    }

    [Test]
    public void SilentClientDoesNotStopAnotherClientFromConnecting()
    {
        StartReactor();
        using TcpClient silent = ConnectSilentClient();
        using TcpClient client = Connect(_reactor!.Listener);
        using var ssl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);

        Assert.That(ssl.AuthenticateAsClientAsync("localhost").Wait(Limit), Is.True, "the handshake never finished");

        // No such session exists. The engine can only say so once it has read the message through SSL.
        var logon = new QuickFix.FIX44.Logon();
        logon.Header.SetField(new SenderCompID("NOBODY"));
        logon.Header.SetField(new TargetCompID("NOWHERE"));
        ssl.Write(Encoding.ASCII.GetBytes(logon.ConstructString()));
        Assert.That(_logs.UnknownSession.Task.Wait(Limit), Is.True, "the engine never read the Logon");
        Assert.That(_logs.UnknownSession.Task.Result, Does.Contain("NOBODY"));
    }

    [Test]
    public void SilentClientIsDisconnectedWhenItsTimeIsUp()
    {
        StartReactor(handshakeTimeout: TimeSpan.FromMilliseconds(100));
        using TcpClient silent = ConnectSilentClient();

        Assert.That(silent.GetStream().Read(new byte[1]), Is.Zero);
    }

    [Test]
    public void SilentClientIsDisconnectedWhenTheAcceptorStopsAccepting()
    {
        // Sessions are logged out between StopAccepting and Shutdown. A client must not finish its handshake then and log on.
        StartReactor(handshakeTimeout: TimeSpan.FromHours(1));
        using TcpClient silent = ConnectSilentClient();

        _reactor!.StopAccepting();

        Assert.That(silent.GetStream().Read(new byte[1]), Is.Zero);
    }

    [Test]
    public void ClientCanExitWhileShutdownWaitsForAnother()
    {
        StartReactor(handshakeTimeout: TimeSpan.FromHours(1));
        _logs.MayContinue.Reset();
        using TcpClient stuck = ConnectSilentClient();
        using var unused = new TcpClient();
        unused.Connect((IPEndPoint)_reactor!.Listener.LocalEndpoint);
        using var exiting = new ClientHandlerThread(unused, 999, new SocketSettings(), null, _logs);
        try
        {
            Task shutdown = Task.Run(_reactor.Shutdown);
            Assert.That(
                SpinWait.SpinUntil(() => _reactor.ReactorState == ThreadedSocketReactor.State.SHUTDOWN_REQUESTED, Limit), Is.True);

            _reactor.OnClientHandlerThreadExited(this, new ClientHandlerThread.ExitedEventArgs(exiting));

            Assert.That(_reactor.ReactorState, Is.EqualTo(ThreadedSocketReactor.State.SHUTDOWN_REQUESTED),
                "the exiting client had to wait until Shutdown was over");
            _logs.MayContinue.Set();
            Assert.That(shutdown.Wait(Limit), Is.True, "Shutdown never finished");
        }
        finally
        {
            _logs.MayContinue.Set();
        }
    }

    [Test]
    public void ShutdownEndsTheHandshakeWithoutDispose()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient silent = Connect(listener);
        using TcpClient accepted = listener.AcceptTcpClient();
        using var handler = new ClientHandlerThread(
            accepted, 1, CreateSettings(TimeSpan.FromHours(1)), null, _logs);
        var exited = new TaskCompletionSource();
        handler.Exited += (_, _) => exited.SetResult();
        handler.Start();
        Assert.That(_logs.HandshakeStarted.Task.Wait(Limit), Is.True, "the handshake never started");

        handler.Shutdown("test");

        Assert.That(exited.Task.Wait(Limit), Is.True, "the client's thread should end without being disposed");
    }
}
