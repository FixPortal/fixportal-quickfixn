using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using QuickFix.Logger;

namespace QuickFix;

// TODO v2.0 - consider changing to internal

/// <summary>
/// Handles incoming connections on a single endpoint. When a socket connection
/// is accepted, a ClientHandlerThread is created to handle the connection
/// </summary>
public class ThreadedSocketReactor
{
    public enum State { RUNNING, SHUTDOWN_REQUESTED, SHUTDOWN_COMPLETE }

    public State ReactorState => _state;

    /// <summary>
    /// Gets a value indicating whether this instance is running.
    /// </summary>
    /// <value>
    /// <c>true</c> if this instance is running; otherwise, <c>false</c>.
    /// </value>
    public bool IsRunning => ReactorState == State.RUNNING;

    private readonly object _sync = new ();
    private State _state = State.SHUTDOWN_COMPLETE;
    private long _nextClientId = 0;
    private readonly Dictionary<long, ClientHandlerThread> _clientThreads = new ();
    private readonly TcpListener _tcpListener;
    private readonly SocketSettings _socketSettings;
    private readonly AcceptorSocketDescriptor? _acceptorSocketDescriptor;
    private readonly ILogger _nonSessionLog;
    private readonly IQuickFixLoggerFactory _loggerFactory;

    internal ThreadedSocketReactor(
        IPEndPoint serverSocketEndPoint,
        SocketSettings socketSettings,
        AcceptorSocketDescriptor? acceptorSocketDescriptor,
        IQuickFixLoggerFactory loggerFactory)
    {
        _socketSettings = socketSettings;
        _tcpListener = new TcpListener(serverSocketEndPoint);
        _acceptorSocketDescriptor = acceptorSocketDescriptor;
        _loggerFactory = loggerFactory;
        _nonSessionLog = loggerFactory.CreateNonSessionLogger<ThreadedSocketReactor>();
    }

    public void Start()
    {
        lock (_sync)
        {
            if( State.SHUTDOWN_COMPLETE == _state )
            {
                try
                {
                    _tcpListener.Start();
                    _state = State.RUNNING;
                    _tcpListener.BeginAcceptTcpClient(AcceptTcpClientCallback, _tcpListener);
                }
                catch (Exception e) {
                    _nonSessionLog.Log(LogLevel.Error, e, "Error starting listener");
                    throw;
                }
            }
        }
    }

    public void StopAccepting()
    {
        lock (_sync)
        {
            if (IsRunning)
            {
                try
                {
                    _state = State.SHUTDOWN_REQUESTED;
                    _tcpListener.Server.Close();
                    _tcpListener.Stop();
                }
                catch (Exception e)
                {
                    _nonSessionLog.Log(LogLevel.Error, e, "Error while closing server socket");
                }
            }
        }
    }

    public void Shutdown()
    {
        lock (_sync)
        {
            if (ReactorState != State.SHUTDOWN_COMPLETE)
            {
                try
                {
                    if (ReactorState == State.RUNNING)
                    {
                        _state = State.SHUTDOWN_REQUESTED;
                        _tcpListener.Server.Close();
                        _tcpListener.Stop();
                    }
                    ShutdownClientHandlerThreads();
                }
                catch (Exception e)
                {
                    _nonSessionLog.Log(LogLevel.Error, e, "Error while closing server socket");
                }
            }
        }
    }

    internal void AcceptTcpClientCallback( IAsyncResult ar )
    {
        TcpListener listener = (TcpListener)ar.AsyncState!;
        TcpClient? client = null;
        try
        {
            client = listener.EndAcceptTcpClient(ar);

            // If socket is in process of shutting down then a client may
            // still be able to connect until it has shutdown
            // but really we don't want to do anything with the connection.
            // FP Enhancement: 2026-12-19 — close it; a client that is only ignored stays connected.
            if (!IsRunning)
            {
                client.Dispose();
                return;
            }
            ApplySocketOptions(client, _socketSettings);
            ClientHandlerThread t = new ClientHandlerThread(
                client, _nextClientId++, _socketSettings, _acceptorSocketDescriptor, _loggerFactory);
            t.Exited += OnClientHandlerThreadExited;
            lock (_sync)
            {
                // FP Enhancement: 2026-12-19 — StopAccepting or Shutdown can run while this connection is being accepted (an SSL
                // handshake happens above). Nothing would close a client registered after that, so drop it.
                if (!IsRunning)
                {
                    t.Dispose();
                    return;
                }
                _clientThreads.Add(t.Id, t);
                // FIXME set the client thread's exception handler here
                t.Start();
            }
        }
        catch (Exception e)
        {
            client?.Dispose();
            if (IsRunning)
                _nonSessionLog.Log(LogLevel.Error, e, "Error accepting connection");
        }
        if( IsRunning )
        {
            // FP Enhancement: 2026-12-19 — the listener can be closed after the check above, and an exception that leaves this
            // pool-thread callback ends the process. Not done under _sync: the next callback, and its SSL handshake, can run
            // inside this call, and would then block StopAccepting and Shutdown.
            try
            {
                listener.BeginAcceptTcpClient( AcceptTcpClientCallback, listener );
            }
            catch (Exception e) // the type depends on how far the close had got
            {
                if (IsRunning)
                    _nonSessionLog.Log(LogLevel.Error, e, "Error accepting the next connection");
            }
        }
    }


    internal void OnClientHandlerThreadExited(object sender, ClientHandlerThread.ExitedEventArgs e)
    {
        lock(_sync)
        {
            if(_clientThreads.TryGetValue(e.ClientHandlerThread.Id, out var t))
            {
                _clientThreads.Remove(t.Id);
                t.Dispose();
            }
        }
    }

    /// <summary>
    /// Apply socket options from settings
    /// </summary>
    /// <param name="client"></param>
    /// <param name="socketSettings"></param>
    public static void ApplySocketOptions(TcpClient client, SocketSettings socketSettings)
    {
        client.LingerState = new LingerOption(false, 0);
        client.NoDelay = socketSettings.SocketNodelay;
        if (socketSettings.SocketReceiveBufferSize.HasValue)
        {
            client.ReceiveBufferSize = socketSettings.SocketReceiveBufferSize.Value;
        }
        if (socketSettings.SocketSendBufferSize.HasValue)
        {
            client.SendBufferSize = socketSettings.SocketSendBufferSize.Value;
        }
        if (socketSettings.SocketReceiveTimeout.HasValue)
        {
            client.ReceiveTimeout = socketSettings.SocketReceiveTimeout.Value;
        }
        if (socketSettings.SocketSendTimeout.HasValue)
        {
            client.SendTimeout = socketSettings.SocketSendTimeout.Value;
        }
    }

    private void ShutdownClientHandlerThreads()
    {
        lock (_sync)
        {
            if (State.SHUTDOWN_COMPLETE != _state)
            {
                foreach (ClientHandlerThread t in _clientThreads.Values)
                {
                    t.Exited -= OnClientHandlerThreadExited;
                    t.Shutdown("reactor is shutting down");
                    try
                    {
                        t.Join();
                    }
                    catch (Exception e)
                    {
                        _nonSessionLog.Log(LogLevel.Error, e, "Error shutting down");
                    }
                    t.Dispose();
                }
                _clientThreads.Clear();
                _state = State.SHUTDOWN_COMPLETE;
            }
        }
    }
}
