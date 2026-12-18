namespace QuickFix;

// FP Enhancement: 2026-12-18 - Distinguish an actual reset from configured reset policy.
public enum CloseStatus { Closed, NotCurrent, AlreadyClosed, ObjectGone }

public readonly record struct CloseResult(CloseStatus Status, bool StoreResetApplied = false);
