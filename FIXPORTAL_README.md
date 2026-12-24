# FixPortal QuickFIX/n Fork

## Overview

This repository is a [FixPortal](https://github.com/FixPortal) fork of
[QuickFIX/n](https://github.com/connamara/quickfixn), the .NET implementation
of the FIX protocol engine. The fork adds custom data dictionaries, additional
FIX 5.0 SP2 support, message-rejection notification hooks, and other engine
enhancements on top of upstream releases.

For general QuickFIX/n documentation, refer to the upstream `README.md`.

## Repository structure

| Remote     | URL                                  | Purpose                       |
|------------|--------------------------------------|-------------------------------|
| `origin`   | `github.com/FixPortal/fixportal-quickfixn`     | FixPortal fork (this repo)    |
| `upstream` | `github.com/connamara/quickfixn`     | Official QuickFIX/n (GitHub)  |

### Key branches

| Branch       | Purpose                                                                      |
|--------------|------------------------------------------------------------------------------|
| `master`     | Tracks upstream `master`                                                     |
| `fpsim`      | FixPortal deployment branch — upstream `v1.14.1` + FixPortal enhancements    |

### FixPortal-specific content

- `spec/FixPortal/` — Custom data-dictionary XML files (legacy directory name)
- `scripts/Generate-Message-Sources.ps1` — Uses the custom specs
- `DDTool/DDTool/Structures/DataDictionary.cs` — Ordering enhancements for spec processing
- `DataDictionaries/FixPortal.QuickFIXn.DataDictionaries.csproj` — Content-only package that ships `spec/FixPortal/*.xml`
- `.github/workflows/fixportal-ci.yml` — Build, test and publish workflow for `fpsim`
- FixPortal enhancements throughout `QuickFIXn/`, marked with a single-line banner of the form
  `// FP Enhancement: YYYY-MM-DD — <one-line rationale>.` (matching the convention used in the
  FixPortal FixAtdl repo). Older `// FixPortal Enhancement` markers and `#region FixPortal Enhancement`
  blocks may still appear in unreviewed corners; convert on touch.

### Rejection and diagnostic hooks

All of these are fork additions (each carries an `FP Enhancement` banner in source):

- `QuickFIXn/IApplicationMessageRejection.cs` — optional interface an application implements alongside
  `IApplication`. `Session.NotifyMessageRejected` calls `OnMessageRejected(rejectMessage, originalMessage,
  sessionId, reason, referencedMessageWasResent)` after `FromAdmin` for every inbound session-level Reject
  (msgtype 3), but only when the application implements this interface; otherwise it returns immediately
  (`Session.cs:1942-1945`). A four-argument overload also exists; the five-argument one is a default interface method that
  forwards to it. `originalMessage` is looked up by `RefSeqNum` and is null when the store no longer has it.
  Exceptions thrown by the callback are caught and logged.
- `ILog.OnRejectionEvent(originalMessage, eventText)` — default no-op on `ILog` (also `LogOn`, `LogOff`,
  `OnIncomingAndOutgoing`); `Session` raises it when it rejects an inbound message, with the raw message
  redacted per `RedactFieldsInLogs`.
- `IFixWireTap` and `IOutboundSendJournal` (`QuickFIXn/IFixWireTap.cs`, `QuickFIXn/IOutboundSendJournal.cs`) —
  optional observation and durable-journal seams, accepted by `SessionFactory`, `SocketInitiator` and
  `ThreadedSocketAcceptor`.
- `Session.TryRewindNextTargetMsgSeqNum(by, out current)`, `Session.LastDisconnectReason` and
  `Session.LogoutReason`.

## Performance harness

`PerformanceTests` owns the BenchmarkDotNet workloads for FIX frame parsing and the validated
message build/validate/crack pipeline. Run the cheap payload correctness check first:

```powershell
dotnet run --project PerformanceTests/PerformanceTests.csproj --configuration Release -- --check
```

Run the full measurements manually; workstation timing is not a CI gate:

```powershell
dotnet run --project PerformanceTests/PerformanceTests.csproj --configuration Release -- --filter '*'
```

## Upgrade workflow

When a new upstream release is available (e.g. `v1.15.0`), follow these steps to
incorporate it into `fpsim`.

### 1. Sync `master` with upstream

```bash
git checkout master
git fetch upstream --tags
git merge upstream/master
git push origin master
```

### 2. Merge the release into `fpsim`

```bash
git checkout fpsim
git merge v1.15.0
```

Merge conflicts are expected in core files (`Session.cs`, `Message.cs`,
`DataDictionary.cs`, `ThreadedSocketAcceptor.cs`, logger and transport).
FixPortal enhancements are marked with `// FP Enhancement: YYYY-MM-DD — <rationale>.`
banners where practical (older `// FixPortal Enhancement` markers may also appear) —
when in doubt, take the upstream change and re-apply the FixPortal modification on
top, then convert the marker to the banner format if it isn't already.

The `DDTool/DDTool/Structures/DataDictionary.cs` model class (~113 lines) is distinct
from the runtime `QuickFIXn/DataDictionary/DataDictionary.cs` (700+ lines);
do not confuse them during merges.

### 3. Regenerate message sources

```powershell
pwsh scripts/Generate-Message-Sources.ps1
```

This runs DDTool against `spec/FixPortal/*.xml` and regenerates fields and
message classes. DDTool does not delete stale outputs — clean the relevant
`Messages/*/` directory before regenerating if definitions have been removed.

### 4. Build and test

```bash
dotnet build
dotnet test
```

### 5. Pack and publish

The packable projects — `QuickFIXn/QuickFix.csproj` (`FixPortal.QuickFIXn.Core`), the eight
`Messages/*/QuickFix.*.csproj` (`FixPortal.QuickFIXn.FIX40` … `FixPortal.QuickFIXn.FIXT11`), and
`DataDictionaries/FixPortal.QuickFIXn.DataDictionaries.csproj` (10 in total) — each carry their own
`<Version>` and a `<PackageId>` of the form `FixPortal.QuickFIXn.*`. The versions are not kept in
lockstep: bump a project when its shipped content changes (for example Core is at
`1.14.1-fixportal.22`, the Messages projects at `.8`, DataDictionaries at `.12`). After an upstream
merge, move to the new base such as `1.15.0-fixportal.1`. `scripts/Bump-Versions.ps1` is upstream's script;
it covers Core and the Messages projects but not DataDictionaries, which must be edited by hand.

```bash
dotnet pack QuickFIXn.sln -c Release -o _pkgout
```

Debug symbols are embedded (`<DebugType>embedded</DebugType>`) in Core and the Messages projects, so no
separate symbol packages are produced. DataDictionaries is content-only (`IncludeBuildOutput` is false).

Pushes to `fpsim` that pass `build` and `acceptance` run the same `dotnet pack` in
`.github/workflows/fixportal-ci.yml` and push `_pkgout/*.nupkg` to the FixPortal GitHub Packages NuGet feed
(`https://nuget.pkg.github.com/FixPortal/index.json`) with `--skip-duplicate`, so a project whose
`<Version>` was not bumped is not republished.

### 6. Consuming the fork

`nuget.config` maps the package pattern `FixPortal.*` to the `github-fixportal` source above and reads the
token from the `GITHUB_PACKAGES_TOKEN` environment variable; every other package comes from nuget.org.
Reference `FixPortal.QuickFIXn.Core` plus the `FixPortal.QuickFIXn.FIXnn` message package for each FIX version
you use. `FixPortal.QuickFIXn.DataDictionaries` ships the dictionaries as NuGet content under
`DataDictionary/`; copy them to the build output and point the session's `DataDictionary` settings at them.
UNVERIFIED: that a read-only token is sufficient to restore from the feed; refuted if a restore with a token
holding only `read:packages` fails.

## Spec maintenance

The custom data dictionaries in `spec/FixPortal/` replace the standard
QuickFIX/n specs in `spec/fix/`. The approach:

- **Standard versions** (FIX 4.0, 4.1, 4.3, 5.0, 5.0 SP1, FIXT 1.1) are copied
  from upstream with a numeric prefix for ordering
- **Customised versions** (FIX 4.2, 4.4, 5.0 SP2) extend the standard versions
  with FixPortal-specific fields, components, and message additions
- The customised FIX 5.0 SP2 spec (`10_FIX50SP2_FP_QF.xml`) is built from the
  upstream FIX50SP2.xml with FixPortal additions merged in. `scripts/build_fix50_fp.py`
  can regenerate it from the upstream base and the FIX44 source
- The customised specs carry a `name` attribute on the root `<fix>` element (e.g.
  `name="FIX50SP2_FP_QF"`). DDTool does not read it: its duplicate-name check keys on
  the optional `customname` attribute (`DDTool/DDTool/Parsers/VersionParser.cs:33`), which no spec here
  sets. Duplicates are avoided because `spec/fix/` is not in the input set, so only one dictionary
  per FIX version is generated
- The simulator control tags `5001` (`FpSimStrategyIdentifier`), `5099` (`FpSimStrategyVersion`) and
  `5100`-`5113` (`FpSimResponseTimeMin` … `FpSimRejectInboundOrders`) are defined in all three customised
  specs (`8_FIX42_FP_QF.xml`, `9_FIX44_FP_QF.xml`, `10_FIX50SP2_FP_QF.xml`) as optional fields on
  `NewOrderSingle` (commit `6aaf1129`)

### Known tag collisions (custom FIX44 vs FIX50SP2)

Several custom tags in the FIX44 spec collide with standard FIX50SP2 tags. When
building the custom FIX50SP2 spec, FIX50SP2 definitions take precedence:

- **Tags 1586-1605**: Custom fields in this range (`NoLegPosAmt`, `LegPosAmt`, `LegPosAmtType`, `LegQtyType`,
  `FIXEngineName`/`Version`/`Vendor`, `ApplicationSystemName`/`Version`/`Vendor`) vs FIX50SP2
  `RelationshipRisk` fields
- **Tag 800**: Custom `NOE` (CHAR) vs FIX50SP2 `OrderBookingQty` (QTY)
- **Tag 327**: Custom `HaltReason` (CHAR) vs FIX50SP2 `HaltReasonInt` (INT)
- **Tags 22086-22091**: Custom `PartyAltID` fields — superseded by FIX50SP2 tags 1516-1521

Custom message references to colliding fields are removed from the FIX50SP2 spec.

## Version history

The patch suffix (`-fixportal.N`) tracks the merged PR count from `fpsim`. One bump per merged PR keeps the package version a direct cross-reference to repo history. Skipped suffix numbers are PRs that didn't change shipped code (e.g. CI workflow PRs).

| Version            | Date       | Notes                                                                          |
|--------------------|------------|--------------------------------------------------------------------------------|
| 1.14.0-fixportal.1 | 2026-05    | Initial FixPortal release — fork of upstream `v1.14.0` baseline                |
| 1.14.1-fixportal.22 | 2026-12-24 | A session whose creation fails no longer stays registered with its message store open (inherited from upstream). Nothing could dispose such a session, because no caller had received it, and on Windows a second acceptor over the same file store, in the same process, then failed on the locked files. It is now released where the failure happens. An acceptor whose constructor fails disposes the sessions it had already created and closes the logs it opened for an `ILogFactory`; a session that fails to close does not stop the release of the others. `SessionFactory.Create` disposes a session whose settings cannot be applied after it was constructed, for example because one has an invalid value. The `Session` constructor closes its store and removes its own registration when it fails after opening the store, for example because `Application.OnCreate` throws. A `ThreadedSocketAcceptor.AddSession` that throws now adds nothing. It removes the settings of the session, which made every later `AddSession` for the same ID return false until the process restarted. It closes the log it opened for the session through an `ILogFactory`, which a corrected session with the same ID went on using, whatever its own log settings. It drops a listener it made for the session's endpoint, which started listening at the next `Start` and gave a corrected session the socket settings of the failed one; a listener that another session has taken in the meantime is kept. When the session was created but its listener could not start, for example because the port is in use, it removes and disposes the session, which used to stay added with its store open. A failed creation throws the same exception as before, and a failure of the release does not replace it; the acceptor constructor still wraps it in a `ConfigError`. **Behaviour change:** a session that fails to close, for example because closing its store throws, no longer stops the release it is part of. `ThreadedSocketAcceptor.Dispose` and `AbstractInitiator.Stop` used to stop at that session: the sessions after it stayed open and registered, the acceptor's logs stayed open, and a second `Dispose` did not release them. Both now dispose every session and finish their own release first, and then throw the first failure, as the same exception; a failure of a later session in the same call is not reported. `ThreadedSocketAcceptor.Dispose` still ignores a failure that is an `ObjectDisposedException`. An initiator's `Dispose` then also closes its logs, which only a second `Dispose` did before. The initiator is then disposed, so a later `Stop` or `Start` throws `ObjectDisposedException`. `ThreadedSocketAcceptor.RemoveSession` now removes the settings of such a session and frees a listener that only it used before the exception reaches the caller; the settings used to stay, so every later `AddSession` for the ID returned false, and the listener went on accepting connections. `Session.Dispose` unregisters the session and marks it disposed also when closing its store throws; the exception still reaches the caller, and a later `Dispose` of that session does not try to close the store again. A `ThreadedSocketAcceptor.Start` that fails on one listener, for example because its port is in use, now shuts down the listeners it had already started before the exception reaches the caller (inherited from upstream). They used to stay bound, and `Stop` and `Dispose` skipped them, because the acceptor does not count as started; a client could still connect to them. Shutting them down also closes the connections they had already accepted. A later `Start` listens on every endpoint again, except one whose listener's own shutdown threw during that clean-up: that listener stays half shut down, and `Start` returns without listening there until a `Stop` made after that `Start` has completed its shutdown and the acceptor is started once more. The thread of an acceptor's connection no longer ends the process when a log throws as the connection ends, for example after the acceptor's logs were closed. As that thread ends it closes its connection, and when a read was still in flight it first writes a warning to the log; a file log that `Dispose` had already closed threw `ObjectDisposedException` there, where nothing catches it. This happened after a `Start` that had failed on one listener, followed by `Dispose`. A log that throws at that point is now ignored, and the connection is closed. **Behaviour change:** `ThreadedSocketAcceptor.Stop` now runs all of its steps when one of them throws, and then throws the first failure, as the same exception. A step that threw used to end the `Stop`: the listeners were not shut down, and a later `Start` did not listen. A step throws, for example, when a session is logged on and its log throws on every write. After such a `Stop`, a second `Stop` does nothing and `Start` listens again, except where a listener's own shutdown threw: that listener stays half shut down, `Start` returns and the acceptor counts as started without listening there, and the next `Stop` or `Dispose` completes its shutdown. Both cases were seen only with the listener's shutdown forced to throw, through an invalid connection entry and a log that throws. `ThreadedSocketAcceptor.Dispose` now disposes the sessions and closes the logs also when its `Stop` throws, and then throws that failure; it used to release nothing, and a second `Dispose` did not release anything either. A failure that is an `ObjectDisposedException` is still not reported, but it no longer skips the release. After such a `Dispose`, a second `Dispose` does nothing and `Stop` throws `ObjectDisposedException`. `ThreadedSocketAcceptor.Dispose` now shuts the listeners down also when the acceptor does not count as started; a listener that was running then stayed bound. A listener whose shutdown throws no longer keeps the listeners after it from being shut down by `Stop`, `Dispose` or the clean-up of a failed `Start`. `Dispose` throws such a failure after it has finished the release. **Behaviour change:** once `ThreadedSocketAcceptor.Dispose` has begun, `Start` and `AddSession` throw `ObjectDisposedException`, also on another thread while it is still running. A `Start` that came in while `Dispose` ran bound listeners that nothing could release, and an `AddSession` then returned without an error and added a session that nothing released. `Dispose` now holds the acceptor's lock for its whole release, so a call on another thread that needs the lock waits until `Dispose` is done. `AddSession` now holds that lock while it waits for the lock on the settings object, as `RemoveSession` already did. `AbstractInitiator.Start` holds the settings lock while it calls `OnCreate`, so when an acceptor and an initiator share one `SessionSettings`, and that `OnCreate` calls the acceptor while another thread is in `AddSession`, the two threads wait for each other. `AbstractInitiator.Stop` now goes on when `OnStopping` or `OnStop` throws: it marks the initiator as stopped, disposes every session, and then throws the first failure, as the same exception. After an `OnStop` that threw, the sessions used to stay open and registered: a later `Stop` did nothing, and `Dispose` closed the logs only. After an `OnStopping` that threw, a later `Stop` or `Dispose` threw again and released nothing. After such a `Stop`, a second `Stop` does nothing and `Dispose` does not throw. A `Dispose` that meets such a `Stop` closes the logs and throws the failure, and a second `Dispose` does nothing. `ThreadedSocketAcceptor.RemoveSession` now closes the log that the acceptor opened for the session through an `ILogFactory`. The log used to stay open until the acceptor was disposed, and a session added later with the same ID kept using it, also when its log settings differed; it now gets a log made from its own settings. **Behaviour change:** a write to the log of a removed session now fails as a write to any closed log does; a file log throws `ObjectDisposedException`. A connection that the removed session still had is closed, and its thread ends without ending the process. The session registry now keeps every open session that has a SessionID, and `Session.LookupSession` returns the newest one. A newer session used to replace the older one's registration for good: when its creation then failed, in its constructor or in `SessionFactory.Create`, or when it was disposed, it removed its own registration, and the older session, still open, was no longer registered. **Behaviour change:** `Session.LookupSession` now returns the older session again in those cases, where it returned null. `Session.SendToTarget` and `Session.DoesSessionExist` use the same lookup, so they see that older session too. An older session that was never disposed is the registered one again once the newer one is disposed, so `SendToTarget` for that ID reaches it, which calls `ToApp`, stores the message in its store, uses a sequence number and returns false without sending; it used to throw `SessionNotFound`. A session that a newer one replaced and that is never disposed stays referenced by the registry, which used to let go of it. Not covered: an initiator whose `Start` fails part way leaves its sessions registered and open, also after `Dispose`, and `AbstractInitiator.AddSession` keeps the settings entry when creating the session throws, until `RemoveSession`. An `AbstractInitiator.AddSession` that throws leaves the log it opened through an `ILogFactory` open, also after `RemoveSession`, and a corrected session with the same ID keeps using it, whatever its own log settings. `Dispose` of an initiator that was never started does not dispose a session that was added to it. `AbstractInitiator.RemoveSession` leaves the log that the initiator opened for the session through an `ILogFactory` open until the initiator is disposed, and a session added later with the same ID keeps using that log, also when its log settings differ. A session that is logged on and whose log throws on every write still counts as logged on after its acceptor's `Stop`. Before this version the process ended in the same case when the connection's thread ended with a read still in flight. Its connection is now closed, but the session keeps its responder and refuses its next logon until a `Disconnect` of it succeeds. An acceptor's `Stop` disconnects the sessions that are still logged on one after another and stops at the first one whose log throws, so it does not disconnect the ones after it; their connections are closed when the listeners shut down. When an initiator's `OnStop` hook throws before it has stopped its connections, the sessions are disposed while their reader threads may still run; an error on such a thread is caught. |
| 1.14.1-fixportal.21 | 2026-12-20 | An acceptor does each SSL handshake on that client's own thread. Before this it ran while accepting, with no time limit unless `SocketReceiveTimeout` was set, so one client that connected and sent nothing stopped every other client from connecting (inherited from upstream). **Behaviour change for SSL acceptors:** a client that has not finished the handshake within 30 seconds is disconnected, with an error in the log. Stopping the acceptor ends a handshake at once. Stopping and quickly restarting an acceptor no longer leaves two accept loops running, and a client that disconnects while the acceptor is stopping no longer delays it by five seconds. |
| 1.14.1-fixportal.20 | 2026-12-19 | Stopping an acceptor while a client connects can no longer end the process. The listener could close just before the reactor asked for the next connection, and the `ObjectDisposedException` was unhandled (inherited from upstream). A client accepted while the acceptor stops is now disconnected; before, it could stay connected after `Shutdown` had finished. A client whose connection cannot be set up, for example because its SSL handshake fails, is now disconnected too. |
| 1.14.1-fixportal.19 | 2026-12-18 | `Session.SendWithReport` reports storage, sequence consumption and the local write separately. `Session.CurrentInbound` identifies the reader and `CaptureConnection()` returns a token that can close only its own connection. Applications can observe store resets, replay attempts and the results of admission rejects. Set `BusinessRejectReason` or `BusinessRejectRefId` on `UnsupportedMessageType` to opt in. A local write does not confirm peer receipt. |
| 1.14.0-fixportal.7 | 2026-05-24 | Post-audit cleanup batch: DB DD path removed, three upstream backports (`MessageFactoryNotFound`, `RedactFieldsInLogs`, `IMessageStore.SetAndIncrNextSenderMsgSeqNum`), `Enhancements.Utility.ParsePath` `{DATE:...}` regex fixed, `FileLog` day-rotation actually works now (clock injectable via `TimeProvider`), 93 files converted to file-scoped namespaces, dead public extensions deleted, all `// FixPortal Enhancement` markers re-annotated as dated banners |
| 1.14.1-fixportal.18 | 2026-12-17 | One reader per session, and a message counts only in the sequence it arrived in. **Behaviour change for acceptors:** a peer whose connection was dropped can log on again only once the application has finished handling the last message from that connection. The new connection waits up to five seconds and is then refused with an error in the log; the peer can try again. If a handler never returns, the peer stays locked out until the process restarts. Before this, two threads could work on one session, and a resent message could reach the application twice. A message that arrived before the sequence was reset is neither passed to the application, counted nor rejected, including when the reset happens while the wire tap runs. A resend stops when the connection that asked for it is dropped. A Logon whose connection was dropped while the application checked it no longer logs the session on. A queued message is dropped when a new session day starts during its replay. An acceptor thread that is stopped now disconnects its session, which could otherwise refuse every later connection. `IFixWireTap.OnInboundQueued` may now fire with the session lock held. |
| 1.14.1-fixportal.17 | 2026-12-17 | Follow-up to `.15` and `.16`. A Logon that resets the sequence (141=Y, or `ResetOnLogon` on an acceptor) is refused with a Logout, before anything is reset, if its MsgSeqNum is 0 or the highest possible number; `.15` had stopped checking it. The sequence is now reset and the expected number set before the Logon is answered, so a store that fails ends the connection instead of leaving the peer logged on. Every sequence reset now drops the messages still queued from the old sequence and any open resend request, and calls `IFixWireTap.OnInboundQueueCleared`; previously an old queued message was processed when the new sequence reached its number (inherited from upstream, and reached sooner since `.15`). A message discarded because its connection was dropped is now written to the message log and passed to the new `IFixWireTap.OnInboundDiscarded`. That method does nothing by default, so a wire tap must implement it to keep a record. |
| 1.14.1-fixportal.16 | 2026-12-17 | A message that the application is still handling when its connection is replaced, or when the sequence is reset, is no longer counted as a message of the sequence now in use, and an exception the application throws for it no longer sends a reject. Previously the old handler's return raised the expected MsgSeqNum of the new sequence, so the peer's next correct message was refused as "MsgSeqNum too low" and the session was dropped; a message resent after a Logon that kept its numbers was counted twice. After such a Logon only the resend is counted, so the application can receive the message twice, the second time with PossDupFlag (43) = `Y`, even when the first handler ended before the resend arrived. Closing a replaced acceptor connection no longer disconnects the one that replaced it. Messages still buffered from a dropped connection are now discarded with a warning instead of being processed in the session that replaced it. A handler whose connection was only dropped, with no reset and no new connection, is still counted. Inherited from upstream. |
| 1.14.1-fixportal.15 | 2026-12-16 | A Logon is now checked, including the application's authentication in `FromAdmin`, before any sequence reset it asks for (141=Y) or that `ResetOnLogon` applies. Previously a refused Logon had already reset the session, so anyone who knew the CompIDs could wipe its sequence numbers and stored messages without the password. `FromAdmin` therefore sees the numbers from before the reset, and the Logout that refuses such a Logon carries the next number of the old sequence. After our own unacknowledged reset, a peer's 141=Y numbered below the expected MsgSeqNum is now honoured as a new request instead of being taken as the acknowledgement. A Logon that requests a reset and is numbered above 1 starts the sequence there instead of drawing a ResendRequest. Inherited from upstream. |
| 1.14.1-fixportal.14 | 2026-12-16 | An acceptor now sends `ResetSeqNumFlag` (141) = `Y` in its Logon reply when the incoming Logon carried 141=Y, as the FIX session protocol requires. Previously it reset its sequence numbers but did not acknowledge the reset. Wire-affecting: the reply gains one field, only for a peer that asked for a reset. A Logon without the flag, including under `ResetOnLogon`, is answered as before. Inherited from upstream. |
| 1.14.1-fixportal.12 (`FixPortal.QuickFIXn.DataDictionaries` only) | 2026-12-14 | The FIX 4.2 dictionary (`spec/FixPortal/8_FIX42_FP_QF.xml`) now defines `Username` (553) and `Password` (554) and lists both, `required="N"`, in `Logon`; standard FIX 4.2 has neither, so this is a FixPortal extension that lets a FIX 4.2 client send a password in 554 instead of being rejected with "Invalid tag number". The FIX 4.4 dictionary (`9_FIX44_FP_QF.xml`) now lists `OrdStatusReqID` (790), `required="N"`, in `ExecutionReport`, as standard FIX 4.4 does, so a status reply can echo the request ID. Wire-affecting, data only; the generated message classes are not regenerated. The engine packages are unchanged. |
| 1.14.1-fixportal.11 (`FixPortal.QuickFIXn.DataDictionaries` only) | 2026-12-13 | The FIX 4.4 dictionary (`spec/FixPortal/9_FIX44_FP_QF.xml`) now lists `EffectiveTime` (168), `TargetStrategy` (847), `TargetStrategyParameters` (848) and `ParticipationRate` (849), each `required="N"`, in `NewOrderSingle` and `OrderCancelReplaceRequest`. This is wire-affecting: a FIX 4.4 session now lets these four tags through to the application on `D` and `G` instead of rejecting them as not defined for the message. Data only; the generated FIX 4.4 message classes are not regenerated and have no typed property for them, so read them by tag number. The engine packages are unchanged. |
| 1.14.1-fixportal.13 | 2026-10-11 | Adds `SessionState.TryRewindNextTargetMsgSeqNum(by, out current)` and the `Session` passthrough (adversarial finding R14). The guard and the write happen under one `_sync` acquisition, so a receive-thread `IncrNextTargetMsgSeqNum` can no longer be overwritten between a caller's get and set. It refuses (returns false, state unchanged) when `by` is 0 or the result would drop below 1, and it is not idempotent. Callers that previously did `session.NextTargetMsgSeqNum = session.NextTargetMsgSeqNum - n` should move to it. |
| 1.14.1-fixportal.12 | 2026-10-03 | `SocketInitiator` now disconnects the session when the first `Session.Next()` after connecting throws (e.g. the message store failing in `GenerateLogon`, during `Reset` under `ResetOnLogon` or the Logon `Persist`). Previously the reader thread logged and exited without closing the stream, so every reconnect attempt leaked one TCP connection to the venue, and `Stop()` did not close them. Inherited from upstream. |
| 1.14.1-fixportal.11 | 2026-09-28 | Publishes everything merged under `QuickFIXn/` since `.10`, which had re-packed as `.10` and been skipped as a duplicate: the `FileStore` crash-coherence series (C1: crash-coherent outbound write; torn header line and torn `.seqnums` record recovery via a checksummed shadow; `Reset` made complete-or-not-started through a marker file written by rename and decoded with BOM detection), `Message.ExtractDataField` rejecting a data length that splits a multibyte character instead of silently desynchronising the parse, `StreamFactory` proxy CONNECT parsing and socket disposal fixes, and `DataDictionary` validation now enforcing required fields inside repeating groups (`RequiredTagMissing`; `6cfd3609`). |
| 1.14.1-fixportal.10 | 2026-09-17 | `Session.Send` records a journal outcome on every path out of the method: an escape from the outgoing-message log block (before the responder is reached) is recorded as not transmitted, and the escaped frame is also passed to the wire tap. Previously that path left the prepared row unresolved until the outcome-timeout sweep. |
| 1.14.1-fixportal.9 | 2026-09-14 | `OutboundSendDisposition` adds `Unknown`, and `IOutboundSendJournal` gains a disposition overload as a default interface method (the default drops `Unknown` rather than mapping it to false). `Session.Send` records `Unknown` when the responder throws and rethrows unchanged, instead of leaving the prepared row unresolved. |
| 1.14.1-fixportal.8 | 2026-09-07 | Prevents integer overflow in test-request thresholds, preserves settings-load exception causes, and rejects malformed or out-of-range ReconnectInterval values instead of silently using the default. Also fixes failed-connection socket disposal and stale accept callbacks in the dynamic-session test harness. |
| 1.14.1-fixportal.7 | 2026-09-01 | Adds the optional, host-neutral `IOutboundSendJournal` boundary for durable outbound frames. `Session.Send(string)` synchronously calls `Prepare(SessionID, rawFrame)` before the responder (a prepare failure prevents the send), then records the responder result as diagnostic-only outcome data; outcome failures are logged and suppressed, while responder throws leave the prepared record unresolved for recovery. The journal is threaded through `SessionFactory`, `SocketInitiator`, and `ThreadedSocketAcceptor`; `IFixWireTap` remains an observational post-responder diagnostic seam. Outbound message-store persistence now fails closed when its atomic `SetAndIncrNextSenderMsgSeqNum` reports failure, preventing both journal preparation and responder send. |
| 1.14.1-fixportal.6 | 2026-08-16 | `Session.Disconnect(reason)` now stamps `SessionState.LastDisconnectReason` before invoking `Application.OnLogout`, and `Session` exposes `LastDisconnectReason` and `LogoutReason` as read-only properties, so an application can distinguish an intentional logout from an unexpected drop. Rides along without its own suffix bump: `543818f8` (`fix: serialize resend rejection history`), merged 2026-08-10 on top of `.5`, wraps the existing bounded resent-outbound-history operations (`RecordResentOutbound`/`WasResentOutbound`/`ClearResentOutboundHistory` — the 1,024-capacity FIFO with eviction was already shipped in `.5` via `1e8014c6`) in the session's own `_sync` lock alongside their existing narrower `_resentOutboundHistorySync`. This closes a race where a lifecycle-boundary clear (disconnect, `ResetOnLogon`, or a peer sequence reset) could interleave with an in-flight resend record, letting a stale entry from before the clear survive into the freshly-cleared history — observable as a spurious `referencedMessageWasResent = true` for a message on a recycled sequence number that was never actually resent in the new epoch. It does not change the 1,024-entry retention window itself. |
| 1.14.1-fixportal.5 | 2026-08-10 | `1e8014c6` (`feat: identify rejects of resent messages`): `IApplicationMessageRejection` gains a five-argument `OnMessageRejected` overload adding `bool referencedMessageWasResent`, default-implemented in terms of the existing four-argument method so prior implementers stay source-compatible. `Session` tracks successfully retransmitted outbound sequence numbers in a bounded 1,024-entry FIFO (`RecordResentOutbound`/`WasResentOutbound`/`ClearResentOutboundHistory`, capacity `ResentOutboundHistoryCapacity`), cleared alongside the existing `_resentTracker` on disconnect, `ResetOnLogon`, and a counterparty-requested reset, so a session-level Reject can tell the application whether the rejected message was originally sent as part of a resend. |
| 1.14.1-fixportal.4 | 2026-08-06 | Dynamically added initiator sessions now receive an immediate targeted connection attempt without waiting for the shared reconnect interval or advancing unrelated sessions' retry cadence. |
| 1.14.1-fixportal.3 | 2026-06-14 | S2 slot-spill: replaces the A-F1 re-tap approach with `IFixWireTap.OnInboundQueued` + `OnInboundReplayPrepare` + `OnInboundQueueCleared` — the engine adapter can now preserve the original `CaptureId` across a gap-fill queue drain without minting a second capture row for the same FIX frame (§12.6). `OnOutbound` gains a `bool transmitted` parameter (M1): the tap fires after `_responder.Send` in both the null-responder and live-send branches so the disposition is definitive at call time. `OnInboundReplay` removed (dead with the new mechanism). Fork unit test suite 401 pass. |
| 1.14.1-fixportal.2 | 2026-06-11 | Adversarial-audit batch 1 + batch 2 remediation: `IFixWireTap.OnInboundReplay` seam + A-F1 re-tap; A-F5 tap-before-null-responder; initiator restart-race fix; existing FP review hardening. |
| 1.14.1-fixportal.1 | 2026-06-08 | Merged upstream release `v1.14.1` — new upstream base. Adds CME Enhanced Resend (chunked resend / gap-fill handling in `Session`/`ResendRange`/`SessionState`), .NET 10 target alongside net8, and removes expired deprecations. All FixPortal enhancements re-applied on top of the upstream changes; message sources regenerated from `spec/FixPortal/*.xml`. Suffix resets to `.1` on the new upstream base. A cross-vendor adversarial review found the merge faithful (zero merge-defects). Two flagged upstream CME-resend items were re-verified as **not** defects and left matching upstream: the `Verify` `GapFillFlag` reads (unreachable with the field absent, since `NextSequenceReset` calls `Verify(sr, isGapFill, …)` — regression test added; harmless defensive `IsSetField` guards kept), and the chunked-resend `Max+1` (intent-uncertain per upstream's own `// TODO we can +1 this`). Shipped FP-side polish only: `LogExtended` atomic lookup + resend-path audit coverage, reject value-carrier wiring, and a `ulong` `RefSeqNum` read. |
