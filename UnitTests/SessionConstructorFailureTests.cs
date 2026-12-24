using System;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using NUnit.Framework;
using QuickFix;
using QuickFix.Store;

namespace UnitTests;

// A session whose constructor fails after it opened its store has no owner: it has to release what it took.
[TestFixture]
public class SessionConstructorFailureTests
{
    private static readonly InvalidOperationException Failure = new("refused");

    private static SessionID NewId() => new("FIX.4.2", Guid.NewGuid().ToString("N"), "PEER");

    // Records its release. With resetFails it also reports no creation time, so the constructor resets it.
    private sealed class Store(bool resetFails) : MemoryStore, IMessageStore
    {
        public bool Released { get; private set; }

        DateTime? IMessageStore.CreationTime => resetFails ? null : CreationTime;

        void IMessageStore.Reset()
        {
            if (resetFails) throw Failure;
            Reset();
        }

        protected override void Dispose(bool disposing)
        {
            Released |= disposing;
            base.Dispose(disposing);
        }
    }

    private sealed class RefusingApplication : NullApplication, IApplication
    {
        public Session? Seen { get; private set; }

        void IApplication.OnCreate(SessionID sessionId)
        {
            Seen = Session.LookupSession(sessionId);
            throw Failure;
        }
    }

    [Test]
    public void OnCreateThatThrowsLeavesNothingBehind()
    {
        SessionID id = NewId();
        var store = new Store(resetFails: false);
        var app = new RefusingApplication();

        try
        {
            Action create = () => _ = new ReportSession(app, store, id: id);

            using (new AssertionScope())
            {
                create.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(Failure);
                app.Seen.Should().NotBeNull("the application is told about a registered session");
                app.Seen?.Disposed.Should().BeTrue("the failed session must be marked disposed");
                Session.LookupSession(id).Should().BeNull("the failed session must not stay registered");
                store.Released.Should().BeTrue("the failed session must close the store it opened");
            }
        }
        finally
        {
            // When a leak is present, keep it from outliving the test that found it.
            Session.LookupSession(id)?.Dispose();
        }
    }

    [Test]
    public void ResetThatThrowsReleasesTheStoreAndKeepsTheLiveSession()
    {
        SessionID id = NewId();
        using var live = new ReportSession(new NullApplication(), id: id);
        var store = new Store(resetFails: true);

        Action create = () => _ = new ReportSession(new NullApplication(), store, id: id);

        using (new AssertionScope())
        {
            create.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(Failure);
            store.Released.Should().BeTrue("the failed session must close the store it opened");
            Session.LookupSession(id).Should().BeSameAs(live, "a session that never registered must not unregister another");
        }
    }

    // The two ways a session can fail after it has registered: in its constructor, and in the factory that built it.
    [TestCase(false)]
    [TestCase(true)]
    public void SessionThatFailsAfterItRegisteredKeepsTheLiveSessionWithItsIdRegistered(bool inFactory)
    {
        SessionID id = NewId();
        using var live = new ReportSession(new NullApplication(), id: id);
        var app = new RefusingApplication();

        Action create;
        if (inFactory)
        {
            var settings = new SettingsDictionary();
            settings.SetString(SessionSettings.USE_DATA_DICTIONARY, "N");
            settings.SetString(SessionSettings.CONNECTION_TYPE, "acceptor");
            settings.SetString(SessionSettings.START_TIME, "00:00:00");
            settings.SetString(SessionSettings.END_TIME, "00:00:00");
            // Refused when the settings are applied, after the session was constructed.
            settings.SetString(SessionSettings.CHECK_LATENCY, "maybe");
            create = () => new SessionFactory(new NullApplication(), new MemoryStoreFactory()).Create(id, settings);
        }
        else
        {
            create = () => _ = new ReportSession(app, new Store(resetFails: false), id: id);
        }

        using (new AssertionScope())
        {
            if (inFactory)
            {
                create.Should().Throw<ConfigError>();
            }
            else
            {
                create.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(Failure);
                app.Seen.Should().NotBeSameAs(live, "the application is told about the new session");
            }

            Session.LookupSession(id).Should().BeSameAs(live, "the failed session must not unregister the live one");
        }
    }
}
