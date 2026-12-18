using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using AwesomeAssertions;
using NSubstitute;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Store;

namespace UnitTests;

[TestFixture]
public class SessionIdentityTests : ReportSessionFixture
{
    public interface IReportingApp : IApplication, IStoreLifecycleObserver, IResendObserver { }

    internal static bool UnderLock(Session session) => Monitor.IsEntered(
        typeof(Session).GetField("_sync", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!);

    [Test]
    public void SameTickResetsAdvanceAndReplacementRecognisesTheSameStore()
    {
        var store = Substitute.For<IMessageStore>();
        store.CreationTime.Returns(new MemoryStore().CreationTime);
        var app = Substitute.For<IApplication>();
        var session = Track(new ReportSession(app, store));
        var first = session.StoreIncarnation;
        session.Reset("first");
        var second = session.StoreIncarnation;
        session.Reset("second");
        second.Ticks.Should().Be(first.Ticks + 1);
        session.StoreIncarnation.Ticks.Should().Be(second.Ticks + 1);
        var replacement = Track(new ReportSession(app, store, id: session.SessionID));
        replacement.StoreIncarnation.Should().Be(session.StoreIncarnation);
    }

    [Test]
    public void ReopeningTheFileStorePreservesIdentityAtDiskPrecision()
    {
        string path = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            var app = Substitute.For<IApplication>();
            var id = new SessionID("FIX.4.2", "REOPEN", "PEER");
            StoreIncarnation incarnation;
            using (var session = new ReportSession(app, new FileStore(path, id), id: id))
            {
                session.Reset("new store");
                incarnation = session.StoreIncarnation;
            }
            using var other = new ReportSession(app, new FileStore(path, id), id: id);
            other.StoreIncarnation.Should().Be(incarnation);
        }
        finally
        {
            System.IO.Directory.Delete(path, true);
        }
    }

    [TestCase("ResetOnLogon")]
    [TestCase("Reset requested by counterparty")]
    [TestCase("ResetOnLogout")]
    [TestCase("ResetOnDisconnect")]
    public void ResetObserverRunsOnceOutsideEvenNestedLocksAndCannotChangeOutcome(string cause)
    {
        var app = Substitute.For<IReportingApp>();
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        var session = Track(new ReportSession(app, responder: responder));
        var previous = session.StoreIncarnation;
        var events = new List<(StoreIncarnation, StoreIncarnation, string, bool)>();
        app.When(x => x.OnStoreReset(session.SessionID, Arg.Any<StoreIncarnation>(),
            Arg.Any<StoreIncarnation>(), Arg.Any<string>())).Do(c =>
        {
            events.Add((c.ArgAt<StoreIncarnation>(1), c.ArgAt<StoreIncarnation>(2), c.Arg<string>(), UnderLock(session)));
            throw new InvalidOperationException();
        });
        session.ResetOnLogon = cause == "ResetOnLogon";
        session.ResetOnLogout = cause == "ResetOnLogout";
        session.ResetOnDisconnect = cause == "ResetOnDisconnect";
        session.Connect(responder, cause == "Reset requested by counterparty");
        if (session.ResetOnLogout) session.NextFrom(responder, session.Frame(new QuickFix.FIX42.Logout(), 2));
        if (session.ResetOnDisconnect) session.Disconnect("test");
        session.StoreIncarnation.Ticks.Should().BeGreaterThan(previous.Ticks);
        events.Should().Equal((previous, session.StoreIncarnation, cause, false));
        session.ObserverFaultCount.Should().Be(1);
        session.IsLoggedOn.Should().Be(!session.ResetOnLogout && !session.ResetOnDisconnect);
    }

    [TestCase(ReplayDecision.Approved, ResponderResult.WroteLocally)]
    [TestCase(ReplayDecision.ApplicationThrew, ResponderResult.NotReached)]
    [TestCase(ReplayDecision.Approved, ResponderResult.ReturnedFalse)]
    [TestCase(ReplayDecision.Approved, ResponderResult.Threw)]
    [TestCase(ReplayDecision.RefusedByToApp, ResponderResult.NotReached)]
    [TestCase(ReplayDecision.Stopped, ResponderResult.NotReached)]
    public void ReplayUsesTheStoreReadBeforeApprovalAndReportsOnlyItsOwnAttempt(ReplayDecision decision, ResponderResult expected)
    {
        var app = Substitute.For<IReportingApp>();
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        var session = Track(new ReportSession(app, responder: responder));
        session.Connect(responder);
        var original = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        original.MsgSeqNum.Should().Be(2);
        var reports = new List<ReplayReport>();
        bool locked = false;
        app.When(x => x.OnResent(session.SessionID, Arg.Any<ReplayReport>())).Do(c =>
        {
            locked = UnderLock(session);
            reports.Add(c.Arg<ReplayReport>());
            throw new InvalidOperationException();
        });
        app.When(x => x.ToApp(Arg.Any<Message>(), session.SessionID)).Do(_ =>
        {
            if (decision == ReplayDecision.ApplicationThrew)
                throw new InvalidOperationException("application error");
            if (decision == ReplayDecision.RefusedByToApp) throw new DoNotSend();
            if (decision == ReplayDecision.Stopped) session.Reset("mid replay");
        });
        responder.Send(Arg.Any<string>()).Returns(_ => expected == ResponderResult.Threw
            ? throw new System.IO.IOException() : expected == ResponderResult.WroteLocally);
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.ResendRequest(new BeginSeqNo(2), new EndSeqNo(2)), 2));
        var report = reports.Should().ContainSingle().Which;
        locked.Should().BeFalse();
        report.MsgSeqNum.Should().Be(2);
        report.StoreIncarnation.Should().Be(original.StoreIncarnation);
        report.Decision.Should().Be(decision);
        report.Responder.Should().Be(expected);
        if (expected == ResponderResult.NotReached) report.Connection.Should().BeNull();
        else report.TransportSerial.Should().Be(original.Connection!.TransportSerial);
        session.ObserverFaultCount.Should().Be(1);
    }
}
