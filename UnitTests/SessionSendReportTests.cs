using System;
using AwesomeAssertions;
using NSubstitute;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Store;

namespace UnitTests;

public abstract class ReportSessionFixture
{
    private readonly System.Collections.Generic.Stack<ReportSession> _sessions = new();

    // The substitutes retain callbacks until the test ends. Keep their sessions alive until teardown.
    private protected ReportSession Track(ReportSession session)
    {
        _sessions.Push(session);
        return session;
    }

    [TearDown]
    public void DisposeSessions()
    {
        while (_sessions.TryPop(out var session)) session.Dispose();
    }
}

internal sealed class ReportSession : Session
{
    private static SessionSchedule Schedule()
    {
        var config = new SettingsDictionary();
        config.SetString(SessionSettings.START_TIME, "00:00:00");
        config.SetString(SessionSettings.END_TIME, "00:00:00");
        return new SessionSchedule(config);
    }

    private sealed class StoreFactory(IMessageStore store) : IMessageStoreFactory
    {
        public IMessageStore Create(SessionID sessionId) => store;
    }

    public ReportSession(IApplication app, IMessageStore? store = null, IResponder? responder = null,
        IOutboundSendJournal? journal = null, ILogFactory? log = null, SessionID? id = null,
        IMessageFactory? messages = null, bool initiator = false)
        : base(initiator, app, new StoreFactory(store ?? new MemoryStore()),
            id ?? new SessionID("FIX.4.2", Guid.NewGuid().ToString("N"), "PEER"),
            new DataDictionaryProvider(), Schedule(), 30, new LogFactoryAdapter(log ?? new NullLogFactory()),
            messages ?? new DefaultMessageFactory(), "FIX.4.2", outboundSendJournal: journal)
    {
        CheckLatency = false;
        if (responder != null) SetResponder(responder);
    }

    public bool Explicit(Message message, ulong sequence) => SendRaw(message, sequence);

    public string Frame(Message message, ulong sequence)
    {
        message.Header.SetField(new SenderCompID(SessionID.TargetCompID));
        message.Header.SetField(new TargetCompID(SessionID.SenderCompID));
        message.Header.SetField(new MsgSeqNum(sequence));
        message.Header.SetField(new SendingTime(new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc)));
        return message.ConstructString();
    }

    public void Connect(IResponder responder, bool peerReset = false)
    {
        var logon = new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30));
        if (peerReset) logon.SetField(new ResetSeqNumFlag(true));
        NextFrom(responder, Frame(logon, 1));
        IsLoggedOn.Should().BeTrue();
    }
}

[TestFixture]
public class SessionSendReportTests : ReportSessionFixture
{
    [Test]
    public void RefusingStoreCanConsumeTheNumberWithoutWritingToTheResponder()
    {
        var store = Substitute.For<IMessageStore>();
        store.CreationTime.Returns(new MemoryStore().CreationTime);
        store.NextSenderMsgSeqNum = 7;
        store.SetAndIncrNextSenderMsgSeqNum(7, Arg.Any<string>()).Returns(_ =>
        {
            store.NextSenderMsgSeqNum++;
            return false;
        });
        var session = Track(new ReportSession(Substitute.For<IApplication>(), store, Substitute.For<IResponder>()));
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.MsgSeqNum.Should().Be(7);
        report.SequenceConsumed.Should().Be(SequenceConsumption.Yes);
        report.Storage.Should().Be(StorageResult.StoreRefused);
        report.TransportAttempted.Should().BeFalse();
        report.Connection.Should().BeNull();
        report.Failure.Should().BeOfType<InvalidOperationException>();
    }

