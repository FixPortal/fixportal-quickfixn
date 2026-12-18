using System;
using System.Collections.Generic;
using AwesomeAssertions;
using NSubstitute;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using UnitTests.SessionTestSupport;

namespace UnitTests;

[TestFixture]
public class AdmissionRejectTests
{
    private sealed class RejectingApp : IApplication, IAdmissionRejectObserver
    {
        public UnsupportedMessageType Refusal { get; init; } = new() { BusinessRejectReason = 4 };
        public Action? BeforeThrow { get; set; }
        public List<(ConnectionToken? Arrival, ulong Number, AdmissionRejectResult Result, bool Locked)> Events { get; } = [];

        public void FromApp(Message message, SessionID sessionID)
        {
            BeforeThrow?.Invoke();
            throw Refusal;
        }

        public void OnAdmissionReject(SessionID id, ConnectionToken? arrival, ulong number, AdmissionRejectResult result)
        {
            Events.Add((arrival, number, result, SessionIdentityTests.UnderLock(Session.LookupSession(id)!)));
            throw new InvalidOperationException("observer failure");
        }

        public void ToAdmin(Message message, SessionID sessionID) { }
        public void ToApp(Message message, SessionID sessionID) { }
        public void FromAdmin(Message message, SessionID sessionID) { }
        public void OnCreate(SessionID sessionID) { }
        public void OnLogout(SessionID sessionID) { }
        public void OnLogon(SessionID sessionID) { }
    }

    [TestCase(4, "order-1", 4, true)]
    [TestCase(4, "1234567890123456789012345678901234567890123456789012345678901234", 4, true)]
    [TestCase(4, "12345678901234567890123456789012345678901234567890123456789012345", 4, false)]
    [TestCase(4, "x\u0001y", 4, false)]
    [TestCase(4, "", 4, false)]
    [TestCase(99, "kept", 3, true)]
    [TestCase(null, "id-only", 3, true)]
    [TestCase(null, null, 3, false)]
    public void ValidatesTheWireFieldsAndCountsEachRefusalOnce(int? reason, string? id, int expected, bool includeId)
    {
        var app = new RejectingApp { Refusal = new() { BusinessRejectReason = reason, BusinessRejectRefId = id } };
        var responder = new MockResponder();
        using var session = new ReportSession(app, responder: responder);
        session.Connect(responder);
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
        session.NextTargetMsgSeqNum.Should().Be(3);
        var reject = responder.MsgLookup[MsgType.BUSINESS_MESSAGE_REJECT].Should().ContainSingle().Which;
        reject.GetInt(Tags.BusinessRejectReason).Should().Be(expected);
        reject.GetULong(Tags.RefSeqNum).Should().Be(2);
        reject.GetString(Tags.RefMsgType).Should().Be("D");
        reject.IsSetField(Tags.BusinessRejectRefID).Should().Be(includeId);
        if (includeId) reject.GetString(Tags.BusinessRejectRefID).Should().Be(id);
        if (reason == null && id == null)
        {
            app.Events.Should().BeEmpty();
            return;
        }
        var observed = app.Events.Should().ContainSingle().Which;
        observed.Locked.Should().BeFalse();
        observed.Number.Should().Be(2);
        observed.Arrival!.TransportSerial.Should().Be(session.CaptureConnection()!.TransportSerial);
        observed.Result.Status.Should().Be(AdmissionRejectStatus.Consumed);
        observed.Result.Report!.Responder.Should().Be(ResponderResult.WroteLocally);
        session.ObserverFaultCount.Should().Be(1);
    }

    [Test]
    public void FailedBuildLeavesAGapAndTheReplayClosesIt()
    {
        var factory = Substitute.For<IMessageFactory>();
        var real = new DefaultMessageFactory();
        factory.Create(Arg.Any<string>(), Arg.Any<ApplVerID>(), Arg.Any<string>())
            .Returns(c => real.Create(c.ArgAt<string>(0), c.Arg<ApplVerID>(), c.ArgAt<string>(2)));
        bool fail = true;
        factory.Create(Arg.Any<string>(), Arg.Any<string>()).Returns(c =>
        {
            if (fail && c.ArgAt<string>(1) == MsgType.BUSINESS_MESSAGE_REJECT)
                throw new InvalidOperationException("could not build");
            return real.Create(c.ArgAt<string>(0), c.ArgAt<string>(1));
        });
        var app = new RejectingApp();
        var responder = new MockResponder();
        using var session = new ReportSession(app, responder: responder, messages: factory);
        session.Connect(responder);
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
        session.NextTargetMsgSeqNum.Should().Be(2);
        var failed = app.Events.Should().ContainSingle().Which.Result;
        failed.Status.Should().Be(AdmissionRejectStatus.NotConsumed);
        failed.Report.Should().BeNull();
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 3));
        responder.MsgLookup[MsgType.RESEND_REQUEST].Should().ContainSingle().Which.GetULong(Tags.BeginSeqNo).Should().Be(2);
        fail = false;
        var replay = new QuickFix.FIX42.NewOrderSingle();
        replay.Header.SetField(new PossDupFlag(true));
        replay.Header.SetField(new OrigSendingTime(new DateTime(2026, 12, 18, 9, 59, 0, DateTimeKind.Utc)));
        session.NextFrom(responder, session.Frame(replay, 2));
        session.NextTargetMsgSeqNum.Should().Be(4);
        app.Events.Should().HaveCount(3);
        app.Events[1].Result.Status.Should().Be(AdmissionRejectStatus.Consumed);
        app.Events[2].Result.Status.Should().Be(AdmissionRejectStatus.Consumed);
        responder.GetCount(MsgType.BUSINESS_MESSAGE_REJECT).Should().Be(2);
    }

    [Test]
    public void ThrowAfterTheIncrementRetainsTheConsumedNumberAndTheSendReport()
    {
        var app = new RejectingApp();
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        using var session = new ReportSession(app, responder: responder);
        session.Connect(responder);
        responder.Send(Arg.Any<string>()).Returns<bool>(_ => throw new System.IO.IOException());
        session.Next(session.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
        session.NextTargetMsgSeqNum.Should().Be(3);
        var observed = app.Events.Should().ContainSingle().Which;
        observed.Arrival.Should().BeNull();
        observed.Result.Status.Should().Be(AdmissionRejectStatus.Consumed);
        observed.Result.Report!.Responder.Should().Be(ResponderResult.Threw);
        observed.Result.Report.Failure.Should().BeOfType<System.IO.IOException>();
    }

    [Test]
    public void ResetDuringTheCallbackMakesTheArrivalStaleAndSendsNothing()
    {
        var app = new RejectingApp();
        var responder = new MockResponder();
        using var session = new ReportSession(app, responder: responder);
        session.Connect(responder);
        var arrival = session.CaptureConnection()!;
        app.BeforeThrow = () => session.Reset("during admission");
        session.NextFrom(responder, session.Frame(new QuickFix.FIX42.NewOrderSingle(), 2));
        var observed = app.Events.Should().ContainSingle().Which;
        observed.Arrival!.StoreIncarnation.Should().Be(arrival.StoreIncarnation);
        observed.Result.Status.Should().Be(AdmissionRejectStatus.SequenceStale);
        session.NextTargetMsgSeqNum.Should().Be(1);
        responder.GetCount(MsgType.BUSINESS_MESSAGE_REJECT).Should().Be(0);
    }
}
