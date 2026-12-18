namespace QuickFix;

// FP Enhancement: 2026-12-18 - Observe each attempted application replay separately.
public interface IResendObserver
{
    void OnResent(SessionID sessionId, ReplayReport report);
}
