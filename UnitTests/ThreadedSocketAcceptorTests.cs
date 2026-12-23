using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using QuickFix;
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
    // Nothing in the folder is deleted.
    private static readonly string CtorLeakDir = Path.Combine(TestContext.CurrentContext.TestDirectory, "ctor-leak");

    private static SessionSettings TwoSessions()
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
    private static void DisposeLeftovers(SecondCreateFailsStoreFactory failing, SessionSettings settings)
    {
        failing.FirstSession?.Dispose();
        foreach (SessionID id in settings.GetSessions())
            Session.LookupSession(id)?.Dispose();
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
            Session created = failing.FirstSession!;

            Assert.Multiple(() =>
            {
                Assert.That(error!.InnerException, Is.SameAs(failing.Failure));
                Assert.That(created.Disposed, Is.True, "the session created before the failure was not disposed");
                Assert.That(Session.LookupSession(created.SessionID), Is.Null,
                    "the session created before the failure is still registered");
                foreach (string file in Directory.GetFiles(CtorLeakDir))
                {
                    Assert.That(
                        () => new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(),
                        Throws.Nothing,
                        $"{Path.GetFileName(file)} is still open");
                }

                // What a host does next: build and start an acceptor over the same store, in the same process.
                Assert.That(
                    () =>
                    {
                        using var retry = new ThreadedSocketAcceptor(
                            new NullApplication(), new FileStoreFactory(settings), settings, new FileLogFactory(settings));
                        retry.Start();
                    },
                    Throws.Nothing,
                    "a second acceptor over the same store could not be built and started");
            });
        }
        finally
        {
            DisposeLeftovers(failing, settings);
        }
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
            });
        }
        finally
        {
            DisposeLeftovers(failing, settings);
        }
    }

    [Test]
    public void AddSessionThatThrowsCanBeAddedAgain()
    {
        SessionSettings settings = TwoSessions();
        using var acceptor = new ThreadedSocketAcceptor(
            new NullApplication(), new MemoryStoreFactory(), settings, new NullLogFactory());
        var id = new SessionID("FIX.4.4", "ctorleak", "added");
        HashSet<SessionID> before = settings.GetSessions();

        // A dictionary file that does not exist: the session is refused before it is constructed.
        var bad = new SettingsDictionary();
        bad.SetString(SessionSettings.USE_DATA_DICTIONARY, "Y");
        bad.SetString(SessionSettings.DATA_DICTIONARY, Path.Combine(CtorLeakDir, "no-such-dictionary.xml"));

        Assert.That(() => acceptor.AddSession(id, bad), Throws.InstanceOf<IOException>());

        Assert.Multiple(() =>
        {
            Assert.That(settings.GetSessions(), Is.EquivalentTo(before), "the settings of the failed session were kept");
            // The defaults give a new dictionary everything a session needs.
            Assert.That(acceptor.AddSession(id, new SettingsDictionary()), Is.True,
                "a corrected session with the same ID was refused");
            Assert.That(Session.LookupSession(id), Is.Not.Null, "the corrected session cannot be looked up");
        });
    }
}
