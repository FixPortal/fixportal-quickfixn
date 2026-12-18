using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.Logging;
using QuickFix.Fields;
using QuickFix.Store;

namespace QuickFix;

// FP Enhancement: 2026-12-18 - Observe resets and sends at the session's existing serialization points.
public partial class Session
{
    private static long _nextTransportSerial;
    private long _transportSerial;
    private StoreIncarnation _incarnation;
    private long _observerFaults;
    private List<Action>? _notifications;

    // Optional observer interfaces are supplied by applications outside the engine assembly.
    private T? Observer<T>() where T : class => Application as T;

    public long ObserverFaultCount => Interlocked.Read(ref _observerFaults);

    public StoreIncarnation StoreIncarnation
    {
        get { using (EnterSession()) return _incarnation; }
    }

    // A preserving reopen reads the same creation stamp. Keep the adjusted value too, so a
    // clock rollback or two resets in one tick cannot reuse an earlier number space.
    private sealed record StoreStamp(long? Creation, StoreIncarnation Value, WeakReference<IMessageStore> Store);
    private static readonly Dictionary<string, StoreStamp> StoreStamps = new();

    private StoreIncarnation IdentifyStore(bool reset)
    {
        long? creation;
        try { creation = _state.CreationTime?.Ticks; }
        catch (Exception) { creation = null; } // An optional observation must not break a legacy send.
        if (MessageStore is FileStore && creation.HasValue)
            creation -= creation.Value % 10; // UtcDateTimeSerializer writes six fractional digits.

        string key = SessionID.ToString();
        lock (StoreStamps)
        {
            StoreStamps.TryGetValue(key, out var previous);
            if (!reset && previous != null && previous.Creation == creation)
            {
                if (previous.Store.TryGetTarget(out var store) && ReferenceEquals(store, MessageStore))
                    return previous.Value;
                if (creation.HasValue && MessageStore is not MemoryStore)
                    return previous.Value;
            }
            long ticks = Math.Max(creation ?? 0, (previous?.Value.Ticks ?? 0) + 1);
            var next = new StoreIncarnation(ticks);
            StoreStamps[key] = new StoreStamp(creation, next, new WeakReference<IMessageStore>(MessageStore));
            return next;
        }
    }

    private void ResetStore(string cause)
    {
        using (EnterSession())
            _state.Reset(cause, StoreReset);
    }

    private void StoreReset(string cause)
    {
        var previous = _incarnation;
        var next = _incarnation = IdentifyStore(reset: true);
        if (Observer<IStoreLifecycleObserver>() is { } observer)
            EnqueueObserver(() => observer.OnStoreReset(SessionID, previous, next, cause));
    }

    private ConnectionToken? CaptureUnderLock() => _responder == null ? null :
        new ConnectionToken(this, _transportSerial, _incarnation, _state.Resets);

    public ConnectionToken? CaptureConnection()
    {
        using (EnterSession()) return CaptureUnderLock();
    }

    internal CloseResult TryDisconnect(long serial, string reason)
    {
        using (EnterSession())
        {
            if (_transportSerial != serial || !ReferenceEquals(LookupSession(SessionID), this))
                return new CloseResult(CloseStatus.NotCurrent);
            if (_responder == null) return new CloseResult(CloseStatus.AlreadyClosed);
            var previous = _incarnation;
            var status = DisconnectCore(reason, serial);
            return new CloseResult(status, _incarnation != previous);
        }
    }

    // All nested sends, resets and disconnects in a single hold share a buffer. Detach it
    // before releasing the monitor, so another thread can never take this call's callbacks.
    private SessionHold EnterSession() => new(this);

    private readonly ref struct SessionHold
    {
        private readonly Session _session;
        private readonly bool _outer;

        internal SessionHold(Session session)
        {
            _session = session;
            _outer = !Monitor.IsEntered(session._sync);
            Monitor.Enter(session._sync);
        }

        public void Dispose()
        {
            var callbacks = _outer ? _session._notifications : null;
            if (callbacks != null) _session._notifications = null;
            Monitor.Exit(_session._sync);
            if (callbacks != null)
                foreach (var callback in callbacks) _session.NotifyObserver(callback);
        }
    }

    private void EnqueueObserver(Action callback) => (_notifications ??= []).Add(callback);

