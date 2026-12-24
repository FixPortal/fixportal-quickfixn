using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;
using Microsoft.Extensions.Logging;
using QuickFix.Logger;
using QuickFix.Store;

namespace QuickFix;

/// <summary>
/// Acceptor implementation - with threads
/// Creates a ThreadedSocketReactor for every listening endpoint.
/// </summary>
public class ThreadedSocketAcceptor : IAcceptor
{
    private const int TenSecondsInTicks = 10000;

    private readonly Dictionary<SessionID, Session> _sessions = new();
    private readonly SessionSettings _settings;
    private readonly Dictionary<IPEndPoint, AcceptorSocketDescriptor> _socketDescriptorForAddress = new();
    private readonly SessionFactory _sessionFactory;
    private bool _disposed = false;
    // Set when Dispose begins and read under _sync: from then on nothing may be started or added. _disposed is read
    // with it, because Dispose(false), which a subclass can call, sets only that one.
    private bool _disposing = false;
    private readonly object _sync = new();
    private readonly IQuickFixLoggerFactory _qfLoggerFactory;
    private readonly LogFactoryAdapter? _logFactoryAdapter;

    // FP Enhancement: 2026-09-01 — expose the optional durable outbound journal through acceptor construction.
    /// <summary>
    /// Create a ThreadedSocketAcceptor (with a legacy ILogFactory)
    /// </summary>
    /// <param name="application"></param>
    /// <param name="storeFactory"></param>
    /// <param name="settings"></param>
    /// <param name="logFactory">If null, a NullQuickFixLoggerFactory (which produces no logs) will be used.</param>
    /// <param name="messageFactory">If null, a DefaultMessageFactory will be created (using settings parameters)</param>
    /// <param name="wireTap">Optional observer for raw FIX wire traffic.</param>
    /// <param name="outboundSendJournal">Optional durable journal for outbound FIX frames.</param>
    public ThreadedSocketAcceptor(
        IApplication application,
        IMessageStoreFactory storeFactory,
        SessionSettings settings,
        ILogFactory? logFactory = null,
        IMessageFactory? messageFactory = null,
        IFixWireTap? wireTap = null,
        IOutboundSendJournal? outboundSendJournal = null)
        : this(
            application,
            storeFactory,
            settings,
            logFactory is null ? NullQuickFixLoggerFactory.Instance : new LogFactoryAdapter(logFactory),
            messageFactory,
            wireTap,
            outboundSendJournal)
    { }

    /// <summary>
    /// Create a ThreadedSocketAcceptor
    /// </summary>
    /// <param name="application"></param>
    /// <param name="storeFactory"></param>
    /// <param name="settings"></param>
    /// <param name="loggerFactory">If null, a NullQuickFixLoggerFactory (which produces no logs) will be used.</param>
    /// <param name="messageFactory">If null, a DefaultMessageFactory will be created (using settings parameters)</param>
    /// <param name="wireTap">Optional observer for raw FIX wire traffic.</param>
    /// <param name="outboundSendJournal">Optional durable journal for outbound FIX frames.</param>
    public ThreadedSocketAcceptor(
        IApplication application,
        IMessageStoreFactory storeFactory,
        SessionSettings settings,
        ILoggerFactory? loggerFactory = null,
        IMessageFactory? messageFactory = null,
        IFixWireTap? wireTap = null,
        IOutboundSendJournal? outboundSendJournal = null)
        : this(
            application,
            storeFactory,
            settings,
            loggerFactory is null
                ? NullQuickFixLoggerFactory.Instance
                : new MelQuickFixLoggerFactory(loggerFactory),
            messageFactory,
            wireTap,
            outboundSendJournal)
    { }

