using System.Net;
using System.Net.Sockets;
using System.IO;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using QuickFix.Logger;
using QuickFix.Util;

namespace QuickFix;

public class SocketReader : IDisposable
{
    public const int BUF_SIZE = 4096;
    private readonly byte[] _readBuffer = new byte[BUF_SIZE];
    private readonly Parser _parser = new();
    private Session? _qfSession;
    private Stream _stream;
    private readonly CancellationTokenSource _readCancellationTokenSource = new();
    private readonly TcpClient _tcpClient;
    private readonly ClientHandlerThread _responder;
    private readonly AcceptorSocketDescriptor? _acceptorDescriptor;
    private readonly ILogger _nonSessionLog;
    private readonly SocketSettings _settings;
    private readonly IQuickFixLoggerFactory _loggerFactory;

    private ILogger UnconditionalLogger => _qfSession?.Log ?? _nonSessionLog;

    /// <summary>
    /// Keep a task for handling async read
    /// </summary>
    private Task<int>? _currentReadTask;

    internal SocketReader(
        TcpClient tcpClient,
        SocketSettings settings,
        ClientHandlerThread responder,
        AcceptorSocketDescriptor? acceptorDescriptor,
        IQuickFixLoggerFactory loggerFactory)
    {
        _tcpClient = tcpClient;
        _responder = responder;
        _acceptorDescriptor = acceptorDescriptor;
        _settings = settings;
        _loggerFactory = loggerFactory;
        _stream = tcpClient.GetStream();
        _nonSessionLog = loggerFactory.CreateNonSessionLogger<SocketReader>();
    }

    // FP Enhancement: 2026-12-20 — the SSL handshake runs on the client's own thread, with a time limit. It used to run in
    // the constructor, inside the acceptor's accept callback, where one silent client stopped every other from connecting.
    /// <summary>Do the SSL handshake, if SSL is on. Call before the first <see cref="Read"/>.</summary>
    /// <param name="stop">Ends the handshake early.</param>
    internal void Secure(CancellationToken stop)
    {
        if (!_settings.UseSSL)
            return;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        EndPoint? endpoint = null;
        try
        {
            endpoint = _tcpClient.Client.RemoteEndPoint;
            // Closing the socket is what ends a blocked handshake.
            using CancellationTokenRegistration registration = limit.Token.Register(_tcpClient.Close);
            limit.CancelAfter(_settings.SslHandshakeTimeout);
            _stream = Transport.StreamFactory.CreateServerStream(_tcpClient, _settings, _loggerFactory);
            limit.Token.ThrowIfCancellationRequested();
        }
        catch (Exception e)
        {
            if (!stop.IsCancellationRequested)
                _nonSessionLog.Log(LogLevel.Error, e, "Disconnecting {Endpoint}: the SSL handshake {Outcome}", endpoint,
                    limit.IsCancellationRequested ? $"did not finish within {_settings.SslHandshakeTimeout}" : "failed");
            throw;
        }
    }

    public void Read()
    {
        if (_disposed)
            return;

        try
        {
            int bytesRead = ReadSome(_readBuffer, 1000);
            if (bytesRead > 0)
                _parser.AddToStream(new ReadOnlySpan<byte>(_readBuffer, 0, bytesRead));
            else
                _qfSession?.Next();

            ProcessStream();
        }
        catch (MessageParseError e)
        {
            if (_disposed)
                return;
            HandleExceptionInternal(_qfSession, e);
        }
        catch (Exception e)
        {
            if (_disposed)
                return;
            HandleExceptionInternal(_qfSession, e);
            throw;
        }
    }

    /// <summary>
    /// Reads data from the network into the specified buffer.
    /// It will wait up to the specified number of milliseconds for data to arrive,
    /// if no data has arrived after the specified number of milliseconds then the function returns 0
    /// </summary>
    /// <param name="buffer">The buffer.</param>
    /// <param name="timeoutMilliseconds">The timeout milliseconds.</param>
    /// <returns>The number of bytes read into the buffer</returns>
    /// <exception cref="System.Net.Sockets.SocketException">On connection reset</exception>
    protected virtual int ReadSome(byte[] buffer, int timeoutMilliseconds)
    {
        // NOTE: THIS FUNCTION IS (nearly) EXACTLY THE SAME AS THE ONE IN SocketInitiatorThread.
        // Any changes made here should also be performed there.
        try {
            // Begin read if it is not already started
            _currentReadTask ??= _stream.ReadAsync(buffer, 0, buffer.Length, _readCancellationTokenSource.Token);

            if (_currentReadTask.Wait(timeoutMilliseconds)) {
                // Dispose/nullify currentReadTask *before* retrieving .Result.
                //   Accessing .Result can throw an exception, so we need to reset currentReadTask
                //   first, to set us up for the next read even if an exception is thrown.
                Task<int>? request = _currentReadTask;
                _currentReadTask = null;

                int bytesRead = request.Result; // (As mentioned above, this can throw an exception!)
                if (0 == bytesRead)
                    throw new SocketException(Convert.ToInt32(SocketError.Shutdown));

                return bytesRead;
            }

            return 0;
        }
        catch (AggregateException ex) // Timeout
        {
            _currentReadTask = null;
            if (ex.InnerException is OperationCanceledException) {
                // Nothing read 
                return 0;
            }

            IOException? ioException = ex.InnerException as IOException;
            SocketException? inner = ioException?.InnerException as SocketException;
            if (inner is not null && inner.SocketErrorCode == SocketError.TimedOut) {
                // Nothing read 
                return 0;
            }

            if (inner is not null) {
                throw inner; //rethrow SocketException part (which we have exception logic for)
            }

            throw; //rethrow original exception
        }
    }

