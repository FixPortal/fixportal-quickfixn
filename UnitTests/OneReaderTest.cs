using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NUnit.Framework;
using QuickFix;
using QuickFix.Fields;
using QuickFix.Logger;
using QuickFix.Store;

namespace UnitTests;

/// <summary>
/// A session has one reader at a time, and a message counts only in the sequence it arrived in.
/// </summary>
[TestFixture]
public class OneReaderTest : SessionTestBase
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private sealed class AgeingStore : IMessageStore
    {
        private readonly MemoryStore _inner = new();
        private bool _isFromAnEarlierDay;

        public void Age() => _isFromAnEarlierDay = true;
        public DateTime? CreationTime => _isFromAnEarlierDay ? DateTime.UtcNow.AddDays(-2) : _inner.CreationTime;
        public void Reset()
        {
            _isFromAnEarlierDay = false;
            _inner.Reset();
        }

        public void Get(SeqNumType startSeqNum, SeqNumType endSeqNum, List<string> messages) => _inner.Get(startSeqNum, endSeqNum, messages);
        public bool Set(SeqNumType msgSeqNum, string msg) => _inner.Set(msgSeqNum, msg);
        public SeqNumType NextSenderMsgSeqNum { get => _inner.NextSenderMsgSeqNum; set => _inner.NextSenderMsgSeqNum = value; }
        public SeqNumType NextTargetMsgSeqNum { get => _inner.NextTargetMsgSeqNum; set => _inner.NextTargetMsgSeqNum = value; }
        public void IncrNextSenderMsgSeqNum() => _inner.IncrNextSenderMsgSeqNum();
        public void IncrNextTargetMsgSeqNum() => _inner.IncrNextTargetMsgSeqNum();
        public void Refresh() => _inner.Refresh();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class HookedTap : IFixWireTap
    {
        public Action? DuringNextInbound { get; set; }
        public Action? BeforeReplay { get; init; }

        public void OnInbound(SessionID sessionId, string rawFrame)
        {
            Action? during = DuringNextInbound;
            DuringNextInbound = null;
            during?.Invoke();
        }

        public void OnOutbound(SessionID sessionId, string rawFrame, bool transmitted) { }
        public void OnInboundReplayPrepare(SessionID sessionId, SeqNumType seqNum) => BeforeReplay?.Invoke();
    }

    /// <summary>Runs an action while a message of one type is being built.</summary>
    private sealed class HookedMessageFactory(string hookedType, Action hook) : IMessageFactory
    {
        private readonly DefaultMessageFactory _inner = new();

        public ICollection<string> GetSupportedBeginStrings() => _inner.GetSupportedBeginStrings();
        public Message Create(string beginString, string msgType)
        {
            if (msgType == hookedType)
                hook();
            return _inner.Create(beginString, msgType);
        }
        public Message Create(string beginString, ApplVerID applVerId, string msgType) => _inner.Create(beginString, applVerId, msgType);
        public Group? Create(string beginString, string msgType, int groupCounterTag) => _inner.Create(beginString, msgType, groupCounterTag);
    }

    private sealed class FailingLog : ILogFactory, ILog
    {
        public volatile bool Fails;
        public ILog Create(SessionID sessionId) => this;
        public ILog CreateNonSessionLog() => new NullLog();
        public void Clear() { }
        public void OnIncoming(string msg) { }
        public void OnOutgoing(string msg) { }
        public void OnEvent(string text)
        {
            if (Fails)
                throw new ObjectDisposedException(nameof(FailingLog));
        }
        public void Dispose() { }
    }

    /// <summary>Runs an action when an incoming-message entry starting with some text is logged.</summary>
    private sealed class HookedLog(string start, Action hook) : ILogFactory, ILog
    {
        public ILog Create(SessionID sessionId) => this;
        public ILog CreateNonSessionLog() => new NullLog();
        public void Clear() { }
        public void OnIncoming(string msg)
        {
            if (msg.StartsWith(start, StringComparison.Ordinal))
                hook();
        }
        public void OnOutgoing(string msg) { }
        public void OnEvent(string text) { }
        public void Dispose() { }
    }

    private sealed class SingleStoreFactory(IMessageStore store) : IMessageStoreFactory
    {
        public IMessageStore Create(SessionID sessionId) => store;
    }

    /// <summary>Holds one callback until the test releases it.</summary>
    private sealed class Gate : IDisposable
    {
        private readonly ManualResetEventSlim _entered = new();
        private readonly ManualResetEventSlim _released = new();

        public void Hold()
        {
            _entered.Set();
            _released.Wait(Timeout);
        }

        public void WaitUntilHeld() => Assert.That(_entered.Wait(Timeout), "the handler is reached");
        public void Release() => _released.Set();

        public void Dispose()
        {
            _released.Set();
            _entered.Dispose();
        }
    }

    private sealed class Connection : IDisposable
    {
        private readonly TcpClient _client = new();
        private readonly TcpClient _accepted;
        private readonly ClientHandlerThread _handler;
        private readonly ManualResetEventSlim _exited = new();

        public Connection(params Message[] messages)
        {
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            _client.Connect((IPEndPoint)listener.LocalEndpoint);
            _accepted = listener.AcceptTcpClient();
            _handler = new ClientHandlerThread(_accepted, 1, new SocketSettings(), null,
                new LogFactoryAdapter(new NullLogFactory()));
            _handler.Exited += (_, _) => _exited.Set();
            foreach (Message message in messages)
                _client.GetStream().Write(Encoding.ASCII.GetBytes(message.ConstructString()));
            _handler.Start();
        }

        public bool Ends() => _exited.Wait(Timeout);
        public void StopThread() => _handler.Shutdown("stopped by the engine");

        public void Dispose()
        {
            _handler.Shutdown("test ends");
            _handler.Join();
            _handler.Dispose();
            _accepted.Dispose();
            _client.Dispose();
        }
    }

    [SetUp]
    public void Setup()
    {
        BaseSetup();
        _session!.Disconnect("free the session for the reader");
    }

    [TearDown]
    public void TearDown()
    {
        _session!.Dispose();
        _session2!.Dispose();
    }

    private Session ReplaceSession(bool isInitiator = false, IMessageStore? store = null, IFixWireTap? tap = null,
        IMessageFactory? messageFactory = null, ILogFactory? log = null)
    {
        _session!.Dispose();
        _session = new Session(isInitiator, _application,
            store is null ? new MemoryStoreFactory() : new SingleStoreFactory(store), _sessionId,
            new DataDictionaryProvider(), new SessionSchedule(_config), isInitiator ? 30 : 0,
            new LogFactoryAdapter(log ?? new NullLogFactory()), messageFactory ?? new DefaultMessageFactory(), "blah",
            tap) { CheckLatency = false };
        return _session;
    }

    private T Address<T>(T message, SeqNumType seqNum) where T : Message
    {
        message.Header.SetField(new TargetCompID(_sessionId.SenderCompID));
        message.Header.SetField(new SenderCompID(_sessionId.TargetCompID));
        message.Header.SetField(new MsgSeqNum(seqNum));
        message.Header.SetField(new SendingTime(DateTime.UtcNow));
        return message;
    }

    private QuickFix.FIX42.Logon CreateLogon(SeqNumType seqNum, bool reset = false)
    {
        QuickFix.FIX42.Logon logon = Address(new QuickFix.FIX42.Logon(), seqNum);
        logon.SetField(new HeartBtInt(30));
        if (reset)
            logon.SetField(new ResetSeqNumFlag(true));
        return logon;
    }

    private QuickFix.FIX42.NewOrderSingle CreateOrder(SeqNumType seqNum) =>
        Address(new QuickFix.FIX42.NewOrderSingle(
            new ClOrdID("1"), new HandlInst(HandlInst.MANUAL_ORDER), new Symbol("IBM"),
            new Side(Side.BUY), new TransactTime(), new OrdType(OrdType.MARKET)), seqNum);

    private void Receive(Message message) => _session!.Next(message.ConstructString());

    private void LogOnDirectly()
    {
        _session!.SetResponder(_responder = new SessionTestSupport.MockResponder());
        Receive(CreateLogon(1));
    }

    [TestCase(false, 4)]
    [TestCase(true, 2)]
    public void PeerLogsOnAgainOnlyAfterItsLastMessageIsHandled(bool reset, int expectedTarget)
    {
        using Gate gate = new();
        using ManualResetEventSlim loggedOnAgain = new();
        _application.DuringNextFromApp = gate.Hold;
        using Connection first = new(CreateLogon(1), CreateOrder(2));
        gate.WaitUntilHeld();
        _application.LoggedOn = loggedOnAgain.Set;

        _session!.Disconnect("dropped by the operator");
        using Connection second = new(CreateLogon(reset ? 1UL : 3UL, reset));

        Assert.That(loggedOnAgain.Wait(TimeSpan.FromSeconds(1)), Is.False, "while the order is being handled");
        gate.Release();
        Assert.That(loggedOnAgain.Wait(Timeout), "once the order has been handled");
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo((SeqNumType)expectedTarget));
        Assert.That(_application.FromAppCount, Is.EqualTo(1));
        Assert.That(_session.IsResendRequested, Is.False);
    }

    [Test]
    public void PeerIsRefusedWhileAHandlerDoesNotReturn_AndCanTryAgain()
    {
        using Gate gate = new();
        using ManualResetEventSlim loggedOnAgain = new();
        _application.DuringNextFromApp = gate.Hold;
        using Connection first = new(CreateLogon(1), CreateOrder(2));
        gate.WaitUntilHeld();
        _application.LoggedOn = loggedOnAgain.Set;
        _session!.Disconnect("dropped by the operator");

        using Connection refused = new(CreateLogon(3));
        Assert.That(refused.Ends(), "the second connection is closed");
        Assert.That(loggedOnAgain.IsSet, Is.False);

        gate.Release();
        Assert.That(first.Ends());
        using Connection third = new(CreateLogon(3));
        Assert.That(loggedOnAgain.Wait(Timeout), "the third connection logs on");
    }

    [Test]
    public void LogonHandledAfterItsConnectionWasDroppedDoesNotLogOn()
    {
        bool loggedOn = false;
        _application.LoggedOn = () => loggedOn = true;
        _application.DuringNextFromAdmin = () => _session!.Disconnect("dropped by the operator");

        LogOnDirectly();

        Assert.That(loggedOn, Is.False);
        Assert.That(_session!.ReceivedLogon, Is.False);
    }

    private static readonly Exception?[] HandlerResults =
        [null, new UnsupportedMessageType(), new IncorrectTagValue(54), new FieldNotFoundException(61)];

    [TestCaseSource(nameof(HandlerResults))]
    public void MessageHeldAcrossAResetIsNeitherCountedNorRejected(Exception? result)
    {
        LogOnDirectly();
        _application.DuringNextFromApp = () => _session!.Reset("reset by the operator");
        _application.FromAppException = result;

        Receive(CreateOrder(2));

        Assert.That(_session!.NextTargetMsgSeqNum, Is.EqualTo(1));
        Assert.That(_session.NextSenderMsgSeqNum, Is.EqualTo(1));
    }

    [Test]
    public void ResendStopsWhenItsConnectionIsDropped()
    {
        _session!.PersistMessages = true;
        LogOnDirectly();
        for (int i = 0; i < 3; i++)
            _session.Send(CreateOrder(1));
        int sentBefore = _application.ToAppCount;
        _application.DuringNextToApp = () => _session.Disconnect("dropped by the operator");

        Receive(Address(new QuickFix.FIX42.ResendRequest(new BeginSeqNo(1), new EndSeqNo(0)), 2));

        Assert.That(_application.ToAppCount - sentBefore, Is.EqualTo(1));
        Assert.That(_session.NextTargetMsgSeqNum, Is.EqualTo(3), "the request itself was handled");
    }

    [Test]
    public void QueuedMessageIsDroppedWhenANewSessionDayStarts()
    {
        AgeingStore store = new();
        ReplaceSession(store: store, tap: new HookedTap { BeforeReplay = store.Age });
        LogOnDirectly();
        Receive(CreateOrder(3));
        Receive(CreateOrder(2));

        Assert.That(_application.FromAppCount, Is.EqualTo(1));
        Assert.That(_session!.NextTargetMsgSeqNum, Is.EqualTo(1));
        Assert.That(_session.IsResendRequested, Is.False);
    }

    [Test]
    public void LogonDroppedHalfwayDoesNotChangeHowTheNextOneResets()
    {
        HookedTap tap = new();
        Session session = ReplaceSession(isInitiator: true, tap: tap);
        session.ResetOnLogon = true;
        session.SetResponder(_responder = new SessionTestSupport.MockResponder());
        session.Next();
        tap.DuringNextInbound = () => session.Disconnect("dropped by the operator");
        Receive(CreateLogon(1, reset: true));

        session.SetResponder(_responder = new SessionTestSupport.MockResponder());
        session.Next();
        Receive(CreateLogon(1, reset: true));

        Assert.That(session.IsLoggedOn);
        Assert.That(session.NextSenderMsgSeqNum, Is.EqualTo(2));
    }

    [Test]
    public void StoppedReaderThreadLeavesNoConnectionBehind()
    {
        using ManualResetEventSlim loggedOn = new();
        _application.LoggedOn = loggedOn.Set;
        using Connection connection = new(CreateLogon(1));
        Assert.That(loggedOn.Wait(Timeout));

        connection.StopThread();

        Assert.That(connection.Ends());
        Assert.That(_session!.HasResponder, Is.False);
    }

    [Test]
    public void StoppedReaderThreadEndsEvenIfTheLogFails()
    {
        FailingLog log = new();
        ReplaceSession(log: log);
        using ManualResetEventSlim loggedOn = new();
        _application.LoggedOn = loggedOn.Set;
        using Connection connection = new(CreateLogon(1));
        Assert.That(loggedOn.Wait(Timeout));
        log.Fails = true;

        connection.StopThread();

        Assert.That(connection.Ends());
        log.Fails = false;
    }

    [Test]
    public void MessageReadBeforeAResetIsNotAnsweredInTheNewSequence()
    {
        Session session = ReplaceSession(log: new HookedLog("Incoming 5", () => _session!.Reset("reset by the operator")));

        using Connection connection = new(CreateLogon(1), Address(new QuickFix.FIX42.Logout(), 2));

        Assert.That(connection.Ends());
        Assert.That(session.NextTargetMsgSeqNum, Is.EqualTo(1));
        Assert.That(session.NextSenderMsgSeqNum, Is.EqualTo(1));
    }

    [Test]
    public void DiscardedMessageLeavesNoSequenceBehind()
    {
        LogOnDirectly();
        _session!.NextFrom(new SessionTestSupport.MockResponder(), CreateOrder(2).ConstructString());
        _session.Reset("reset by the operator");

        Assert.That(_application.FromAppCount, Is.Zero);
        Assert.That(_session.Verify(CreateOrder(1)));
    }

    [Test]
    public void TestRequestIsNotAnsweredInTheNewSequence()
    {
        Session session = ReplaceSession(messageFactory: new HookedMessageFactory(MsgType.HEARTBEAT,
            () => _session!.Reset("reset by the operator")));
        LogOnDirectly();

        Receive(Address(new QuickFix.FIX42.TestRequest(new TestReqID("1")), 2));

        Assert.That(session.NextTargetMsgSeqNum, Is.EqualTo(1));
        Assert.That(session.NextSenderMsgSeqNum, Is.EqualTo(1));
    }
}
