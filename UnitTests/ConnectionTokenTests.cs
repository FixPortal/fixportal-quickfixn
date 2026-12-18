using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using NSubstitute;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;

namespace UnitTests;

[TestFixture]
public class ConnectionTokenTests : ReportSessionFixture
{
    [Test]
    public void LiveAndQueuedFramesShareTheReaderScopeAndRestoreItOnThrow()
    {
        var app = Substitute.For<IApplication>();
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        var session = Track(new ReportSession(app, responder: responder));
        var arrivals = new List<(ulong, ConnectionToken?)>();
        app.When(x => x.FromApp(Arg.Any<Message>(), session.SessionID)).Do(c =>
        {
            ulong number = c.Arg<Message>().Header.GetULong(Tags.MsgSeqNum);
            arrivals.Add((number, Session.CurrentInbound));
            if (number == 4) throw new InvalidOperationException();
        });
        session.Connect(responder);
        var token = session.CaptureConnection()!;
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 3));
        arrivals.Should().BeEmpty();
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
        Action last = () => session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 4));
        last.Should().Throw<InvalidOperationException>();
        arrivals.Should().HaveCount(3);
        arrivals[0].Item1.Should().Be(2);
        arrivals[1].Item1.Should().Be(3);
        arrivals[2].Item1.Should().Be(4);
        arrivals[0].Item2!.TransportSerial.Should().Be(token.TransportSerial);
        arrivals[0].Item2!.StoreIncarnation.Should().Be(session.StoreIncarnation);
        arrivals[1].Item2.Should().BeSameAs(arrivals[0].Item2);
        Session.CurrentInbound.Should().BeNull();
    }

    [Test]
    public void NestedSyntheticAndMaintenanceCallsMaskThenRestoreTheReader()
    {
        var app = Substitute.For<IApplication>();
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        var live = Track(new ReportSession(app, responder: responder));
        var synthetic = Track(new ReportSession(app, responder: responder));
        var initiator = Track(new ReportSession(app, responder: responder, initiator: true));
        live.Connect(responder);
        synthetic.Connect(responder);
        var seen = new List<ConnectionToken?>();
        app.When(x => x.FromApp(Arg.Any<Message>(), synthetic.SessionID)).Do(_ => seen.Add(Session.CurrentInbound));
        app.When(x => x.ToAdmin(Arg.Any<Message>(), initiator.SessionID)).Do(_ => seen.Add(Session.CurrentInbound));
        app.When(x => x.FromApp(Arg.Any<Message>(), live.SessionID)).Do(_ =>
        {
            seen.Add(Session.CurrentInbound);
            synthetic.Next(synthetic.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
            initiator.Next();
            seen.Add(Session.CurrentInbound);
        });
        live.NextFrom(responder, live.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
        seen.Should().HaveCount(4);
        seen[0]!.SessionID.Should().Be(live.SessionID);
        seen[1].Should().BeNull();
        seen[2].Should().BeNull();
        seen[3].Should().BeSameAs(seen[0]);
        Session.CurrentInbound.Should().BeNull();
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public void CloseUsesTheCurrentPolicyAndReportsWhetherTheStoreActuallyReset(bool onLogon, bool onDisconnect)
    {
        var responder = Substitute.For<IResponder>();
        using var session = new ReportSession(Substitute.For<IApplication>(), responder: responder)
        {
            ResetOnLogon = onLogon, ResetOnLogout = true, ResetOnDisconnect = onDisconnect
        };
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        session.ResetOnDisconnect = !onDisconnect;
        var close = report.Connection!.TryDisconnect("impaired");
        report.ResetPolicyObserved.Should().Be(new ResetPolicy(onLogon, true, onDisconnect));
        close.Status.Should().Be(CloseStatus.Closed);
        close.StoreResetApplied.Should().Be(!onDisconnect);
        session.CaptureConnection().Should().BeNull();
        report.Connection.TryDisconnect("repeat").Status.Should().Be(CloseStatus.AlreadyClosed);
        responder.Received(1).Disconnect();
    }

    [Test]
    public void SuccessorWriteAndCloseBothBelongToTheSuccessor()
    {
        var first = Substitute.For<IResponder>();
        var next = Substitute.For<IResponder>();
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: first));
        var old = session.CaptureConnection()!;
        session.SetResponder(next);
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.Responder.Should().Be(ResponderResult.ReturnedFalse);
        report.Connection!.TransportSerial.Should().BeGreaterThan(old.TransportSerial);
        report.Connection.TransportSerial.Should().Be(session.CaptureConnection()!.TransportSerial);
        old.TryDisconnect("stale").Status.Should().Be(CloseStatus.NotCurrent);
        next.DidNotReceive().Disconnect();
        report.Connection.TryDisconnect("current").Status.Should().Be(CloseStatus.Closed);
        next.Received(1).Disconnect();
    }

    [Test]
    public void ReentrantReplacementWhileClosingIsNeitherClearedNorReset()
    {
        var first = Substitute.For<IResponder>();
        var replacement = Substitute.For<IResponder>();
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: first));
        session.ResetOnDisconnect = true;
        var old = session.CaptureConnection()!;
        first.When(x => x.Disconnect()).Do(_ => session.SetResponder(replacement));
        var closed = old.TryDisconnect("expired");
        closed.Status.Should().Be(CloseStatus.Closed);
        closed.StoreResetApplied.Should().BeFalse();
        session.StoreIncarnation.Should().Be(old.StoreIncarnation);
        session.CaptureConnection()!.TransportSerial.Should().BeGreaterThan(old.TransportSerial);
        replacement.DidNotReceive().Disconnect();
    }

    [Test]
    public void ReplacementSessionHasANewerSerialAndRejectsTheOldToken()
    {
        var responder = Substitute.For<IResponder>();
        var app = Substitute.For<IApplication>();
        var old = Track(new ReportSession(app, responder: responder));
        var token = old.CaptureConnection()!;
        var replacement = Track(new ReportSession(app, responder: responder, id: old.SessionID));
        replacement.CaptureConnection()!.TransportSerial.Should().BeGreaterThan(token.TransportSerial);
        token.TryDisconnect("stale").Status.Should().Be(CloseStatus.NotCurrent);
        responder.DidNotReceive().Disconnect();
        old.Dispose();
        replacement.CaptureConnection()!.TryDisconnect("active").Status.Should().Be(CloseStatus.Closed);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ConnectionToken ReleaseSession()
    {
        using var session = new ReportSession(new SessionTestSupport.MockApplication(), responder: new SessionTestSupport.MockResponder());
        return session.CaptureConnection()!;
    }

    [Test]
    public void HoldingATokenDoesNotKeepTheSessionAlive()
    {
        var token = ReleaseSession();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        token.TryDisconnect("released").Status.Should().Be(CloseStatus.ObjectGone);
    }
}
