namespace QuickFix;

// FP Enhancement: 2026-12-18 - Replay evidence keeps the original store identity.
public enum ReplayDecision { Approved, RefusedByToApp, Stopped, ApplicationThrew }

public sealed record ReplayReport(StoreIncarnation StoreIncarnation, ulong MsgSeqNum,
    ReplayDecision Decision, ResponderResult Responder, ConnectionToken? Connection)
{
    public long? TransportSerial => Connection?.TransportSerial;
}
