using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;

namespace UnitTests;

/// <summary>An acceptor must not let a client that stalls in the SSL handshake hold up anything else.</summary>
[TestFixture]
public class AcceptorSslHandshakeTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>Waits for the engine to report a message for an unknown session.</summary>
    private sealed class UnknownSessionLog : IQuickFixLoggerFactory, ILogger
    {
        public TaskCompletionSource<string> UnknownSession { get; } = new();

        public ILogger CreateSessionLogger(SessionID sessionId) => this;
        public ILogger CreateNonSessionLogger<T>() => this;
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

    private UnknownSessionLog _logs = null!;
    private string _certificatePath = "unset";
    private TcpListener _listener = null!;
    private ThreadedSocketReactor? _reactor;

    [SetUp]
    public void SetUp()
    {
        _logs = new UnknownSessionLog();
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate =
            request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        _certificatePath = Path.Join(TestContext.CurrentContext.TestDirectory, $"acceptor-ssl-{Guid.NewGuid():N}.pfx");
        File.WriteAllBytes(_certificatePath, certificate.Export(X509ContentType.Pfx, "pw"));

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _reactor?.Shutdown();
        _listener.Dispose();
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

    private TcpClient Connect()
    {
        var client = new TcpClient();
        client.Connect((IPEndPoint)_listener.LocalEndpoint);
        client.ReceiveTimeout = (int)Limit.TotalMilliseconds;
        return client;
    }

    /// <summary>Connects a client that never starts its handshake. The reactor goes on to accept from the listener.</summary>
    private TcpClient ConnectSilentClient()
    {
        TcpClient client = Connect();
        IAsyncResult accept = TaskToAsyncResult.Begin(
            Task.FromResult(_listener.AcceptTcpClient()), callback: null, _listener);
        Task callback = Task.Run(() => _reactor!.AcceptTcpClientCallback(accept, start: 1));
        Assert.That(callback.Wait(Limit), Is.True, "accepting the client should not wait for its handshake");
        return client;
    }

    [Test]
    public void SilentClientDoesNotStopAnotherClientFromConnecting()
    {
        StartReactor();
        using TcpClient silent = ConnectSilentClient();
        using TcpClient client = Connect();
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
    public void SilentClientIsDisconnectedByShutdown()
    {
        StartReactor(handshakeTimeout: TimeSpan.FromHours(1));
        using TcpClient silent = ConnectSilentClient();

        _reactor!.Shutdown();

        Assert.That(silent.GetStream().Read(new byte[1]), Is.Zero);
    }

    [Test]
    public void StopRequestEndsTheHandshake()
    {
        using TcpClient silent = Connect();
        using TcpClient accepted = _listener.AcceptTcpClient();
        using var handler = new ClientHandlerThread(
            accepted, 1, CreateSettings(TimeSpan.FromHours(1)), null, _logs);
        var exited = new TaskCompletionSource();
        handler.Exited += (_, _) => exited.SetResult();
        handler.Start();

        handler.Shutdown("test");

        Assert.That(exited.Task.Wait(Limit), Is.True, "the client's thread should end without being disposed");
    }
}
