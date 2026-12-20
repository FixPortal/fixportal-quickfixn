using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using QuickFix.Logger;

namespace QuickFix.Transport;

/// <summary>
/// StreamFactory is responsible for initiating <see cref="T:System.IO.Stream"/> for communication.
/// If any SSL setup is required it is performed here
/// </summary>
internal static class StreamFactory
{
    private static Socket? CreateTunnelThruProxy(
        string destIp, int destPort, string destHostName, CancellationToken cancellationToken)
    {
        string destUriWithPort = $"{destIp}:{destPort}";
        UriBuilder uriBuilder = new UriBuilder(destUriWithPort);
        Uri destUri = uriBuilder.Uri;
        IWebProxy webProxy = WebRequest.DefaultWebProxy ?? WebRequest.GetSystemWebProxy();

        try
        {
            if (webProxy.IsBypassed(destUri))
                return null;
        }
        catch (PlatformNotSupportedException)
        {
            // .NET Core doesn't support IWebProxy.IsBypassed
            // (because .NET Core doesn't have access to Windows-specific services, of course)
            return null;
        }

        Uri? proxyUri = webProxy.GetProxy(destUri);
        if (proxyUri is null)
            return null;

        IPAddress[] proxyEntry = Dns.GetHostAddresses(proxyUri.Host);
        int iPort = proxyUri.Port;
        IPAddress address = proxyEntry.First(a => a.AddressFamily == AddressFamily.InterNetwork);
        IPEndPoint proxyEndPoint = new IPEndPoint(address, iPort);
        Socket socketThruProxy = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        // FP Enhancement: 2026-08-06 — closing the connecting socket makes synchronous setup cancellable.
        using CancellationTokenRegistration registration = cancellationToken.Register(socketThruProxy.Dispose);
        socketThruProxy.Connect(proxyEndPoint);

        string proxyMsg = $"CONNECT {destHostName}:{destPort} HTTP/1.1\nHost: {destHostName}:{destPort}\n\n";
        byte[] buffer = Encoding.ASCII.GetBytes(proxyMsg);
        socketThruProxy.Send(buffer, buffer.Length, 0);

        // A single Socket.Receive can return fewer bytes than the response actually contains
        // (TCP is a byte stream, not message-based) -- a status line split across two reads would
        // otherwise be misread as a truncated/failing one. Read until the header terminator
        // (\r\n\r\n) is seen, or the buffer fills, and parse only the bytes actually received
        // (a fixed-size buffer left zero-padded by a short read must not leak into the parse).
        byte[] responseBuffer = new byte[4096];
        int totalRead = 0;
        while (totalRead < responseBuffer.Length)
        {
            int read = socketThruProxy.Receive(responseBuffer, totalRead, responseBuffer.Length - totalRead, SocketFlags.None);
            if (read == 0)
                break;
            totalRead += read;
            if (Encoding.ASCII.GetString(responseBuffer, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }
        string data = Encoding.ASCII.GetString(responseBuffer, 0, totalRead);

        // Only the HTTP status line's status code decides success. A whole-response substring
        // search for "200" would also match "200" appearing anywhere in a non-success response's
        // body (e.g. an error message that happens to mention an unrelated code). Any 2xx status
        // is a successful CONNECT per RFC 9110 -- some proxies use 201/204, not only 200.
        string statusLine = data.Split(["\r\n", "\n"], StringSplitOptions.None)[0];
        string[] statusLineParts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool success = statusLineParts.Length >= 2
            && statusLineParts[1].Length == 3
            && statusLineParts[1][0] == '2'
            && char.IsDigit(statusLineParts[1][1])
            && char.IsDigit(statusLineParts[1][2]);

        if (!success)
        {
            // Pre-existing leak, widened by this change: this path is now reached by more
            // failure responses (any non-"200" status line), so the socket must be closed
            // here rather than left for the caller, which never gets a reference to it.
            socketThruProxy.Dispose();
            throw new ApplicationException(
                $"Connection failed to {destUriWithPort} through proxy server {proxyUri}.");
        }

        return socketThruProxy;
    }

    /// <summary>
    /// Connect to the specified endpoint and return a stream that can be used to communicate with it. (for initiator)
    /// </summary>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="settings">The socket settings.</param>
    /// <param name="loggerFactory"></param>
    /// <param name="cancellationToken">Cancels connection and authentication setup.</param>
    /// <returns>an opened and initiated stream which can be read and written to</returns>
    internal static Stream CreateClientStream(
        IPEndPoint endpoint,
        SocketSettings settings,
        IQuickFixLoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        Socket? socket = null;

        if (!settings.SocketIgnoreProxy)
        {
            if (settings.ServerCommonName is null) {
                throw new ConfigError(
                    $"{SessionSettings.SOCKET_IGNORE_PROXY}=Y needs {SessionSettings.SSL_SERVERNAME} to be set");
            }
            // If system has configured a proxy for this config, use it.
            socket = CreateTunnelThruProxy(
                endpoint.Address.ToString(), endpoint.Port, settings.ServerCommonName, cancellationToken);
        }

        // No proxy.  Set up a regular socket.
        if (socket is null)
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.NoDelay = settings.SocketNodelay;
            if (settings.SocketReceiveBufferSize.HasValue)
            {
                socket.ReceiveBufferSize = settings.SocketReceiveBufferSize.Value;
            }
            if (settings.SocketSendBufferSize.HasValue)
            {
                socket.SendBufferSize = settings.SocketSendBufferSize.Value;
            }
        }

        using CancellationTokenRegistration registration = cancellationToken.Register(socket.Dispose);
        // FP Enhancement: 2026-08-23 — the socket gains an owner only at NetworkStream(socket,
        // true) below; a throw from Connect or the timeout setters (the COMMON path against a
        // down host) would leak one handle per retry until the finalizer (adversarial review, Low).
        try
        {
            if (!socket.Connected)
                socket.Connect(endpoint);

            if (settings.SocketReceiveTimeout.HasValue)
            {
                socket.ReceiveTimeout = settings.SocketReceiveTimeout.Value;
            }
            if (settings.SocketSendTimeout.HasValue)
            {
                socket.SendTimeout = settings.SocketSendTimeout.Value;
            }
        }
        catch
        {
            socket.Dispose();
            throw;
        }

        Stream stream = new NetworkStream(socket, true);
        try
        {
            return settings.UseSSL
                ? new SslStreamFactory(settings, loggerFactory).CreateClientStreamAndAuthenticate(stream)
                : stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Initiate communication to the remote client and return a stream that can be used to communicate with it. (for acceptor)
    /// </summary>
    /// <param name="tcpClient">The TCP client.</param>
    /// <param name="settings">The socket settings.</param>
    /// <param name="loggerFactory"></param>
    /// <param name="cancellationToken">Cancels an SSL handshake.</param>
    /// <returns>an opened and initiated stream which can be read and written to</returns>
    /// <exception cref="System.ArgumentException">tcp client must be connected in order to get stream;tcpClient</exception>
    internal static Stream CreateServerStream(
        TcpClient tcpClient, SocketSettings settings, IQuickFixLoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (tcpClient.Connected == false)
            throw new ArgumentException("tcp client must be connected in order to get stream", nameof(tcpClient));

        Stream stream = tcpClient.GetStream();
        if (settings.UseSSL)
        {
            stream = new SslStreamFactory(settings, loggerFactory).CreateServerStreamAndAuthenticate(stream, cancellationToken);
        }

        return stream;
    }
}
