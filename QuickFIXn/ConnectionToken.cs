using System;

namespace QuickFix;

// FP Enhancement: 2026-12-18 - Identify one transport without retaining its socket or session.
public sealed class ConnectionToken
{
    private readonly WeakReference<Session> _owner;

    internal ConnectionToken(Session owner, long transportSerial, StoreIncarnation incarnation, long sequenceEpoch)
    {
        _owner = new WeakReference<Session>(owner);
        SessionID = owner.SessionID;
        TransportSerial = transportSerial;
        StoreIncarnation = incarnation;
        SequenceEpoch = sequenceEpoch;
    }

    public SessionID SessionID { get; }
    public long TransportSerial { get; }
    public StoreIncarnation StoreIncarnation { get; }
    public long SequenceEpoch { get; }

    /// <summary>Closes only this transport on its original session.</summary>
    public CloseResult TryDisconnect(string reason) =>
        _owner.TryGetTarget(out var owner)
            ? owner.TryDisconnect(TransportSerial, reason)
            : new CloseResult(CloseStatus.ObjectGone);
}
