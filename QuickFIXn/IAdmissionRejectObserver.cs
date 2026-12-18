namespace QuickFix;

// FP Enhancement: 2026-12-18 - Observe an opted-in business reject after the session lock is released.
public interface IAdmissionRejectObserver
{
    void OnAdmissionReject(SessionID sessionId, ConnectionToken? arrival, ulong refSeqNum, AdmissionRejectResult result);
}
