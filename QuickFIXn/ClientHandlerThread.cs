using System.Net.Sockets;
using System.Threading;
using System;
using QuickFix.Logger;

namespace QuickFix;

/// <summary>
/// Created by a ThreadedSocketReactor to handle a client connection.
/// Each ClientHandlerThread has a SocketReader which reads
/// from the socket.
/// </summary>
internal class ClientHandlerThread : IResponder, IDisposable
{
    internal class ExitedEventArgs : EventArgs
    {
        public ClientHandlerThread ClientHandlerThread { get; private set; }

        public ExitedEventArgs(ClientHandlerThread clientHandlerThread)
        {
            ClientHandlerThread = clientHandlerThread;
        }
    }

    internal delegate void ExitedEventHandler(object sender, ExitedEventArgs e);
    internal event ExitedEventHandler? Exited;

    public long Id { get; private set; }

    private Thread? _thread = null;
    private volatile bool _isShutdownRequested = false;
    // Not disposed: Shutdown can be called after Dispose, and without a timer there is nothing to release.
    private readonly CancellationTokenSource _stopHandshake = new();
    private readonly SocketReader _socketReader;

    internal ClientHandlerThread(
        TcpClient tcpClient,
        long clientId,
        SocketSettings socketSettings,
        AcceptorSocketDescriptor? acceptorDescriptor,
        IQuickFixLoggerFactory loggerFactory
    ) {
        Id = clientId;
        _socketReader = new SocketReader(tcpClient, socketSettings, this, acceptorDescriptor, loggerFactory);
    }

    public void Start()
    {
        _thread = new Thread(Run);
        _thread.Start();
    }

    public void Shutdown(string reason)
    {
        // TODO - need the reason param?
        _isShutdownRequested = true;
        CancelHandshake();
    }

    /// <summary>Disconnect the client if it has not finished its SSL handshake; otherwise do nothing.</summary>
    internal void CancelHandshake() => _stopHandshake.Cancel();

    public void Join()
    {
        if (_thread is null)
            return;
        if (_thread.IsAlive)
            _thread.Join(5000);
        _thread = null;
    }

    internal bool IsShutdownRequested => _isShutdownRequested;

    private void Run()
    {
        try
        {
            _socketReader.Secure(_stopHandshake.Token);
        }
        catch (Exception e)
        {
            Shutdown(e.Message);
        }

        while (!_isShutdownRequested)
        {
            try
            {
                _socketReader.Read();
            }
            catch (Exception e)
            {
                Shutdown(e.Message);
            }
        }

        _socketReader.Detach();
        OnExited();
    }

    private void OnExited() {
        Exited?.Invoke(this, new ExitedEventArgs(this));
    }

    #region Responder Members

    public bool Send(string data)
    {
        return _socketReader.Send(data) > 0;
    }

    public void Disconnect()
    {
        Shutdown("Disconnected");
    }

    #endregion

    ~ClientHandlerThread() => Dispose(false);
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
            _socketReader.Dispose();
        }
        _disposed = true;
    }
}
