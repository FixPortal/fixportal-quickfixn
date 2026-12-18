namespace QuickFix;

// FP Enhancement: 2026-12-18 - Sequence numbers belong to a particular generation of a store.
public readonly record struct StoreIncarnation(long Ticks);

/// <summary>Optional application hook invoked after the session releases its lock.</summary>
public interface IStoreLifecycleObserver
{
    void OnStoreReset(SessionID sessionId, StoreIncarnation previous, StoreIncarnation next, string cause);
}
