using System;
using System.Collections.Generic;

namespace QuickFix;

// FP Enhancement: 2026-12-18 - Keep storage, sequence and transport evidence independent.
public enum ApplicationResult { NotReached, Accepted, RefusedByToApp, Threw }
public enum SequenceConsumption { No, Yes, Unknown }
public enum StorageResult { NotReached, Stored, StoreRefused, StoreThrew, NotPersisting }
public enum ResponderResult { NotReached, NoResponder, WroteLocally, ReturnedFalse, Threw }

public readonly record struct ResetPolicy(bool ResetOnLogon, bool ResetOnLogout, bool ResetOnDisconnect);
public sealed record SendFault(string Step, Exception Exception);

/// <summary>Evidence for one send. A local write does not imply delivery to the peer.</summary>
public sealed class OutboundSendReport
{
    private List<SendFault>? _faults;

    internal OutboundSendReport() { }

    public ApplicationResult Application { get; internal set; }
    public ulong MsgSeqNum { get; internal set; }
    public SequenceConsumption SequenceConsumed { get; internal set; }
    public StorageResult Storage { get; internal set; }
    public StoreIncarnation StoreIncarnation { get; internal set; }
    public long SequenceEpoch { get; internal set; }
    public bool TransportAttempted { get; internal set; }
    public ConnectionToken? Connection { get; internal set; }
    public ResponderResult Responder { get; internal set; }
    public bool LoggedOn { get; internal set; }
    public ResetPolicy ResetPolicyObserved { get; internal set; }
    public Exception? Failure { get; internal set; }
    public IReadOnlyList<SendFault> PostSendFaults => _faults?.AsReadOnly() ?? (IReadOnlyList<SendFault>)Array.Empty<SendFault>();

    internal void RecordFault(string step, Exception fault) => (_faults ??= []).Add(new SendFault(step, fault));
}
