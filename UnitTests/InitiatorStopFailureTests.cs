using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using QuickFix;
using QuickFix.Logger;
using QuickFix.Transport;

namespace UnitTests;

[TestFixture]
public class InitiatorStopFailureTests
{
    // A new folder for every run. Nothing in it is deleted.
    private static readonly string LogDir = Path.Combine(
        TestContext.CurrentContext.TestDirectory, "initiator-stop-failure", Guid.NewGuid().ToString("N"));

    // Three sessions with nothing to connect to.
    private static SessionSettings ThreeSessions(string sender)
    {
        string config = $@"
[DEFAULT]
NonStopSession = Y
ConnectionType = initiator
SocketConnectHost = 127.0.0.1
SocketConnectPort = 1
HeartBtInt = 30
UseDataDictionary = N
FileLogPath = {LogDir}
";
        foreach (string target in new[] { "one", "two", "three" })
            config += $"\n[SESSION]\nBeginString = FIX.4.4\nSenderCompID = {sender}\nTargetCompID = {target}\n";
        return new SessionSettings(new StringReader(config));
    }

    private static void AssertNoLogIsOpen(string sender, string when)
    {
        string[] logs = Directory.GetFiles(LogDir, $"*-{sender}-*");
        Assert.That(logs, Is.Not.Empty, "the sessions wrote no log");
        foreach (string log in logs)
        {
            Assert.That(
                () => new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose(),
                Throws.Nothing,
                $"{Path.GetFileName(log)} is still open {when}");
        }
    }

    // false: Stop. true: Dispose, which stops the initiator and then closes the logs.
    [TestCase(false)]
    [TestCase(true)]
    public void SessionsThatFailToCloseDoNotKeepTheOthersOpen(bool viaDispose)
    {
        string sender = viaDispose ? "stopfailure-dispose" : "stopfailure-stop";
        SessionSettings settings = ThreeSessions(sender);
        var stores = new FailingCloseStoreFactory(failures: 2);
        var initiator = new SocketInitiator(new NullApplication(), stores, settings, new FileLogFactory(settings));
        initiator.Start();
        List<Session> sessions = [.. settings.GetSessions().Select(id => Session.LookupSession(id)!)];

        try
        {
            Exception? thrown = Assert.Catch(() =>
            {
                if (viaDispose)
                    initiator.Dispose();
                else
                    initiator.Stop(true);
            });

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
                Assert.That(initiator.GetSessionIDs(), Is.Empty, "the initiator still has its sessions");
                Assert.That(initiator.IsStopped, Is.True, "the initiator does not count as stopped");
                if (viaDispose)
                    AssertNoLogIsOpen(sender, "after the Dispose that threw");

                Assert.That(initiator.Dispose, Throws.Nothing, "a Dispose after the failure threw");
                AssertNoLogIsOpen(sender, "after the last Dispose");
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
}