    private ThreadedSocketAcceptor(
        IApplication application,
        IMessageStoreFactory storeFactory,
        SessionSettings settings,
        IQuickFixLoggerFactory qfLoggerFactory,
        IMessageFactory? messageFactory = null,
        IFixWireTap? wireTap = null,
        IOutboundSendJournal? outboundSendJournal = null)
    {
        if (qfLoggerFactory is LogFactoryAdapter lfa)
        {
            // LogFactoryAdapter is only ever created in the constructor marked obsolete, which means we own it and
            // must save a ref to it so we can dispose it later. Any other loggerFactory is owned by someone else
            // so we'll leave the dispose up to them. This should be removed eventually together with the old ILog
            // and ILogFactory.
            _logFactoryAdapter = lfa;
        }
        IMessageFactory mf = messageFactory ?? new DefaultMessageFactory();
        _settings = settings;
        _sessionFactory = new SessionFactory(application, storeFactory, qfLoggerFactory, mf, wireTap, outboundSendJournal);
        _qfLoggerFactory = qfLoggerFactory;

        try
        {
            foreach (SessionID sessionId in settings.GetSessions())
            {
                SettingsDictionary dict = settings.Get(sessionId);
                CreateSession(sessionId, dict);
            }
        }
        catch (Exception e)
        {
            // FP Enhancement: 2026-12-23 — release the sessions created before the failure. The caller never
            // receives this acceptor, so nothing else can: they stayed registered, with their stores and logs
            // open, and on Windows a second acceptor over the same store then failed on the locked files. These
            // are the release steps of Dispose(true), repeated here because that method is virtual: called from
            // this constructor it would run a subclass's override before the subclass's own constructor.
            // The session whose creation failed is not in _sessions: SessionFactory.Create and the Session
            // constructor release it themselves.
            try
            {
                _ = DisposeSessions(); // a failure to close a session is not reported, like the rest of this release
                _sessions.Clear();
                _logFactoryAdapter?.Dispose();
            }
            catch (Exception)
            {
                // A failed release must not replace the error that is reported below.
            }

            throw new ConfigError(e.Message, e);
        }
    }

    #region Private Methods

    private AcceptorSocketDescriptor GetAcceptorSocketDescriptor(SettingsDictionary dict)
    {
        int port = Convert.ToInt32(dict.GetLong(SessionSettings.SOCKET_ACCEPT_PORT));
        SocketSettings socketSettings = new SocketSettings();

        IPEndPoint socketEndPoint;
        if (dict.Has(SessionSettings.SOCKET_ACCEPT_HOST))
        {
            string host = dict.GetString(SessionSettings.SOCKET_ACCEPT_HOST);

            if (IPAddress.TryParse(host, out IPAddress? parsedAddr) && IsAnyIpAddress(host))
            {
                socketEndPoint = new IPEndPoint(parsedAddr, port);
            }
            else
            {
                IPAddress[] addrs = Dns.GetHostAddresses(host);
                socketEndPoint = new IPEndPoint(addrs[0], port);
                // Set hostname (if it is not already configured)
                socketSettings.ServerCommonName ??= host;
            }
        }
        else
        {
            socketEndPoint = new IPEndPoint(IPAddress.Any, port);
        }

        socketSettings.Configure(dict);

        if (!_socketDescriptorForAddress.TryGetValue(socketEndPoint, out var descriptor))
        {
            descriptor = new AcceptorSocketDescriptor(socketEndPoint, socketSettings, _qfLoggerFactory);
            _socketDescriptorForAddress[socketEndPoint] = descriptor;
        }

        return descriptor;
    }