    private void OnMessageFound(string msg)
    {
        try
        {
            if (_qfSession is null)
            {
                _qfSession = Session.LookupSession(Message.GetReverseSessionId(msg));
                if (_qfSession is null || IsUnknownSession(_qfSession.SessionID))
                {
                    _qfSession = null;
                    _nonSessionLog.Log(LogLevel.Error,
                        "ERROR: Disconnecting; received message for unknown session: {Message}", msg);
                    DisconnectClient();
                    return;
                }

                if (_qfSession.HasResponder)
                {
                    _qfSession.Log.Log(LogLevel.Information, LogEventIds.IncomingMessage, "{Message}",
                        LogAssist.RedactSensitiveFields(
                            msg, _qfSession.RedactFieldsInLogs, _qfSession.RedactionLogText));
                    _qfSession.Log.Log(LogLevel.Error,
                        "Multiple logons/connections for this session are not allowed ({Endpoint})",
                        _tcpClient.Client.RemoteEndPoint);
                    _qfSession = null;
                    DisconnectClient();
                    return;
                }

                if (!TryAttach(_qfSession))
                {
                    _qfSession = null;
                    DisconnectClient();
                    return;
                }

                _qfSession.Log.Log(LogLevel.Information,
                    "{SessionId} Socket Reader {ReaderId} accepting session {AcceptedSessionId} from {Endpoint}",
                    _qfSession.SessionID, GetHashCode(), _qfSession.SessionID, _tcpClient.Client.RemoteEndPoint);
                _qfSession.SetResponder(_responder);
            }

            try
            {
                // FP Enhancement: 2026-06-01 — Log each incoming message type at Information so receipt is visible in ACA log streams (QF/n FileLog output does not surface there).
                string msgType;
                try
                {
                    msgType = Message.GetMsgType(msg);
                }
                catch (Exception)
                {
                    msgType = "unknown";
                }
                _qfSession.Log.Log(LogLevel.Information, LogEventIds.IncomingMessage,
                    "Incoming {MsgType} on {SessionId}", msgType, _qfSession.SessionID);
                _qfSession.NextFrom(_responder, msg);
            }
            catch (Exception e)
            {
                _qfSession.Log.Log(LogLevel.Error, e, "Error on Session '{SessionId}': {Exception}",
                    _qfSession.SessionID, e);
            }
        }
        /*
         * TODO: Are these catches reachable?  I don't think they are!
         *       The only line that could throw them is _qfSession.Next above,
         *       but it has its own catch.
         */
        catch (InvalidMessage e)
        {
            HandleBadMessage(msg, e);
        }
        catch (MessageParseError e)
        {
            HandleBadMessage(msg, e);
        }
    }

    // FP Enhancement: 2026-12-17 — a session has one reader at a time. The thread of a dropped connection may still be
    // handling its last message; that message is finished and counted before the peer can log on again.
    private static readonly TimeSpan PreviousReaderWait = TimeSpan.FromSeconds(5);

    private bool TryAttach(Session session)
    {
        if (!session.TryAttachReader(_responder, PreviousReaderWait))
        {
            session.Log.Log(LogLevel.Error,
                "Refusing a connection from {Endpoint}: the previous connection's last message is still being processed",
                _tcpClient.Client.RemoteEndPoint);
            return false;
        }

        // The engine may have stopped, or the session been removed, during the wait.
        if (!_responder.IsShutdownRequested && ReferenceEquals(Session.LookupSession(session.SessionID), session))
            return true;

        session.DetachReader(_responder);
        return false;
    }

    /// <summary>Let another connection work for the session. Call when this reader's thread has finished with it.</summary>
    internal void Detach()
    {
        if (_qfSession is null)
            return;

        try
        {
            // The thread can be stopped while its connection is still the session's. Left there, the session would refuse
            // every later connection.
            if (_qfSession.IsConnectedTo(_responder))
                _qfSession.Disconnect("Connection closed");
        }
        catch (Exception e)
        {
            // Nothing above this thread would catch a second failure, such as a log that is already disposed.
            try { _qfSession.Log.Log(LogLevel.Error, e, "Error while closing the connection: {Message}", e.Message); }
            catch { }
        }
        finally
        {
            _qfSession.DetachReader(_responder);
        }
    }