    [Test]
    public void ThrowingStoreDoesNotTurnAnUncertainIncrementIntoARefusal()
    {
        var store = Substitute.For<IMessageStore>();
        store.CreationTime.Returns(new MemoryStore().CreationTime);
        store.NextSenderMsgSeqNum = 1;
        var fault = new System.IO.IOException();
        store.SetAndIncrNextSenderMsgSeqNum(1, Arg.Any<string>()).Returns(_ => throw fault);
        var session = Track(new ReportSession(Substitute.For<IApplication>(), store));
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.Failure.Should().BeSameAs(fault);
        report.Storage.Should().Be(StorageResult.StoreThrew);
        report.SequenceConsumed.Should().Be(SequenceConsumption.Unknown);
        report.Responder.Should().Be(ResponderResult.NotReached);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ApplicationFaultStopsBeforePersist(bool refuses)
    {
        var app = Substitute.For<IApplication>();
        Exception fault = refuses ? new DoNotSend() : new InvalidOperationException();
        app.When(x => x.ToApp(Arg.Any<Message>(), Arg.Any<SessionID>())).Do(_ => throw fault);
        var session = Track(new ReportSession(app));
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.Application.Should().Be(refuses ? ApplicationResult.RefusedByToApp : ApplicationResult.Threw);
        report.SequenceConsumed.Should().Be(SequenceConsumption.No);
        report.Storage.Should().Be(StorageResult.NotReached);
        session.NextSenderMsgSeqNum.Should().Be(1);
        Action send = () => session.Send(new QuickFix.FIX42.NewOrderSingle());
        if (refuses) session.Send(new QuickFix.FIX42.NewOrderSingle()).Should().BeFalse();
        else send.Should().Throw<InvalidOperationException>().Which.Should().BeSameAs(fault);
    }

    [TestCase(ResponderResult.NoResponder, false)]
    [TestCase(ResponderResult.WroteLocally, true)]
    [TestCase(ResponderResult.ReturnedFalse, true)]
    [TestCase(ResponderResult.Threw, false)]
    public void PersistenceAndTransportAreIndependent(ResponderResult expected, bool persist)
    {
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(_ => expected == ResponderResult.Threw
            ? throw new System.IO.IOException() : expected == ResponderResult.WroteLocally);
        using var session = new ReportSession(Substitute.For<IApplication>(),
            responder: expected == ResponderResult.NoResponder ? null : responder) { PersistMessages = persist };
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.Application.Should().Be(ApplicationResult.Accepted);
        report.SequenceConsumed.Should().Be(SequenceConsumption.Yes);
        report.Storage.Should().Be(persist ? StorageResult.Stored : StorageResult.NotPersisting);
        report.Responder.Should().Be(expected);
        report.TransportAttempted.Should().Be(expected != ResponderResult.NoResponder);
        (report.Connection != null).Should().Be(report.TransportAttempted);
        report.LoggedOn.Should().BeFalse();
        report.SequenceEpoch.Should().Be(0);
        report.StoreIncarnation.Should().Be(session.StoreIncarnation);
        session.NextSenderMsgSeqNum.Should().Be(2);
    }

    [Test]
    public void JournalAndExtendedLogFaultsRetainTheLocalWrite()
    {
        var journal = Substitute.For<IOutboundSendJournal>();
        var fault = new InvalidOperationException();
        journal.Prepare(Arg.Any<SessionID>(), Arg.Any<string>()).Returns(new OutboundSendJournalToken("a"));
        journal.When(x => x.RecordOutcome(Arg.Any<OutboundSendJournalToken>(), OutboundSendDisposition.Transmitted))
            .Do(_ => throw fault);
        var log = Substitute.For<ILog>();
        var logs = Substitute.For<ILogFactory>();
        logs.Create(Arg.Any<SessionID>()).Returns(log);
        var logFault = new System.IO.IOException();
        log.When(x => x.OnIncomingAndOutgoing(Arg.Any<(int, string, string, string)>())).Do(_ => throw logFault);
        var responder = Substitute.For<IResponder>();
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: responder, journal: journal, log: logs));
        var order = new QuickFix.FIX42.NewOrderSingle();
        responder.Send(Arg.Any<string>()).Returns(_ =>
        {
            session.SessionID.SessionLogIdentifiers[order.ToString()] = (7, default);
            return true;
        });
        var report = session.SendWithReport(order);
        report.PostSendFaults.Should().Equal(new SendFault("Journal", fault), new SendFault("LogExtended", logFault));
        report.Responder.Should().Be(ResponderResult.WroteLocally);
        report.SequenceConsumed.Should().Be(SequenceConsumption.Yes);
        Action legacy = () => session.Send(order);
        legacy.Should().Throw<System.IO.IOException>().Which.Should().BeSameAs(logFault);
    }

    [Test]
    public void LegacyExplicitSequenceSkipsPersistenceAndSendOverloadsRespectFlags()
    {
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: responder));
        var order = new QuickFix.FIX42.NewOrderSingle();
        order.Header.SetField(new PossDupFlag(true));
        order.Header.SetField(new OrigSendingTime(new DateTime(2026, 1, 2)));
        session.Explicit(order, 42).Should().BeTrue();
        order.Header.GetULong(Tags.MsgSeqNum).Should().Be(42);
        session.NextSenderMsgSeqNum.Should().Be(1);
        Session.SendToTarget(order, session.SessionID, false, false).Should().BeTrue();
        order.Header.IsSetField(Tags.PossDupFlag).Should().BeTrue();
        order.Header.IsSetField(Tags.OrigSendingTime).Should().BeTrue();
        session.Send(order).Should().BeTrue();
        order.Header.IsSetField(Tags.PossDupFlag).Should().BeFalse();
        order.Header.IsSetField(Tags.OrigSendingTime).Should().BeFalse();
        session.NextSenderMsgSeqNum.Should().Be(3);
    }

    [Test]
    public void LegacyResponderExceptionRetainsTheThrowSiteAndJournalDisposition()
    {
        var journal = Substitute.For<IOutboundSendJournal>();
        journal.Prepare(Arg.Any<SessionID>(), Arg.Any<string>()).Returns(new OutboundSendJournalToken("test"));
        var responder = Substitute.For<IResponder>();
        static bool FailWrite() => throw new System.IO.IOException();
        responder.Send(Arg.Any<string>()).Returns(_ => FailWrite());
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: responder, journal: journal));
        Action send = () => Session.SendToTarget(new QuickFix.FIX42.NewOrderSingle(), session.SessionID);
        send.Should().Throw<System.IO.IOException>().Which.StackTrace.Should().Contain(nameof(FailWrite));
        journal.Received(1).RecordOutcome(new OutboundSendJournalToken("test"), OutboundSendDisposition.Unknown);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PreservedSendIsRememberedWhenItsRejectArrives(bool report)
    {
        var app = Substitute.For<IApplication, IApplicationMessageRejection>();
        var responder = Substitute.For<IResponder>();
        responder.Send(Arg.Any<string>()).Returns(true);
        var session = Track(new ReportSession(app, responder: responder));
        session.Connect(responder);
        var order = new QuickFix.FIX42.NewOrderSingle();
        order.Header.SetField(new PossDupFlag(true));
        if (report) session.SendWithReport(order, false).Responder.Should().Be(ResponderResult.WroteLocally);
        else session.Send(order, false).Should().BeTrue();
        var reject = new QuickFix.FIX42.Reject(new RefSeqNum(2));
        session.NextFrom(responder, session.Frame(reject, 2));
        ((IApplicationMessageRejection)app).Received(1).OnMessageRejected(
            Arg.Any<Message>(), Arg.Any<Message>(), session.SessionID, Arg.Any<string>(), true);
    }

    [Test]
    public void ToAppResetCannotPersistAnOldNumberInTheNewStore()
    {
        var app = Substitute.For<IApplication>();
        var session = Track(new ReportSession(app));
        session.NextSenderMsgSeqNum = 2;
        var original = session.StoreIncarnation;
        app.When(x => x.ToApp(Arg.Any<Message>(), session.SessionID)).Do(_ => session.Reset("during send"));
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.StoreIncarnation.Should().Be(original);
        session.StoreIncarnation.Should().NotBe(original);
        report.Storage.Should().Be(StorageResult.NotReached);
        report.SequenceConsumed.Should().Be(SequenceConsumption.No);
        report.Failure.Should().BeOfType<InvalidOperationException>();
        session.NextSenderMsgSeqNum.Should().Be(1);
    }

    [Test]
    public void LoggerDisconnectBeforeAWriteDoesNotReportAnAttempt()
    {
        var journal = Substitute.For<IOutboundSendJournal>();
        journal.Prepare(Arg.Any<SessionID>(), Arg.Any<string>()).Returns(new OutboundSendJournalToken("test"));
        var responder = Substitute.For<IResponder>();
        var log = Substitute.For<ILog>();
        var logs = Substitute.For<ILogFactory>();
        logs.Create(Arg.Any<SessionID>()).Returns(log);
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: responder, log: logs, journal: journal));
        log.When(x => x.OnOutgoing(Arg.Any<string>())).Do(_ => session.Disconnect("stopped"));
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.TransportAttempted.Should().BeFalse();
        report.Connection.Should().BeNull();
        report.Responder.Should().Be(ResponderResult.NoResponder);
        journal.Received(1).RecordOutcome(new OutboundSendJournalToken("test"), OutboundSendDisposition.NotTransmitted);
        responder.DidNotReceive().Send(Arg.Any<string>());
    }

    [Test]
    public void JournalPrepareFailureConsumesSequenceButNeverReachesTransport()
    {
        var journal = Substitute.For<IOutboundSendJournal>();
        var fault = new System.IO.IOException();
        journal.Prepare(Arg.Any<SessionID>(), Arg.Any<string>()).Returns(_ => throw fault);
        var session = Track(new ReportSession(Substitute.For<IApplication>(), responder: Substitute.For<IResponder>(), journal: journal));
        var report = session.SendWithReport(new QuickFix.FIX42.NewOrderSingle());
        report.Failure.Should().BeSameAs(fault);
        report.SequenceConsumed.Should().Be(SequenceConsumption.Yes);
        report.Storage.Should().Be(StorageResult.Stored);
        report.Connection.Should().NotBeNull();
        report.TransportAttempted.Should().BeFalse();
        report.Responder.Should().Be(ResponderResult.NotReached);
    }

    [Test]
    public void LegacyAdminRefusalPrecedesTheLogonReset()
    {
        var app = Substitute.For<IApplication>();
        int attempts = 0;
        app.When(x => x.ToAdmin(Arg.Any<Message>(), Arg.Any<SessionID>())).Do(_ =>
        {
            if (++attempts == 1) throw new DoNotSend();
        });
        var session = Track(new ReportSession(app));
        session.NextSenderMsgSeqNum = 17;
        var logon = new QuickFix.FIX42.Logon(new EncryptMethod(0), new HeartBtInt(30));
        logon.SetField(new ResetSeqNumFlag(true));
        session.Send(logon).Should().BeFalse();
        session.NextSenderMsgSeqNum.Should().Be(17);
        session.Send(logon).Should().BeFalse();
        logon.Header.GetULong(Tags.MsgSeqNum).Should().Be(1);
        session.NextSenderMsgSeqNum.Should().Be(2);
    }
}
