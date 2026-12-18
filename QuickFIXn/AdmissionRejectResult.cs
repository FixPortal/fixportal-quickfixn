using System;

namespace QuickFix;

// FP Enhancement: 2026-12-18 - The inbound increment and the outbound write are separate facts.
public enum AdmissionRejectStatus { NotConsumed, Consumed, SequenceStale }

public sealed record AdmissionRejectResult(AdmissionRejectStatus Status,
    OutboundSendReport? Report = null, Exception? Failure = null);