    protected void HandleBadMessage(string msg, Exception e)
    {
        try
        {
            if (Fields.MsgType.LOGON.Equals(Message.GetMsgType(msg)))
            {
                UnconditionalLogger.Log(LogLevel.Error, e, "ERROR: Invalid LOGON message, disconnecting: {Message}",
                    e.Message);
                DisconnectClient();
            }
            else
            {
                UnconditionalLogger.Log(LogLevel.Error, e, "ERROR: Invalid message: {Message}", e.Message);
            }
        }
        catch (InvalidMessage)
        { }
    }

    protected bool ReadMessage(out string msg)
    {
        try
        {
            return _parser.ReadFixMessage(out msg);
        }
        catch (MessageParseError)
        {
            msg = "";
            throw;
        }
    }

    protected void ProcessStream()
    {
        while (ReadMessage(out var msg))
            OnMessageFound(msg);
    }

    protected void DisconnectClient()
    {
        Dispose();
    }

    private bool IsUnknownSession(SessionID sessionId)
    {
        return _acceptorDescriptor is not null
            && !_acceptorDescriptor.GetAcceptedSessions().Any(kv => kv.Key.Equals(sessionId));
    }

    private void HandleExceptionInternal(Session? quickFixSession, Exception cause) {
        bool disconnectNeeded = false;

        Exception realCause = cause;

        // Unwrap socket exceptions from IOException in order for code below to work
        if (realCause is IOException && realCause.InnerException is SocketException)
            realCause = realCause.InnerException;

        string? reason;
        switch (realCause) {
            case SocketException:
            {
                if (quickFixSession is not null && quickFixSession.IsEnabled)
                    reason = "Socket exception (" + _tcpClient.Client.RemoteEndPoint + "): " + cause.Message;
                else
                    reason = "Socket (" + _tcpClient.Client.RemoteEndPoint + "): " + cause.Message;
                disconnectNeeded = true;
                break;
            }
            case MessageParseError:
            {
                reason = "Protocol handler exception: " + cause;
                if (quickFixSession is null)
                    disconnectNeeded = true;
                break;
            }
            default:
                reason = cause.ToString();
                break;
        }

        UnconditionalLogger.Log(LogLevel.Error, realCause, "SocketReader Error: {Reason}", reason);

        if (disconnectNeeded)
        {
            // FP Enhancement: 2026-12-17 — a connection that was already dropped keeps the reason it was dropped for.
            if (quickFixSession is not null && quickFixSession.IsConnectedTo(_responder))
                quickFixSession.Disconnect(reason);
            else
                DisconnectClient();
        }
    }

    public int Send(string data)
    {
        using ValueDisposable _ = CharEncoding.GetBytes(data, out ReadOnlySpan<byte> rawData);
        _stream.Write(rawData);

        return rawData.Length;
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private bool _disposed = false;
    protected virtual void Dispose(bool disposing)
    {
        if (_disposed) return;
        if (disposing)
        {
            // FP Enhancement: 2026-06-01 — Cancel before waiting; dispose CTS only after the in-flight ReadAsync unwinds to prevent ObjectDisposedException killing the reader thread.
            _readCancellationTokenSource.Cancel();

            // FP Enhancement: 2026-12-24 — a log that throws must not leave this method. It runs as the client's thread
            // ends, where nothing above catches: when the acceptor had already closed its logs, the
            // ObjectDisposedException ended the process, and the connection below was never closed.
            try
            {
                if (_currentReadTask is { IsCompleted: false })
                    _nonSessionLog.Log(LogLevel.Warning,
                        "SocketReader: disposing with an in-flight ReadAsync; cancelling gracefully (ObjectDisposedException would have killed the reader thread without this fix).");
            }
            catch (Exception) { }

            try
            {
                if (_currentReadTask is not null)
                {
                    bool completed = _currentReadTask.ContinueWith(_ => { }).Wait(1000);
                    if (completed && _currentReadTask.IsCompleted)
                    {
                        _currentReadTask.Dispose();
                    }
                    _currentReadTask = null;
                }
            }
            catch (Exception ex)
            {
                try { _nonSessionLog.Log(LogLevel.Warning, ex, "SocketReader: error during current read task cleanup."); }
                catch (Exception) { }
            }

            _readCancellationTokenSource.Dispose();

            _stream.Dispose();
            _tcpClient.Close();

            // FP Enhancement: 2026-06-02 — Shutdown the responder thread immediately on disposal to prevent tight loop of ObjectDisposedException
            _responder.Shutdown("SocketReader disposed");
        }
        _disposed = true;
    }
    ~SocketReader() => Dispose(false);
}