    /// <summary>
    /// Checks if the host address is the "any" address in either IPv4 (0.0.0.0) or IPv6 (::)
    /// </summary>
    /// <param name="host"></param>
    /// <returns></returns>
    private static bool IsAnyIpAddress(string host)
    {
        return IPAddress.TryParse(host, out IPAddress? address) &&
               (address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.IPv6Any));
    }

    /// <summary>
    /// Create session, either at start-up or as an ad-hoc operation
    /// </summary>
    /// <param name="sessionId">ID of new session</param>
    /// <param name="dict">config settings for new session</param>
    /// <returns>true if session added successfully, false if session already exists or is not an acceptor</returns>
    private bool CreateSession(SessionID sessionId, SettingsDictionary dict)
    {
        lock (_sync)
        {
            if (!_sessions.ContainsKey(sessionId))
            {
                string connectionType = dict.GetString(SessionSettings.CONNECTION_TYPE);
                if ("acceptor" == connectionType)
                {
                    int descriptors = _socketDescriptorForAddress.Count;
                    AcceptorSocketDescriptor descriptor = GetAcceptorSocketDescriptor(dict);
                    bool isNewDescriptor = _socketDescriptorForAddress.Count > descriptors;
                    Session? session = null;
                    try
                    {
                        session = _sessionFactory.Create(sessionId, dict);
                        descriptor.AcceptSession(session);
                        _sessions[sessionId] = session;

                        // start SocketReactor if it was created via AddSession call
                        // and if acceptor is already started
                        if (IsStarted && !_disposed)
                        {
                            descriptor.SocketReactor.Start();
                        }
                    }
                    catch
                    {
                        // FP Enhancement: 2026-12-23 — a session whose listener could not start stayed added and
                        // registered, with its store open, while the caller was told that the add had failed.
                        if (session is not null)
                        {
                            descriptor.RemoveSession(sessionId);
                            _sessions.Remove(sessionId);
                            try { session.Dispose(); }
                            catch (Exception) { /* the error of the creation is the one to report */ }
                        }

                        // FP Enhancement: 2026-12-23 — the log this attempt opened stayed open, and a corrected session
                        // with the same ID went on using it, whatever its own log settings.
                        // FP Enhancement: 2026-12-24 — no log for the ID is open before the attempt: RemoveSession
                        // now closes the log of the session it removes.
                        _logFactoryAdapter?.ReleaseSessionLogger(sessionId);

                        // FP Enhancement: 2026-12-23 — a descriptor made for a session that was not created has no
                        // sessions and no owner. It started listening at the next Start, and a corrected session for
                        // the same endpoint got its reactor, built with the socket settings of the failed one.
                        // Not when it has a session after all: Application.OnCreate can add one while this one is created.
                        if (isNewDescriptor && descriptor.GetAcceptedSessions().Count == 0)
                        {
                            descriptor.SocketReactor.Shutdown();
                            _socketDescriptorForAddress.Remove(descriptor.Address);
                        }

                        throw;
                    }

                    return true;
                }
            }
            return false;
        }
    }

    private void StartAcceptingConnections()
    {
        lock (_sync)
        {
            foreach (AcceptorSocketDescriptor socketDescriptor in _socketDescriptorForAddress.Values)
            {
                socketDescriptor.SocketReactor.Start();
            }
        }
    }

    private void StopAcceptingConnections()
    {
        lock (_sync)
        {
            foreach (AcceptorSocketDescriptor socketDescriptor in _socketDescriptorForAddress.Values)
            {
                socketDescriptor.SocketReactor.StopAccepting();
            }
        }
    }

    private void ShutdownReactors()
    {
        lock (_sync)
        {
            // FP Enhancement: 2026-12-24 — a listener that fails to shut down no longer leaves the ones after it
            // running. The first failure is thrown again when all have been tried.
            ExceptionDispatchInfo? firstFailure = null;
            foreach (AcceptorSocketDescriptor socketDescriptor in _socketDescriptorForAddress.Values)
            {
                try { socketDescriptor.SocketReactor.Shutdown(); }
                catch (Exception e) { firstFailure ??= ExceptionDispatchInfo.Capture(e); }
            }

            firstFailure?.Throw();
        }
    }

    private void LogonAllSessions()
    {
        // FP Enhancement: snapshot under _sync before iterating. CreateSession/RemoveSession mutate
        // _sessions under _sync, so a concurrent ad-hoc add/remove during start would otherwise throw
        // InvalidOperationException out of this lock-free enumeration. Iterate the snapshot outside the
        // lock so a slow/re-entrant session.Logon() callback never runs under the engine lock.
        List<Session> sessions;
        lock (_sync) { sessions = _sessions.Values.ToList(); }
        foreach (Session session in sessions)
        {
            try
            {
                session.Logon();
            }
            catch (Exception e)
            {
                session.Log.Log(LogLevel.Error, e, "Error during logon of Session {SessionID}: {Message}",
                    session.SessionID, e.Message);
            }
        }
    }

    private void LogoutAllSessions(bool force)
    {
        // FP Enhancement: snapshot under _sync (see LogonAllSessions) — avoids the collection-modified
        // race against a concurrent CreateSession/RemoveSession during Stop.
        List<Session> sessions;
        lock (_sync) { sessions = _sessions.Values.ToList(); }
        foreach (Session session in sessions)
        {
            try
            {
                session.Logout();
            }
            catch (Exception e)
            {
                session.Log.Log(LogLevel.Error, e, "Error during logout of Session {SessionID}: {Message}",
                    session.SessionID, e.Message);
            }
        }

        if (force && IsLoggedOn)
        {
            DisconnectSessions("Forcibly disconnecting sessions");
        }

        if (!force)
            WaitForLogout();
    }

    private void WaitForLogout()
    {
        int start = Environment.TickCount;
        using( var resetEvent = new ManualResetEvent( false ) )
        {
            while (IsLoggedOn && (Environment.TickCount - start) < TenSecondsInTicks)
            {
                resetEvent.WaitOne( 100 );
            }
        }
        DisconnectSessions("Logout timeout, force disconnect");
    }

    private void DisconnectSessions(string disconnectMessage)
    {
        // FP Enhancement: snapshot under _sync (see LogonAllSessions) — avoids the collection-modified
        // race against a concurrent CreateSession/RemoveSession.
        List<Session> sessions;
        lock (_sync) { sessions = _sessions.Values.ToList(); }
        foreach (Session session in sessions)
        {
            try
            {
                if (session.IsLoggedOn)
                    session.Disconnect(disconnectMessage);
            }
            catch (Exception e)
            {
                session.Log.Log(LogLevel.Error, e, "Error during disconnect of Session {SessionID}, {Message}",
                    session.SessionID, e.Message);
            }
        }
    }

    // FP Enhancement: 2026-12-23 — a session that fails to close no longer keeps the sessions after it open and
    // registered. Returns the first failure, for the caller to throw again when the rest of its release is done.
    private ExceptionDispatchInfo? DisposeSessions()
    {
        ExceptionDispatchInfo? firstFailure = null;
        foreach (var session in _sessions.Values)
        {
            try { session.Dispose(); }
            catch (Exception e) { firstFailure ??= ExceptionDispatchInfo.Capture(e); }
        }

        return firstFailure;
    }

    #endregion

    // FP Enhancement: 2026-05-24 — expose the listening endpoints so operations/tests can observe which ports the acceptor is bound to.
    public IEnumerable<IPEndPoint> EndPoints()
    {
        lock (_sync)
        {
            return _socketDescriptorForAddress.Values.Select(socketDescriptor => socketDescriptor.Address).ToList();
        }
    }

    #region Acceptor Members

    public void Start()
    {
        lock (_sync)
        {
            // FP Enhancement: 2026-12-24 — checked under _sync, which Dispose holds while it releases. A Start that came
            // in during a Dispose bound every listener on an acceptor that nothing could stop or dispose any more.
            if (_disposing || _disposed)
                throw new ObjectDisposedException(GetType().Name);

            if (!IsStarted)
            {
                LogonAllSessions();
                // FP Enhancement: 2026-12-24 — a listener that cannot start no longer leaves the ones started before
                // it listening. The acceptor does not count as started, so neither Stop nor Dispose closed them, nor
                // the connections they went on accepting.
                try
                {
                    StartAcceptingConnections();
                }
                catch
                {
                    try { ShutdownReactors(); }
                    catch (Exception) { /* the error of the start is the one to report */ }
                    throw;
                }
                IsStarted = true;
            }
        }
    }

    public void Stop()
    {
        Stop(false);
    }

    public void Stop(bool force)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock( _sync )
        {
            if( IsStarted )
            {
                IsStarted = false;
                // FP Enhancement: 2026-12-24 — a step that throws no longer skips the steps after it. The acceptor
                // already counts as stopped, so nothing went back to them: the listeners were never shut down, and
                // a later Start did not listen. The first failure is thrown again at the end.
                ExceptionDispatchInfo? firstFailure = null;
                foreach (Action step in new Action[]
                    { StopAcceptingConnections, () => LogoutAllSessions(force), ShutdownReactors })
                {
                    try { step(); }
                    catch (Exception e) { firstFailure ??= ExceptionDispatchInfo.Capture(e); }
                }

                firstFailure?.Throw();
            }
        }
    }

    /// <summary>
    /// Check whether any sessions are logged on
    /// </summary>
    /// <returns>true if any session is logged on, else false</returns>
    public bool IsLoggedOn
    {
        get
        {
            lock (_sync)
            {
                return _sessions.Values.Any(session => session.IsLoggedOn);
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this instance is started.
    /// </summary>
    /// <value>
    /// <c>true</c> if this instance is started; otherwise, <c>false</c>.
    /// </value>
    public bool IsStarted { get; private set; } = false;

    /// <summary>
    /// (For use by Unit Tests)
    /// Gets a value indicating whether this instance is started.
    /// </summary>
    /// <value>
    /// <c>true</c> if this instance is started; otherwise, <c>false</c>.
    /// </value>
    internal bool AreSocketsRunning
    {
        get
        {
            return _socketDescriptorForAddress.All( s => s.Value.SocketReactor.IsRunning );
        }
    }

    /// <summary>
    /// Get the SessionIDs for the sessions managed by this acceptor.
    /// </summary>
    /// <returns>the SessionIDs for the sessions managed by this acceptor</returns>
    public HashSet<SessionID> GetSessionIDs()
    {
        lock (_sync)
        {
            return new HashSet<SessionID>(_sessions.Keys);
        }
    }

    /// <summary>
    /// TODO: not yet implemented
    /// </summary>
    /// <returns></returns>
    public Dictionary<SessionID, IPEndPoint> GetAcceptorAddresses()
    {
        throw new NotImplementedException();
    }

    /// <summary>
    /// Add new session as an ad-oc (dynamic) operation
    /// </summary>
    /// <param name="sessionId">ID of new session</param>
    /// <param name="dict">config settings for new session</param>
    /// <returns>true if session added successfully, false if session already exists or is not an acceptor</returns>
    public bool AddSession(SessionID sessionId, SettingsDictionary dict)
    {
        // FP Enhancement: 2026-12-24 — an add that came in during or after a Dispose created a session, store and log
        // that nothing released. _sync before _settings, the order RemoveSession takes them in.
        lock (_sync)
        {
            if (_disposing || _disposed)
                throw new ObjectDisposedException(GetType().Name);
            return AddSessionUnderLock(sessionId, dict);
        }
    }

    private bool AddSessionUnderLock(SessionID sessionId, SettingsDictionary dict)
    {
        lock (_settings)
            if (!_settings.Has(sessionId)) // session won't be in settings if ad-hoc creation after startup
                _settings.Set(sessionId, dict); // need to to this here to merge in default config settings
            else
                return false; // session already exists

        try
        {
            if (CreateSession(sessionId, dict))
                return true;
        }
        catch
        {
            // FP Enhancement: 2026-12-23 — a session that could not be created must not keep its settings. They made
            // every later AddSession for the same ID return false, and RemoveSession could not clear them, because
            // the session was never added.
            lock (_settings)
                _settings.Remove(sessionId);

            throw;
        }

        lock (_settings) // failed to create session, so remove from settings
            _settings.Remove(sessionId);
        return false;
    }


    // FP Enhancement: 2026-05-24 — free the listening port when the last session on it is removed. Upstream's RemoveSession leaks the AcceptorSocketDescriptor and its reactor, so the bound port stays held — a long-running acceptor that dynamically cycles sessions eventually starves on ports. We track which descriptor became empty during the loop and shut it down after the iteration to avoid mutating the dictionary while traversing it.
    /// <summary>
    /// Ad-hoc removal of an existing session
    /// </summary>
    /// <param name="sessionId">ID of session to be removed</param>
    /// <param name="terminateActiveSession">if true, force disconnection and removal of session even if it has an active connection</param>
    /// <returns>true if session removed or not already present; false if could not be removed due to an active connection</returns>
    public bool RemoveSession(SessionID sessionId, bool terminateActiveSession)
    {
        lock (_sync)
        {
            if (_sessions.TryGetValue(sessionId, out var session))
            {
                if (session.IsLoggedOn && !terminateActiveSession)
                    return false;
                session.Disconnect("Dynamic session removal");

                // Track a descriptor that this removal empties, so its listening port can be freed.
                AcceptorSocketDescriptor? emptiedDescriptor = null;
                foreach (AcceptorSocketDescriptor descriptor in _socketDescriptorForAddress.Values)
                {
                    if (descriptor.RemoveSession(sessionId))
                    {
                        if (descriptor.GetAcceptedSessions().Count == 0)
                            emptiedDescriptor = descriptor;
                        break;
                    }
                }

                _sessions.Remove(sessionId);
                try
                {
                    session.Dispose();
                }
                finally
                {
                    // FP Enhancement: 2026-12-23 — also when the session fails to close. Its settings made every
                    // later AddSession for the ID return false, and a listener only it used went on accepting.
                    lock (_settings)
                        _settings.Remove(sessionId);

                    try
                    {
                        // The removed session was the last one on its port: shut the reactor down and drop
                        // the descriptor, so the port is released and a later AddSession on it builds a fresh
                        // descriptor + reactor. Done after the loop to avoid mutating the dictionary mid-iteration.
                        if (emptiedDescriptor is not null)
                        {
                            emptiedDescriptor.SocketReactor.Shutdown();
                            _socketDescriptorForAddress.Remove(emptiedDescriptor.Address);
                        }
                    }
                    finally
                    {
                        // FP Enhancement: 2026-12-24 — the log opened for the session through an ILogFactory stayed
                        // open until the acceptor was disposed, and a later session with the same ID went on using
                        // it, whatever its own log settings. Closed last: the thread of the session's connection may
                        // still be ending, and a write it makes to the closed log throws on that thread.
                        _logFactoryAdapter?.ReleaseSessionLogger(sessionId);
                    }
                }
            }
            return true;
        }
    }

    #endregion

    /// <summary>
    /// Any subclasses of ThreadedSocketAcceptor should override this if they have resources to dispose
    /// Any override should call base.Dispose(disposing).
    /// </summary>
    /// <param name="disposing">true if called from Dispose()</param>
    protected virtual void Dispose(bool disposing)
    {
        if(_disposed) { return; }
        if (!disposing)
        {
            _disposed = true;
            return;
        }

        // _sync is held for the whole release, so that a Start or AddSession on another thread waits for it and is then
        // refused. CreateSession and RemoveSession cannot change _sessions while it is enumerated either.
        lock (_sync)
        {
            if (_disposed) { return; }
            _disposing = true;
            try
            {
                // FP Enhancement: 2026-12-24 — a Stop that throws no longer keeps the sessions and the logs open. The
                // finally below marks the acceptor disposed, so a second Dispose did not release them either.
                ExceptionDispatchInfo? firstFailure = null;
                try { Stop(); }
                catch (Exception e) { firstFailure = ExceptionDispatchInfo.Capture(e); }
                // FP Enhancement: 2026-12-24 — Stop leaves the listeners alone when the acceptor does not count as
                // started. A listener whose own shutdown threw, in the clean-up of a failed Start for example, is then
                // still half shut down. This completes it.
                try { ShutdownReactors(); }
                catch (Exception e) { firstFailure ??= ExceptionDispatchInfo.Capture(e); }
                ExceptionDispatchInfo? closeFailure = DisposeSessions();
                firstFailure ??= closeFailure;
                _sessions.Clear();
                _logFactoryAdapter?.Dispose();
                firstFailure?.Throw();
            }
            catch (ObjectDisposedException)
            {
                // ignore
            }
            finally
            {
                _disposed = true;
            }
        }
    }
    /// <summary>
    /// Disposes created sessions
    /// </summary>
    /// <remarks>
    /// To simply stop the acceptor without disposing sessions, use Stop() or Stop(bool)
    /// </remarks>
    public void Dispose()
    {
        Dispose( true );
        GC.SuppressFinalize( this );
    }

    ~ThreadedSocketAcceptor() => Dispose(false);
}
