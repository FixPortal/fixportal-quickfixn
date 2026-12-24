using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Store;

namespace UnitTests;

[TestFixture]
public class ThreadedSocketAcceptorTests
{
    private static string Config = $@"
[DEFAULT]
StartTime = 00:00:00
EndTime = 23:59:59
ConnectionType = acceptor
SocketAcceptHost = 127.0.0.1
SocketAcceptPort = 0
FileStorePath = {TestContext.CurrentContext.TestDirectory}\store
FileLogPath = {TestContext.CurrentContext.TestDirectory}\log
UseDataDictionary = N

[SESSION]
SenderCompID = sender
TargetCompID = target
BeginString = FIX.4.4
";

    private static SessionSettings CreateSettings()
    {
        return new SessionSettings(new StringReader(Config));
    }

    [Test]
    public void TestRecreation()
    {
        StartStopAcceptor();
        StartStopAcceptor();
        StartStopAcceptor();
    }

    private static void StartStopAcceptor()
    {
        var settings = CreateSettings();
        var lf = new FileLogFactory(settings);

        var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(),
            new FileStoreFactory(settings),
            settings,
            lf);
        acceptor.Start();
        acceptor.Dispose();
    }

    // Works once, then fails: the acceptor's constructor throws after it has created one session,
    // whichever session it happens to create first.
    private sealed class SecondCreateFailsStoreFactory(IMessageStoreFactory inner) : IMessageStoreFactory
    {
        public readonly IOException Failure = new("store unavailable");
        private SessionID? _firstId;

        public Session? FirstSession { get; private set; }

        public IMessageStore Create(SessionID sessionId)
        {
            if (_firstId is null)
            {
                _firstId = sessionId;
                return inner.Create(sessionId);
            }

            FirstSession = Session.LookupSession(_firstId);
            throw Failure;
        }
    }

    // A store whose first Dispose fails. It is its own factory: only one session ever gets a store from it.
    private sealed class FirstDisposeFailsStore : MemoryStore, IMessageStoreFactory
    {
        public bool DisposeFailed { get; private set; }

        public IMessageStore Create(SessionID sessionId) => this;

        protected override void Dispose(bool disposing)
        {
            // Once, and never from the finalizer.
            if (disposing && !DisposeFailed)
            {
                DisposeFailed = true;
                throw new InvalidOperationException("dispose failed");
            }

            base.Dispose(disposing);
        }
    }

    // The constructor tests have two sessions and a folder of their own, so a leak cannot reach another test.
    // The folder is new for every run, so a file from an earlier run cannot satisfy an assertion. Nothing in it
    // is deleted.
    private static readonly string CtorLeakDir = Path.Combine(
        TestContext.CurrentContext.TestDirectory, "ctor-leak", Guid.NewGuid().ToString("N"));

    private static SessionSettings TwoSessions(string extraDefault = "")
    {
        return new SessionSettings(new StringReader($@"
[DEFAULT]
NonStopSession = Y
ConnectionType = acceptor
SocketAcceptHost = 127.0.0.1
SocketAcceptPort = 0
FileStorePath = {CtorLeakDir}
FileLogPath = {CtorLeakDir}
UseDataDictionary = N
{extraDefault}

[SESSION]
SenderCompID = ctorleak
TargetCompID = one
BeginString = FIX.4.4

[SESSION]
SenderCompID = ctorleak
TargetCompID = two
BeginString = FIX.4.4
"));
    }

    // When a leak is present, keep it from outliving the test that found it.
    private static void DisposeLeftovers(Session? session, SessionSettings settings)
    {
        session?.Dispose();
        foreach (SessionID id in settings.GetSessions())
            Session.LookupSession(id)?.Dispose();
    }

    // Every store file and log file in the folder.
    private static void AssertNoFileIsOpen()
    {
        foreach (string file in Directory.GetFiles(CtorLeakDir))
        {
            Assert.That(
                () => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(),
                Throws.Nothing,
                $"{Path.GetFileName(file)} is still open");
        }
    }

    // What must hold for a session after the acceptor constructor that built it has failed.
    private static void AssertNothingLeftBehind(Session session, SessionSettings corrected)
    {
        Assert.That(session.Disposed, Is.True, "the session was not disposed");
        Assert.That(Session.LookupSession(session.SessionID), Is.Null, "the session is still registered");
        AssertNoFileIsOpen();

        // What a host does next: build and start an acceptor over the same store, in the same process.
        Assert.That(
            () =>
            {
                using var retry = new ThreadedSocketAcceptor(
                    new NullApplication(), new FileStoreFactory(corrected), corrected, new FileLogFactory(corrected));
                retry.Start();
            },
            Throws.Nothing,
            "a second acceptor over the same store could not be built and started");
    }

    [Test]
    public void ConstructorFailureReleasesTheSessionsItCreated()
    {
        SessionSettings settings = TwoSessions();
        var failing = new SecondCreateFailsStoreFactory(new FileStoreFactory(settings));

        try
        {
            ConfigError? error = Assert.Throws<ConfigError>(() =>
                new ThreadedSocketAcceptor(new NullApplication(), failing, settings, new FileLogFactory(settings)));
            Assert.That(failing.FirstSession, Is.Not.Null, "the constructor did not create a session before it failed");

            Assert.Multiple(() =>
            {
                Assert.That(error!.InnerException, Is.SameAs(failing.Failure));
                AssertNothingLeftBehind(failing.FirstSession!, settings);
            });
        }
        finally
        {
            DisposeLeftovers(failing.FirstSession, settings);
        }
    }

    // Remembers the session the application is told about, and can refuse it.
    private sealed class OnCreateApplication(bool refuses = false) : NullApplication, IApplication
    {
        public Session? Created { get; private set; }

        void IApplication.OnCreate(SessionID sessionId)
        {
            Created = Session.LookupSession(sessionId);
            if (refuses)
                throw new InvalidOperationException("OnCreate refused");
        }
    }

    // false: a value that is read after the session was constructed.
    // true: the application refuses the session, inside the session's constructor.
    [TestCase(false)]
    [TestCase(true)]
    public void SessionThatFailsDuringCreationLeavesNothingBehind(bool inConstructor)
    {
        SessionSettings bad = inConstructor ? TwoSessions() : TwoSessions("CheckLatency = maybe");
        var app = new OnCreateApplication(refuses: inConstructor);

        try
        {
            ConfigError? error = Assert.Throws<ConfigError>(() =>
                new ThreadedSocketAcceptor(app, new FileStoreFactory(bad), bad, new FileLogFactory(bad)));
            Assert.That(app.Created, Is.Not.Null, "no session was constructed before the failure");

            Assert.Multiple(() =>
            {
                Assert.That(
                    error!.InnerException?.Message,
                    Does.Contain(inConstructor ? "OnCreate refused" : "CheckLatency"));
                AssertNothingLeftBehind(app.Created!, TwoSessions());
            });
        }
        finally
        {
            DisposeLeftovers(app.Created, bad);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SessionFailureIsStillReportedWhenTheReleaseFails(bool inConstructor)
    {
        SessionSettings bad = inConstructor ? TwoSessions() : TwoSessions("CheckLatency = maybe");
        var store = new FirstDisposeFailsStore();
        var app = new OnCreateApplication(refuses: inConstructor);

        try
        {
            ConfigError? error = Assert.Throws<ConfigError>(() =>
                new ThreadedSocketAcceptor(app, store, bad, new NullLogFactory()));

            Assert.Multiple(() =>
            {
                Assert.That(store.DisposeFailed, Is.True, "the release was not attempted");
                Assert.That(
                    error!.InnerException?.Message,
                    Does.Contain(inConstructor ? "OnCreate refused" : "CheckLatency"));
                AssertGone(app.Created);
            });
        }
        finally
        {
            DisposeLeftovers(app.Created, bad);
        }
    }

    // A session whose store failed to close is still unregistered and marked disposed.
    private static void AssertGone(Session? session)
    {
        Assert.That(session, Is.Not.Null, "no session was created");
        Assert.That(session?.Disposed, Is.True, "the session whose release failed is not marked disposed");
        Assert.That(session is null ? null : Session.LookupSession(session.SessionID), Is.Null,
            "the session whose release failed is still registered");
    }

    [Test]
    public void ConstructorFailureIsStillReportedWhenTheReleaseFails()
    {
        SessionSettings settings = TwoSessions();
        var store = new FirstDisposeFailsStore();
        var failing = new SecondCreateFailsStoreFactory(store);

        try
        {
            ConfigError? error = Assert.Throws<ConfigError>(() =>
                new ThreadedSocketAcceptor(new NullApplication(), failing, settings, new NullLogFactory()));

            Assert.Multiple(() =>
            {
                Assert.That(store.DisposeFailed, Is.True, "the release was not attempted");
                Assert.That(error!.InnerException, Is.SameAs(failing.Failure));
                AssertGone(failing.FirstSession);
            });
        }
        finally
        {
            DisposeLeftovers(failing.FirstSession, settings);
        }
    }

    // The first session gets a store whose Dispose fails, the second a store from the inner factory, the third
    // none: the acceptor's constructor then has two sessions to release, and the first release throws.
    private sealed class ThirdCreateFailsStoreFactory(IMessageStore first, IMessageStoreFactory inner)
        : IMessageStoreFactory
    {
        private readonly List<SessionID> _ids = [];

        public Session? First { get; private set; }
        public Session? Second { get; private set; }

        public IMessageStore Create(SessionID sessionId)
        {
            _ids.Add(sessionId);
            if (_ids.Count == 1)
                return first;
            if (_ids.Count == 2)
                return inner.Create(sessionId);

            First = Session.LookupSession(_ids[0]);
            Second = Session.LookupSession(_ids[1]);
            throw new IOException("store unavailable");
        }
    }

    [Test]
    public void ConstructorFailureReleasesTheRestWhenOneReleaseFails()
    {
        SessionSettings settings = TwoSessions();
        settings.Set(new SessionID("FIX.4.4", "ctorleak", "three"), new SettingsDictionary());
        var store = new FirstDisposeFailsStore();
        var failing = new ThirdCreateFailsStoreFactory(store, new FileStoreFactory(settings));

        try
        {
            Assert.Throws<ConfigError>(() =>
                new ThreadedSocketAcceptor(new NullApplication(), failing, settings, new FileLogFactory(settings)));
            Assert.That(failing.Second, Is.Not.Null, "the constructor did not create two sessions before it failed");

            Assert.Multiple(() =>
            {
                Assert.That(store.DisposeFailed, Is.True, "the first release did not fail");
                AssertGone(failing.First);
                // Every file in the folder: the second session's store, and the logs of all the sessions.
                AssertNothingLeftBehind(failing.Second!, settings);
            });
        }
        finally
        {
            DisposeLeftovers(failing.First, settings);
            failing.Second?.Dispose();
        }
    }

    [Test]
    public void DisposeReleasesTheRestWhenSessionsFailToClose()
    {
        SessionSettings settings = TwoSessions();
        settings.Set(new SessionID("FIX.4.4", "ctorleak", "three"), new SettingsDictionary());
        var stores = new FailingCloseStoreFactory(failures: 2);
        var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), stores, settings, new FileLogFactory(settings));
        List<Session> sessions = [.. settings.GetSessions().Select(id => Session.LookupSession(id)!)];

        try
        {
            Exception? thrown = Assert.Catch(acceptor.Dispose);

            Assert.Multiple(() =>
            {
                Assert.That(stores.Thrown, Has.Count.EqualTo(2), "the sessions after the first failure were not disposed");
                Assert.That(thrown, Is.SameAs(stores.Thrown[0]), "the caller did not get the first failure");
                Assert.That(thrown!.StackTrace, Does.Contain(nameof(FailingCloseStoreFactory)),
                    "the failure lost the stack of where it was thrown");
                Assert.That(stores.Stores.Count(store => store.Closed), Is.EqualTo(1),
                    "the store that can close was not closed");
                Assert.That(sessions.Select(session => session.Disposed), Has.All.True, "a session was not disposed");
                Assert.That(sessions.Select(session => Session.LookupSession(session.SessionID)), Has.All.Null,
                    "a session is still registered");
                Assert.That(acceptor.GetSessionIDs(), Is.Empty, "the acceptor still has its sessions");
                // The logs of the three sessions.
                AssertNoFileIsOpen();
                Assert.That(acceptor.Dispose, Throws.Nothing, "a second Dispose threw");
            });
        }
        finally
        {
            foreach (Session session in sessions)
            {
                try { session.Dispose(); }
                catch (InvalidOperationException) { /* a store that still had a failure to throw */ }
            }
        }
    }

    [Test]
    public void RemoveSessionThatFailsToCloseStillRemovesTheSession()
    {
        SessionSettings settings = TwoSessions();
        var stores = new FailingCloseStoreFactory();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), stores, settings, new NullLogFactory());
        var id = new SessionID("FIX.4.4", "ctorleak", "removed");
        List<IPEndPoint> endPoints = [.. acceptor.EndPoints()];
        // An address no other session listens on. Nothing binds it: the acceptor is not started.
        SettingsDictionary OnItsOwnAddress()
        {
            var dict = new SettingsDictionary();
            dict.SetString(SessionSettings.SOCKET_ACCEPT_HOST, "127.0.0.2");
            return dict;
        }

        Assert.That(acceptor.AddSession(id, OnItsOwnAddress()), Is.True);
        Exception? thrown = Assert.Catch(() => acceptor.RemoveSession(id, true));

        Assert.Multiple(() =>
        {
            Assert.That(thrown, Is.SameAs(stores.Thrown[0]), "the caller did not get the failure of the close");
            Assert.That(settings.Has(id), Is.False, "the settings of the session were kept");
            Assert.That(acceptor.EndPoints(), Is.EquivalentTo(endPoints), "the listener only that session used was kept");
            Assert.That(acceptor.AddSession(id, OnItsOwnAddress()), Is.True, "the session could not be added again");
        });
    }

    // false: a dictionary file that does not exist, so the session is refused before it is constructed.
    // true: a value that is read after the session was constructed.
    [TestCase(false)]
    [TestCase(true)]
    public void AddSessionThatThrowsCanBeAddedAgain(bool afterConstruction)
    {
        SessionSettings settings = TwoSessions();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), new MemoryStoreFactory(), settings, new NullLogFactory());
        var id = new SessionID("FIX.4.4", "ctorleak", "added");
        HashSet<SessionID> before = settings.GetSessions();
        List<IPEndPoint> endPoints = [.. acceptor.EndPoints()];

        var bad = new SettingsDictionary();
        if (afterConstruction)
        {
            bad.SetString(SessionSettings.CHECK_LATENCY, "maybe");
        }
        else
        {
            bad.SetString(SessionSettings.USE_DATA_DICTIONARY, "Y");
            bad.SetString(SessionSettings.DATA_DICTIONARY, Path.Combine(CtorLeakDir, "no-such-dictionary.xml"));
        }

        Assert.That(
            () => acceptor.AddSession(id, bad),
            afterConstruction ? Throws.TypeOf<ConfigError>() : Throws.InstanceOf<IOException>());

        Assert.Multiple(() =>
        {
            Assert.That(settings.GetSessions(), Is.EquivalentTo(before), "the settings of the failed session were kept");
            Assert.That(Session.LookupSession(id), Is.Null, "the failed session is still registered");
            Assert.That(acceptor.EndPoints(), Is.EquivalentTo(endPoints), "the listener the other sessions use is gone");
            // The defaults give a new dictionary everything a session needs.
            Assert.That(acceptor.AddSession(id, new SettingsDictionary()), Is.True,
                "a corrected session with the same ID was refused");
            Assert.That(Session.LookupSession(id), Is.Not.Null, "the corrected session cannot be looked up");
        });
    }

    // Settings that log to the given folder; bad: with a value that is refused after the session was constructed.
    private static SettingsDictionary LogTo(string path, bool bad = false)
    {
        var dict = new SettingsDictionary();
        dict.SetString(SessionSettings.FILE_LOG_PATH, path);
        if (bad)
            dict.SetString(SessionSettings.CHECK_LATENCY, "maybe");
        return dict;
    }

    [Test]
    public void AddSessionThatThrowsClosesTheLogItOpened()
    {
        SessionSettings settings = TwoSessions();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), new MemoryStoreFactory(), settings, new FileLogFactory(settings));
        var id = new SessionID("FIX.4.4", "ctorleak", "logged");
        // Two folders that only this run of this test writes to.
        string first = Path.Combine(CtorLeakDir, Guid.NewGuid().ToString("N"));
        string second = Path.Combine(CtorLeakDir, Guid.NewGuid().ToString("N"));

        Assert.That(() => acceptor.AddSession(id, LogTo(first, bad: true)), Throws.TypeOf<ConfigError>());

        Assert.Multiple(() =>
        {
            string[] logs = Directory.GetFiles(first);
            Assert.That(logs, Is.Not.Empty, "the failed session wrote no log");
            foreach (string log in logs)
            {
                Assert.That(
                    () => new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(),
                    Throws.Nothing,
                    $"{Path.GetFileName(log)} of the failed session is still open");
            }

            Assert.That(acceptor.AddSession(id, LogTo(second)), Is.True, "the corrected session was refused");
            Assert.That(File.Exists(Path.Combine(second, FileLog.Prefix(id) + ".event.current.log")), Is.True,
                "the corrected session does not log to the folder in its settings");
        });
    }

    [Test]
    public void RemoveSessionClosesTheLogAndASessionAddedAgainLogsWhereItsOwnSettingsSay()
    {
        SessionSettings settings = TwoSessions();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), new MemoryStoreFactory(), settings, new FileLogFactory(settings));
        var id = new SessionID("FIX.4.4", "ctorleak", "relogged");
        // Two folders that only this run of this test writes to.
        string first = Path.Combine(CtorLeakDir, Guid.NewGuid().ToString("N"));
        string second = Path.Combine(CtorLeakDir, Guid.NewGuid().ToString("N"));

        Assert.That(acceptor.AddSession(id, LogTo(first)), Is.True);
        ILogger removed = Session.LookupSession(id)!.Log;
        Assert.That(acceptor.RemoveSession(id, true), Is.True);

        Assert.Multiple(() =>
        {
            // A file log that is closed refuses the write.
            Assert.That(() => removed.Log(LogLevel.Information, "after the removal"),
                Throws.TypeOf<ObjectDisposedException>(), "the log of the removed session is still open");
            Assert.That(acceptor.AddSession(id, LogTo(second)), Is.True, "the session could not be added again");
            Assert.That(File.Exists(Path.Combine(second, FileLog.Prefix(id) + ".event.current.log")), Is.True,
                "the session that was added again does not log to the folder in its settings");
        });
    }

    // The thread of the removed session's connection ends after the removal, when the log is already closed. Nothing
    // above that thread catches: an exception that left it would end the test host.
    [Test]
    public void RemoveSessionOfAConnectedSessionClosesItsLogAndItsConnection()
    {
        SessionSettings settings = TwoSessions();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), new MemoryStoreFactory(), settings, new FileLogFactory(settings));
        acceptor.Start();
        SessionID id = settings.GetSessions().First();
        ILogger log = Session.LookupSession(id)!.Log;
        using var client = new TcpClient { ReceiveTimeout = 20_000 };
        client.Connect((IPEndPoint)Reactors(acceptor).Single().Listener.LocalEndpoint);
        NetworkStream stream = client.GetStream();
        var buffer = new byte[4096];
        stream.Write(Encoding.ASCII.GetBytes(LogonTo(id)));
        // The answer shows that the acceptor has a thread for this connection, and that the session uses it.
        Assert.That(stream.Read(buffer), Is.Positive, "the acceptor did not answer the logon");

        Assert.That(acceptor.RemoveSession(id, true), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(() => log.Log(LogLevel.Information, "after the removal"),
                Throws.TypeOf<ObjectDisposedException>(), "the log of the removed session is still open");
            // Closing the connection is the last thing its thread does. A read that times out throws.
            Assert.That(
                () =>
                {
                    while (stream.Read(buffer) > 0) { }
                },
                Throws.Nothing, "the client did not see its connection close within the read timeout");
        });
    }

    // The settings a listener was built with. Nothing public shows them.
    private static SocketSettings ListenerSettings(ThreadedSocketAcceptor acceptor, IPEndPoint endPoint)
    {
        var descriptors = (Dictionary<IPEndPoint, AcceptorSocketDescriptor>)typeof(ThreadedSocketAcceptor)
            .GetField("_socketDescriptorForAddress", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(acceptor)!;
        return (SocketSettings)typeof(ThreadedSocketReactor)
            .GetField("_socketSettings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(descriptors[endPoint].SocketReactor)!;
    }

    [Test]
    public void AddSessionThatThrowsOnANewEndPointLeavesNoListener()
    {
        SessionSettings settings = TwoSessions();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), new MemoryStoreFactory(), settings, new NullLogFactory());
        var id = new SessionID("FIX.4.4", "ctorleak", "added");
        // An address no other session listens on. Nothing binds it: the acceptor is not started.
        var endPoint = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0);
        List<IPEndPoint> before = [.. acceptor.EndPoints()];

        var bad = new SettingsDictionary();
        bad.SetString(SessionSettings.SOCKET_ACCEPT_HOST, endPoint.Address.ToString());
        bad.SetString(SessionSettings.CHECK_LATENCY, "maybe");
        Assert.That(() => acceptor.AddSession(id, bad), Throws.TypeOf<ConfigError>());

        Assert.Multiple(() =>
        {
            Assert.That(acceptor.EndPoints(), Is.EquivalentTo(before), "the listener of the failed session was kept");

            var corrected = new SettingsDictionary();
            corrected.SetString(SessionSettings.SOCKET_ACCEPT_HOST, endPoint.Address.ToString());
            corrected.SetString(SessionSettings.SOCKET_NODELAY, "N");
            Assert.That(acceptor.AddSession(id, corrected), Is.True, "the corrected session was refused");
            Assert.That(ListenerSettings(acceptor, endPoint).SocketNodelay, Is.False,
                "the corrected session listens with the socket settings of the failed one");
        });
    }

    private sealed class OnCreateCallbackApplication(Action<SessionID> onCreate) : NullApplication, IApplication
    {
        void IApplication.OnCreate(SessionID sessionId) => onCreate(sessionId);
    }

    [Test]
    public void AddSessionThatThrowsKeepsAListenerThatAnotherSessionNowUses()
    {
        var refused = new SessionID("FIX.4.4", "ctorleak", "refused");
        var nested = new SessionID("FIX.4.4", "ctorleak", "nested");
        // An address no other session listens on. Nothing binds it: the acceptor is not started.
        var endPoint = new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0);
        SettingsDictionary OnTheAddress()
        {
            var dict = new SettingsDictionary();
            dict.SetString(SessionSettings.SOCKET_ACCEPT_HOST, endPoint.Address.ToString());
            return dict;
        }

        // While the first session is created, the application adds a second one on the same address. Then it
        // refuses the first.
        ThreadedSocketAcceptor? acceptor = null;
        var app = new OnCreateCallbackApplication(id =>
        {
            if (!id.Equals(refused))
                return;
            acceptor!.AddSession(nested, OnTheAddress());
            throw new InvalidOperationException("OnCreate refused");
        });
        using (acceptor = new ThreadedSocketAcceptor(app, new MemoryStoreFactory(), TwoSessions(), new NullLogFactory()))
        {
            Assert.That(() => acceptor.AddSession(refused, OnTheAddress()), Throws.InvalidOperationException);

            Assert.Multiple(() =>
            {
                Assert.That(acceptor.GetSessionIDs(), Does.Contain(nested), "the second session was not added");
                Assert.That(acceptor.EndPoints(), Does.Contain(endPoint), "the listener of the second session was dropped");
            });
        }
    }

    private static void Connect(IPEndPoint endPoint)
    {
        using var client = new TcpClient();
        client.Connect(endPoint);
    }

    [Test]
    public void StartThatFailsOnOneListenerLeavesNoneListening()
    {
        // The test holds both ports until it knows which listener the acceptor starts last.
        TcpListener[] blockers = [new(IPAddress.Loopback, 0), new(IPAddress.Loopback, 0)];
        try
        {
            SessionSettings settings = TwoSessions();
            foreach ((SessionID id, TcpListener blocker) in settings.GetSessions().Zip(blockers))
            {
                blocker.Start();
                settings.Get(id).SetString(
                    SessionSettings.SOCKET_ACCEPT_PORT, ((IPEndPoint)blocker.LocalEndpoint).Port.ToString());
            }

            using var acceptor = new ThreadedSocketAcceptor(
                new NullApplication(), new MemoryStoreFactory(), settings, new NullLogFactory());
            // Start goes through the listeners in this order. The port of the first is freed; the last one's stays taken.
            List<IPEndPoint> endPoints = [.. acceptor.EndPoints()];
            Assert.That(endPoints, Has.Count.EqualTo(2), "the sessions do not have a listener each");
            TcpListener taken = blockers.Single(blocker => blocker.LocalEndpoint.Equals(endPoints[1]));
            blockers.Single(blocker => blocker.LocalEndpoint.Equals(endPoints[0])).Stop();

            Assert.That(acceptor.Start, Throws.InstanceOf<SocketException>());

            Assert.Multiple(() =>
            {
                Assert.That(acceptor.IsStarted, Is.False, "the acceptor counts as started");
                Assert.That(() => Connect(endPoints[0]), Throws.InstanceOf<SocketException>(),
                    "the listener that had started before the failure is still listening");

                taken.Stop();
                Assert.That(acceptor.Start, Throws.Nothing, "the acceptor could not be started after the port became free");
                foreach (IPEndPoint endPoint in endPoints)
                    Assert.That(() => Connect(endPoint), Throws.Nothing, $"{endPoint} does not accept a connection");
            });
        }
        finally
        {
            foreach (TcpListener blocker in blockers)
                blocker.Stop();
        }
    }

    // Logs that work until Fails is set, and from then on throw on every write.
    private sealed class FailingLogFactory(Func<Exception>? failure = null) : ILogFactory
    {
        private readonly Func<Exception> _newFailure = failure ?? (() => new IOException("log unavailable"));

        /// <summary>A new failure for every write, in the order in which they were thrown.</summary>
        public List<Exception> Thrown { get; } = [];

        public volatile bool Fails;
        /// <summary>How many writes still succeed after Fails is set.</summary>
        public int Spare;
        private int _open;

        /// <summary>The logs that were created and are not closed.</summary>
        public int Open => _open;

        public ILog Create(SessionID sessionId) => new Log(this);
        public ILog CreateNonSessionLog() => new Log(this);

        private sealed class Log : ILog
        {
            private readonly FailingLogFactory _owner;
            private int _closed;

            public Log(FailingLogFactory owner)
            {
                _owner = owner;
                Interlocked.Increment(ref owner._open);
            }

            private void Write()
            {
                if (!_owner.Fails || Interlocked.Decrement(ref _owner.Spare) >= 0)
                    return;
                Exception failure = _owner._newFailure();
                _owner.Thrown.Add(failure);
                throw failure;
            }

            public void Clear() => Write();
            public void OnIncoming(string msg) => Write();
            public void OnOutgoing(string msg) => Write();
            public void OnEvent(string s) => Write();

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _closed, 1) == 0)
                    Interlocked.Decrement(ref _owner._open);
            }
        }
    }

    // The Logon that the peer of the session sends.
    private static string LogonTo(SessionID id)
    {
        var logon = new QuickFix.FIX44.Logon(new EncryptMethod(0), new HeartBtInt(30));
        logon.Header.SetField(new SenderCompID(id.TargetCompID));
        logon.Header.SetField(new TargetCompID(id.SenderCompID));
        logon.Header.SetField(new MsgSeqNum(1));
        logon.Header.SetField(new SendingTime(DateTime.UtcNow));
        return logon.ConstructString();
    }

    // Logs the session on as its peer would, without a connection.
    private static void LogOn(Session session)
    {
        session.SetResponder(new SessionTestSupport.MockResponder());
        session.Next(LogonTo(session.SessionID));
        Assert.That(session.IsLoggedOn, Is.True, "the session did not log on");
    }

    // The acceptor's listeners. Nothing public shows them.
    private static IEnumerable<ThreadedSocketReactor> Reactors(ThreadedSocketAcceptor acceptor)
    {
        var descriptors = (Dictionary<IPEndPoint, AcceptorSocketDescriptor>)typeof(ThreadedSocketAcceptor)
            .GetField("_socketDescriptorForAddress", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(acceptor)!;
        return descriptors.Values.Select(descriptor => descriptor.SocketReactor);
    }

    // A session is logged on and its log throws on every write: Stop cannot disconnect it, and throws.
    [Test]
    public void StopThatThrowsStillShutsTheListenersDown()
    {
        SessionSettings settings = TwoSessions();
        var logs = new FailingLogFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), new MemoryStoreFactory(), settings, logs);
        try
        {
            acceptor.Start();
            LogOn(Session.LookupSession(settings.GetSessions().First())!);
            logs.Fails = true;

            Exception? thrown = Assert.Catch(() => acceptor.Stop(true));

            Assert.Multiple(() =>
            {
                Assert.That(thrown, Is.AnyOf(logs.Thrown.ToArray()), "the caller did not get a failure of the log");
                Assert.That(acceptor.IsStarted, Is.False, "the acceptor still counts as started");
                Assert.That(Reactors(acceptor).Select(reactor => reactor.ReactorState),
                    Has.All.EqualTo(ThreadedSocketReactor.State.SHUTDOWN_COMPLETE), "a listener was not shut down");
                Assert.That(() => acceptor.Stop(true), Throws.Nothing, "a second Stop threw");

                logs.Fails = false;
                Assert.That(acceptor.Start, Throws.Nothing, "the acceptor could not be started again");
                Assert.That(() => Connect((IPEndPoint)Reactors(acceptor).Single().Listener.LocalEndpoint), Throws.Nothing,
                    "the acceptor does not listen after it was started again");
            });
        }
        finally
        {
            // With a log that works, the session can be disconnected: Dispose does not wait for it to log out.
            logs.Fails = false;
            acceptor.Stop(true);
            acceptor.Dispose();
        }
    }

    // Each case takes the ten seconds that a Stop without force waits for the session to log out.
    // false: the log throws an IOException. true: an ObjectDisposedException, which Dispose does not report.
    [TestCase(false)]
    [TestCase(true)]
    public void DisposeThatMeetsAStopThatThrowsStillReleasesEverything(bool logIsDisposed)
    {
        SessionSettings settings = TwoSessions();
        var logs = new FailingLogFactory(logIsDisposed ? () => new ObjectDisposedException("log") : null);
        // One store fails to close: a failure that comes after the one of the Stop, and must not replace it.
        var stores = new FailingCloseStoreFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), stores, settings, logs);
        List<Session> sessions = [.. settings.GetSessions().Select(id => Session.LookupSession(id)!)];

        try
        {
            acceptor.Start();
            LogOn(sessions[0]);
            logs.Fails = true;

            Exception? thrown = null;
            try { acceptor.Dispose(); }
            catch (Exception e) { thrown = e; }

            Assert.Multiple(() =>
            {
                Assert.That(thrown, logIsDisposed ? Is.Null : Is.AnyOf(logs.Thrown.ToArray()),
                    "the caller did not get the failure of the Stop, or got an ObjectDisposedException");
                Assert.That(sessions.Select(session => session.Disposed), Has.All.True, "a session was not disposed");
                Assert.That(sessions.Select(session => Session.LookupSession(session.SessionID)), Has.All.Null,
                    "a session is still registered");
                Assert.That(stores.Thrown, Has.Count.EqualTo(1), "no store failed to close");
                Assert.That(stores.Stores.Count(store => store.Closed), Is.EqualTo(1), "the other store was not closed");
                Assert.That(acceptor.GetSessionIDs(), Is.Empty, "the acceptor still has its sessions");
                Assert.That(Reactors(acceptor).Select(reactor => reactor.ReactorState),
                    Has.All.EqualTo(ThreadedSocketReactor.State.SHUTDOWN_COMPLETE), "a listener was not shut down");
                Assert.That(logs.Open, Is.Zero, "a log was not closed");
                Assert.That(acceptor.Dispose, Throws.Nothing, "a second Dispose threw");
                Assert.That(() => acceptor.Stop(), Throws.TypeOf<ObjectDisposedException>(),
                    "the acceptor does not count as disposed");
            });
        }
        finally
        {
            // A test that failed early left the acceptor started. With a log that works, the session can be
            // disconnected, so Dispose does not wait for it to log out.
            logs.Fails = false;
            try { acceptor.Stop(true); }
            catch (ObjectDisposedException) { /* the test has disposed it */ }
            try { acceptor.Dispose(); }
            catch (InvalidOperationException) { /* the store that fails to close, if it had not failed yet */ }

            // When a leak is present, keep it from outliving the test that found it.
            foreach (Session session in sessions)
                session.Dispose();
        }
    }

    [Test]
    public void AddSessionWhoseListenerCannotStartAddsNothing()
    {
        SessionSettings settings = TwoSessions();
        var id = new SessionID("FIX.4.4", "ctorleak", "blocked");
        // The test holds the port that the new session wants.
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            int port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            SettingsDictionary OnThePort()
            {
                var dict = new SettingsDictionary();
                dict.SetString(SessionSettings.SOCKET_ACCEPT_PORT, port.ToString());
                return dict;
            }

            using var acceptor = new ThreadedSocketAcceptor(
                new NullApplication(), new FileStoreFactory(settings), settings, new NullLogFactory());
            acceptor.Start();
            List<IPEndPoint> endPoints = [.. acceptor.EndPoints()];

            Assert.That(() => acceptor.AddSession(id, OnThePort()), Throws.InstanceOf<SocketException>());

            Assert.Multiple(() =>
            {
                Assert.That(Session.LookupSession(id), Is.Null, "the session is still registered");
                Assert.That(acceptor.GetSessionIDs(), Does.Not.Contain(id), "the acceptor still has the session");
                Assert.That(settings.Has(id), Is.False, "the settings of the session were kept");
                Assert.That(acceptor.EndPoints(), Is.EquivalentTo(endPoints), "the listener of the session was kept");
                string[] files = Directory.GetFiles(CtorLeakDir, FileStore.Prefix(id) + ".*");
                Assert.That(files, Is.Not.Empty, "the session never opened its store");
                foreach (string file in files)
                {
                    Assert.That(
                        () => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(),
                        Throws.Nothing,
                        $"{Path.GetFileName(file)} is still open");
                }

                blocker.Stop();
                Assert.That(acceptor.AddSession(id, OnThePort()), Is.True,
                    "the session was refused after its port became free");
                Assert.That(
                    () =>
                    {
                        using var client = new TcpClient();
                        client.Connect(IPAddress.Loopback, port);
                    },
                    Throws.Nothing,
                    "the port of the session does not accept a connection");
            });
        }
        finally
        {
            blocker.Stop();
        }
    }

    // The non-session log of an acceptor is closed by its Dispose. Here that close waits until the test releases it,
    // which holds a Dispose part way through.
    private sealed class GatedCloseLogFactory : ILogFactory
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly ManualResetEventSlim Release = new();

        public ILog Create(SessionID sessionId) => new NullLog();
        public ILog CreateNonSessionLog() => new Log(this);

        private sealed class Log(GatedCloseLogFactory owner) : ILog
        {
            public void Clear() { }
            public void OnIncoming(string msg) { }
            public void OnOutgoing(string msg) { }
            public void OnEvent(string s) { }

            public void Dispose()
            {
                owner.Entered.Set();
                owner.Release.Wait(TimeSpan.FromSeconds(20));
            }
        }
    }

    private sealed class RecordingStoreFactory : IMessageStoreFactory
    {
        public List<SessionID> Created { get; } = [];

        public IMessageStore Create(SessionID sessionId)
        {
            Created.Add(sessionId);
            return new MemoryStore();
        }
    }

    // A port that was free a moment ago.
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void AssertPortIsFree(int port, string message)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            Assert.That(() => listener.Start(), Throws.Nothing, message);
        }
        finally
        {
            listener.Stop();
        }
    }

    // Runs the call on a second thread while a Dispose is part way through. Returns what the call threw, after both
    // threads have ended. The gate is released when the call has ended or waits for the Dispose.
    private static Exception? CallDuringDispose(ThreadedSocketAcceptor acceptor, GatedCloseLogFactory logs, Action call)
    {
        Exception? thrown = null;
        Exception? disposeThrown = null;
        var disposing = new Thread(() =>
        {
            try { acceptor.Dispose(); }
            catch (Exception e) { disposeThrown = e; }
        });
        var calling = new Thread(() =>
        {
            try { call(); }
            catch (Exception e) { thrown = e; }
        });

        disposing.Start();
        try
        {
            Assert.That(logs.Entered.Wait(TimeSpan.FromSeconds(20)), Is.True, "Dispose did not reach the log");
            calling.Start();
            Assert.That(
                SpinWait.SpinUntil(
                    () => !calling.IsAlive || (calling.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    TimeSpan.FromSeconds(20)),
                Is.True, "the call neither ended nor waited");
        }
        finally
        {
            logs.Release.Set();
            Assert.That(disposing.Join(TimeSpan.FromSeconds(20)), Is.True, "Dispose did not end");
            if ((calling.ThreadState & ThreadState.Unstarted) == 0)
                Assert.That(calling.Join(TimeSpan.FromSeconds(20)), Is.True, "the call did not end");
        }

        Assert.That(disposeThrown, Is.Null, "Dispose threw");
        return thrown;
    }

    [Test]
    public void StartWhileDisposeRunsIsRefusedAndBindsNothing()
    {
        SessionSettings settings = TwoSessions();
        int port = FreePort();
        foreach (SessionID id in settings.GetSessions())
            settings.Get(id).SetString(SessionSettings.SOCKET_ACCEPT_PORT, port.ToString());
        var logs = new GatedCloseLogFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), new MemoryStoreFactory(), settings, logs);
        try
        {
            Exception? thrown = CallDuringDispose(acceptor, logs, acceptor.Start);

            Assert.Multiple(() =>
            {
                Assert.That(thrown, Is.TypeOf<ObjectDisposedException>(), "Start was not refused");
                AssertPortIsFree(port, "a listener was bound");
                Assert.That(acceptor.Start, Throws.TypeOf<ObjectDisposedException>(), "Start after Dispose was not refused");
            });
        }
        finally
        {
            // When a leak is present, keep it from outliving the test that found it.
            foreach (ThreadedSocketReactor reactor in Reactors(acceptor))
                reactor.Shutdown();
        }
    }

    [Test]
    public void AddSessionWhileDisposeRunsIsRefusedAndCreatesNothing()
    {
        SessionSettings settings = TwoSessions();
        var id = new SessionID("FIX.4.4", "ctorleak", "late");
        var logs = new GatedCloseLogFactory();
        var stores = new RecordingStoreFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), stores, settings, logs);
        try
        {
            Exception? thrown = CallDuringDispose(acceptor, logs, () => acceptor.AddSession(id, new SettingsDictionary()));

            Assert.Multiple(() =>
            {
                Assert.That(thrown, Is.TypeOf<ObjectDisposedException>(), "AddSession was not refused");
                Assert.That(Session.LookupSession(id), Is.Null, "a session was registered");
                Assert.That(stores.Created, Does.Not.Contain(id), "a store was created");
                Assert.That(settings.Has(id), Is.False, "the settings of the session were added");
                Assert.That(() => acceptor.AddSession(id, new SettingsDictionary()),
                    Throws.TypeOf<ObjectDisposedException>(), "AddSession after Dispose was not refused");
            });
        }
        finally
        {
            // When a leak is present, keep it from outliving the test that found it.
            Session.LookupSession(id)?.Dispose();
        }
    }

    // A null entry in a listener's connections makes its shutdown throw, when the log it reports that to throws too.
    private static ConcurrentDictionary<long, ClientHandlerThread> Connections(ThreadedSocketReactor reactor) =>
        (ConcurrentDictionary<long, ClientHandlerThread>)typeof(ThreadedSocketReactor)
            .GetField("_clientThreads", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(reactor)!;

    // A listener whose own shutdown threw stays half shut down, and Stop skips it while the acceptor does not count as
    // started. No route to that state without forcing it is known: the test forces the listener's shutdown to throw.
    [Test]
    public void DisposeCompletesTheShutdownOfAListenerLeftHalfShutDown()
    {
        var logs = new FailingLogFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), new MemoryStoreFactory(), TwoSessions(), logs);
        ThreadedSocketReactor reactor = Reactors(acceptor).Single();
        try
        {
            reactor.Start();
            Connections(reactor)[-1] = null!;
            logs.Fails = true;
            Assert.That(reactor.Shutdown, Throws.InstanceOf<IOException>(), "the shutdown did not throw");
            logs.Fails = false;
            Connections(reactor).TryRemove(-1, out _);

            acceptor.Dispose();

            Assert.That(reactor.ReactorState, Is.EqualTo(ThreadedSocketReactor.State.SHUTDOWN_COMPLETE),
                "the listener was left half shut down");
        }
        finally
        {
            logs.Fails = false;
            Connections(reactor).TryRemove(-1, out _);
            reactor.Shutdown();
        }
    }

    [Test]
    public void StopShutsDownTheListenersAfterOneThatFailsToShutDown()
    {
        SessionSettings settings = TwoSessions();
        foreach (SessionID id in settings.GetSessions())
            settings.Get(id).SetString(SessionSettings.SOCKET_ACCEPT_PORT, FreePort().ToString());
        var logs = new FailingLogFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), new MemoryStoreFactory(), settings, logs);
        List<ThreadedSocketReactor> reactors = [.. Reactors(acceptor)];
        try
        {
            Assert.That(reactors, Has.Count.EqualTo(2), "the sessions do not have a listener each");
            acceptor.Start();
            IPEndPoint second = (IPEndPoint)reactors[1].Listener.LocalEndpoint;
            Connections(reactors[0])[-1] = null!;
            // The first write is the first listener's report that it cannot stop accepting. The next one, its report
            // that it cannot shut down, throws.
            logs.Spare = 1;
            logs.Fails = true;

            Exception? thrown = Assert.Catch(() => acceptor.Stop(true));

            logs.Fails = false;
            Connections(reactors[0]).TryRemove(-1, out _);
            Assert.Multiple(() =>
            {
                Assert.That(logs.Thrown, Does.Contain(thrown), "the failure of the listener was not reported");
                Assert.That(reactors[1].ReactorState, Is.EqualTo(ThreadedSocketReactor.State.SHUTDOWN_COMPLETE),
                    "the listener after the failing one was not shut down");
                Assert.That(acceptor.Start, Throws.Nothing, "the acceptor could not be started again");
                Assert.That(() => Connect(second), Throws.Nothing,
                    "the listener after the failing one does not listen after Start");
            });
        }
        finally
        {
            logs.Fails = false;
            Connections(reactors[0]).TryRemove(-1, out _);
            reactors.ForEach(reactor => reactor.Shutdown());
            acceptor.Dispose();
        }
    }

    // The first listener is made to fail its shutdown: without its TcpListener it throws, and the log that it reports
    // that to throws too.
    [Test]
    public void DisposeShutsDownTheListenersAfterOneThatFailsToShutDown()
    {
        SessionSettings settings = TwoSessions();
        foreach (SessionID id in settings.GetSessions())
            settings.Get(id).SetString(SessionSettings.SOCKET_ACCEPT_PORT, FreePort().ToString());
        var logs = new FailingLogFactory();
        var acceptor = new ThreadedSocketAcceptor(new NullApplication(), new MemoryStoreFactory(), settings, logs);
        List<ThreadedSocketReactor> reactors = [.. Reactors(acceptor)];
        TcpListener? taken = null;
        try
        {
            Assert.That(reactors, Has.Count.EqualTo(2), "the sessions do not have a listener each");
            reactors.ForEach(reactor => reactor.Start());
            int port = ((IPEndPoint)reactors[1].Listener.LocalEndpoint).Port;
            FieldInfo field = typeof(ThreadedSocketReactor)
                .GetField("_tcpListener", BindingFlags.Instance | BindingFlags.NonPublic)!;
            taken = (TcpListener)field.GetValue(reactors[0])!;
            field.SetValue(reactors[0], null);
            logs.Fails = true;

            Exception? thrown = null;
            try { acceptor.Dispose(); }
            catch (Exception e) { thrown = e; }

            Assert.Multiple(() =>
            {
                Assert.That(logs.Thrown, Does.Contain(thrown), "the failure of the listener was not reported");
                AssertPortIsFree(port, "the listener after the failing one is still bound");
                Assert.That(Session.LookupSession(settings.GetSessions().First()), Is.Null, "a session is still registered");
                Assert.That(logs.Open, Is.Zero, "a log was not closed");
            });
        }
        finally
        {
            logs.Fails = false;
            taken?.Stop();
            reactors.ForEach(reactor => reactor.Shutdown());
            acceptor.Dispose();
        }
    }

    // A subclass can reach Dispose(false), which marks the acceptor disposed and releases nothing.
    private sealed class DisposeFalseAcceptor(SessionSettings settings)
        : ThreadedSocketAcceptor(new NullApplication(), new MemoryStoreFactory(), settings, new NullLogFactory())
    {
        public void DisposeFalse() => Dispose(false);
    }

    [Test]
    public void StartAndAddSessionAfterDisposeFalseAreRefused()
    {
        SessionSettings settings = TwoSessions();
        int port = FreePort();
        foreach (SessionID id in settings.GetSessions())
            settings.Get(id).SetString(SessionSettings.SOCKET_ACCEPT_PORT, port.ToString());
        List<SessionID> ids = [.. settings.GetSessions()];
        var late = new SessionID("FIX.4.4", "ctorleak", "afterfalse");
        var acceptor = new DisposeFalseAcceptor(settings);
        try
        {
            acceptor.DisposeFalse();

            Assert.Multiple(() =>
            {
                Assert.That(acceptor.Start, Throws.TypeOf<ObjectDisposedException>()
                    .With.Property(nameof(ObjectDisposedException.ObjectName)).EqualTo(nameof(DisposeFalseAcceptor)));
                AssertPortIsFree(port, "a listener was bound");
                Assert.That(() => acceptor.AddSession(late, new SettingsDictionary()),
                    Throws.TypeOf<ObjectDisposedException>(), "AddSession was not refused");
                Assert.That(Session.LookupSession(late), Is.Null, "a session was registered");
            });
        }
        finally
        {
            // Dispose does nothing after Dispose(false), so the listeners and sessions are released here.
            foreach (ThreadedSocketReactor reactor in Reactors(acceptor))
                reactor.Shutdown();
            foreach (SessionID id in ids.Append(late))
                Session.LookupSession(id)?.Dispose();
        }
    }
}
