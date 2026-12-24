using System;
using AwesomeAssertions;
using AwesomeAssertions.Execution;
using NUnit.Framework;
using QuickFix;
using QuickFix.Store;

namespace UnitTests;

[TestFixture]
public class SessionDisposeFailureTests
{
    private static readonly InvalidOperationException Failure = new("store dispose failed");

    private sealed class DisposeFailsStore : MemoryStore
    {
        protected override void Dispose(bool disposing)
        {
            // Never from the finalizer.
            if (disposing) throw Failure;
            base.Dispose(disposing);
        }
    }

    [Test]
    public void DisposeThatThrowsStillUnregistersTheSession()
    {
        var id = new SessionID("FIX.4.2", Guid.NewGuid().ToString("N"), "PEER");
        var session = new ReportSession(new NullApplication(), new DisposeFailsStore(), id: id);

        Action dispose = session.Dispose;

        using (new AssertionScope())
        {
            dispose.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(Failure);
            session.Disposed.Should().BeTrue("the owner has disposed the session, whatever its store did");
            Session.LookupSession(id).Should().BeNull("a disposed session must not stay registered");
            dispose.Should().NotThrow("a second Dispose does not try to close the store again");
        }
    }

    // Two live sessions with one ID: the newer one is the registered one. Disposing either leaves the other registered.
    [TestCase(false)]
    [TestCase(true)]
    public void DisposeOfOneOfTwoSessionsWithOneIdLeavesTheOtherRegistered(bool newerFirst)
    {
        var id = new SessionID("FIX.4.2", Guid.NewGuid().ToString("N"), "PEER");
        using var older = new ReportSession(new NullApplication(), id: id);
        using var newer = new ReportSession(new NullApplication(), id: id);
        Session first = newerFirst ? newer : older;
        Session second = newerFirst ? older : newer;

        using (new AssertionScope())
        {
            Session.LookupSession(id).Should().BeSameAs(newer, "the newer session is the registered one");
            first.Dispose();
            Session.LookupSession(id).Should().BeSameAs(second, "the session that is still open must be registered");
            second.Dispose();
            Session.LookupSession(id).Should().BeNull("no session with the ID is left");
        }
    }
}