    private void NotifyObserver(Action callback)
    {
        try { callback(); }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _observerFaults);
            try { Log.LogWarning(ex, "Session observer failed for {SessionID}", SessionID); }
            catch (Exception) { /* The original FIX outcome takes precedence over diagnostics. */ }
        }
    }

    private void ReportReplay(IResendObserver observer, StoreIncarnation incarnation, ulong number,
        ReplayDecision decision, OutboundSendReport? attempt)
    {
        var report = new ReplayReport(incarnation, number, decision,
            attempt?.Responder ?? ResponderResult.NotReached, attempt?.Connection);
        using (EnterSession())
            EnqueueObserver(() => observer.OnResent(SessionID, report));
    }

    /// <summary>Returns the facts observed during one send, including any failure.</summary>
    public OutboundSendReport SendWithReport(Message message, bool removeDupeFlag = true, bool removeOriginalSendingTime = true)
    {
        if (removeDupeFlag) message.Header.RemoveField(Tags.PossDupFlag);
        if (removeOriginalSendingTime) message.Header.RemoveField(Tags.OrigSendingTime);
        using (EnterSession())
        {
            var report = new OutboundSendReport();
            try
            {
                if (SendCore(message, 0, report) && !removeDupeFlag && message.Header.IsSetField(Tags.MsgSeqNum))
                    RecordResentOutbound(message.Header.GetULong(Tags.MsgSeqNum));
            }
            catch (Exception ex)
            {
                report.Failure = ex;
            }
            return report;
        }
    }

    private void ObserveHeader(Message message, OutboundSendReport report)
    {
        report.MsgSeqNum = message.Header.GetULong(Tags.MsgSeqNum);
        report.StoreIncarnation = _incarnation;
        report.SequenceEpoch = _state.Resets;
        report.LoggedOn = IsLoggedOn;
        report.ResetPolicyObserved = new(ResetOnLogon, ResetOnLogout, ResetOnDisconnect);
    }

    private void RejectAdmission(Message message, UnsupportedMessageType refusal)
    {
        var arrival = CurrentInbound;
        ulong number = message.Header.GetULong(Tags.MsgSeqNum);
        using (EnterSession())
        {
            AdmissionRejectResult result = new(AdmissionRejectStatus.SequenceStale);
            try
            {
                IfSequenceIsCurrent(() =>
                {
                    int reason = refusal.BusinessRejectReason ?? BusinessRejectReason.UNKNOWN_MESSAGE_TYPE;
                    if (!FixValues.BusinessRejectReason.RejText.ContainsKey(reason))
                    {
                        Log.LogWarning("Unknown business reject reason {Reason}, using 3", reason);
                        reason = BusinessRejectReason.UNKNOWN_MESSAGE_TYPE;
                    }
                    var (reject, _, text) = BuildBusinessMessageReject(message, reason);
                    string? reference = refusal.BusinessRejectRefId;
                    if (reference is { Length: > 0 and <= 64 } && !reference.Contains('\u0001')
                        && reject.Header.GetString(Tags.MsgType) == MsgType.BUSINESS_MESSAGE_REJECT)
                        reject.SetField(new BusinessRejectRefID(reference));
                    reject.SetField(new Text(text));

                    // A custom factory may have reentered the session during construction.
                    if (!IsSequenceCurrent()) return;
                    var report = new OutboundSendReport();
                    ulong before = _state.NextTargetMsgSeqNum;
                    try { _state.IncrNextTargetMsgSeqNum(); }
                    catch (Exception failure)
                    {
                        // FileStore can fail after advancing the target, even after the durable write.
                        if (_state.NextTargetMsgSeqNum == before) throw;
                        ObserveHeader(reject, report);
                        report.Failure = failure;
                        result = new AdmissionRejectResult(AdmissionRejectStatus.Consumed, report, failure);
                        return;
                    }
                    result = new AdmissionRejectResult(AdmissionRejectStatus.Consumed, report);
                    try { SendCore(reject, 0, report); }
                    catch (Exception failure) { report.Failure = failure; }
                });
            }
            catch (Exception failure)
            {
                result = new AdmissionRejectResult(AdmissionRejectStatus.NotConsumed, Failure: failure);
            }
            if (Observer<IAdmissionRejectObserver>() is { } observer)
                EnqueueObserver(() => observer.OnAdmissionReject(SessionID, arrival, number, result));
        }
    }
}
