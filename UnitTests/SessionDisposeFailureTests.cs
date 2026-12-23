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
}
