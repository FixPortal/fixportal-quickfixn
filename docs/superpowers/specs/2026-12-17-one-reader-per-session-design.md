# One reader per session

Date: 2026-12-17. Status: approved by Chris on 2026-12-17 and built for `1.14.1-fixportal.18`. Base: `fpsim` at `f4184e0b`, plus the fixes in `1.14.1-fixportal.17`.

## Problem

Each connection has its own reader thread. That thread reads a message, passes it to the application, waits for the application to return, and then counts the message. If another thread drops the connection while the application is still working, an acceptor lets the peer log on again at once. Two reader threads then work on one session.

Versions `.16` and `.17` fix the cases seen so far by checking, at some points, whether the connection was replaced. These cases remain:

| Case | Result | Evidence |
|---|---|---|
| The connection is replaced after a message is read and before `Verify` starts, for example while the wire tap runs | The old message is processed and counted in the new session, and the peer's next message is refused as "too low" | Reproduced in the QF review on `.13` and `.16` |
| A peer that kept its numbers resends a message the old thread is still handling | The application gets the message twice | Reproduced in the QF review up to QF's staging step |
| The connection is replaced between the check after the application returns and the count | The new session expects one number too many | UNVERIFIED: read from the code. Refuted if a test that pauses between the two shows the count is not applied |
| The connection is replaced while old messages are being resent | The rest of the resend goes out on the new connection. For an initiator these can be orders | UNVERIFIED: read from the code. Refuted if a test that delays the store shows no old message on the new connection |
| Both threads take messages from the session's queue | A message can be taken by the wrong thread | UNVERIFIED: read from the code. Refuted if a test with two readers shows only one can take a message |

All five need two reader threads on one session, or a reset by another thread while a message is in progress.

## What already works

An initiator does not normally have this problem. It can only reconnect a session listed as disconnected, and the reader thread adds the session to that list when it has finished (`SocketInitiatorThreadStart`, in its `finally` block). A stop and restart makes new `Session` objects, so it is a different case; see "Not covered".

An acceptor has no such rule. It refuses a second connection only while the session has a responder, and `Disconnect` clears the responder at once (`SocketReader.OnMessageFound`, `Session.Disconnect`).

## Proposal

### 1. A session has one reader at a time

A session records which connection is reading for it. The connection takes that place before its first message is processed, and gives it up when its reader thread has finished, not when the connection is dropped. A new connection cannot attach before then.

- **Acceptor:** the new connection's own thread waits up to 5 seconds for the place. If it is still taken, the connection is refused and closed, and an error is logged that says the previous connection is still being processed. The peer can try again.
- **Initiator:** no change. Within one session it already cannot have two readers. The first version of this design said the rule would also close a stop and restart. That was wrong, because the restart makes a new session object.

The wait is needed because an idle acceptor thread can take up to a second to notice that its connection was dropped.

The held message is then finished and counted before the peer can log on again. A peer that kept its numbers does not need to resend it, so the application gets it once.

### 2. A message belongs to the sequence it arrived in

Another thread can still reset the sequence while a message is in progress, through `Session.Reset` or a disconnect with `ResetOnDisconnect=Y`. This does not depend on how a session is configured: with all reset settings at N, only an explicit reset does it.

- The session notes the reset count when the reader hands it a message, before the wire tap, and checks in the same step that the message came from the connection in use. With one reader, one field is enough.
- A message whose count is out of date is not passed to the application. The wire tap and the message log already have it, and a warning is logged.
- The check and the count happen under the session lock. So do the check and the number used by a reject. `FromAdmin`, `FromApp` and `OnLogon` are never called under that lock. The reply to a test request is built outside it, because a message factory belongs to the application and may stall. Rejects, resend requests, Logouts and Logon replies are built under it, so a factory that stalls on one of those also delays `Disconnect`. `FromEarlyIntercept` can still see a message whose count is out of date.
- A reset that a Logon itself asks for moves the note forward, because that Logon starts the new sequence.

### 3. A resend stops when its connection is dropped

The resend loop checks before each message that its connection is still the session's, and that the sequence has not been reset. It stops if not.

### What can be removed

With one reader, the connection counter in `Verify` is no longer needed, and is removed. The check before a late close stays for another reason: a connection that was already dropped must keep the reason it was dropped for.

## The cost

**A peer cannot log on again while the application is still handling its last message.** Today it can. If a handler never returns, the peer is locked out until the process restarts.

Chris accepted this on 2026-12-17. Letting the peer in is what causes the faults above, and a handler that never returns is a fault that an operator needs to see. The error log names it. There should be no setting that lets the peer in anyway, because it would bring the faults back.

UNVERIFIED: how long handlers stall in practice in the simulator and in QF. Refuted or confirmed by measuring the time spent in `FromApp`. If stalls of more than a few seconds are normal in either, fix those first.

## Alternative considered

Keep two readers, and pass the connection and sequence with every message through every step, with a check at each one. It lets the peer reconnect at once. It also changes many more signatures, some of them `protected` or public, and any step that forgets the check is a new fault. The application would still get a resent message twice, so QF would need its own protection for every message type. Fixes of this kind have already needed two corrections.

## Not covered

- Two processes that own the same session during a failover. The leader fencing in `fixportal-engine` has to handle that.
- A session that is removed and created again with the same ID, which includes stopping and starting an initiator. That is a new session object.
- A peer that acknowledges our own mid-session reset without 141=Y.
- A change of session day in the moment between checking for it and processing a queued message.

## Tests

Each is written first and seen to fail, and uses signals instead of delays.

1. Hold the application, drop the connection and log on again. The Logon is answered only after the handler returns. Run with numbers kept and with a reset, and check that the application gets the message once.
2. The same with a handler that does not return. The new connection is refused after the wait, the error is logged, and a later attempt succeeds once the handler returns.
3. Reset the sequence from inside the wire tap. The message is not passed to the application, not counted, and not queued.
4. Reset the session while the application holds a message, whether it then accepts or refuses it. Nothing is counted and no reject is sent.
5. Drop the connection during a resend. No further message is sent.
6. Drop the connection while the application checks a Logon. The session does not log on.
7. The full unit and acceptance suites, and the simulator's end-to-end tests. Some simulator tests from backend PR 590 log on again while a handler is held. They must be changed to expect the wait.

## Before QF takes it

QF stays on `.13` until this is released. `FixWireTapAdapter` in `fixportal-engine` must implement `OnInboundDiscarded`, and QF's own tests must be run for sessions that reset and for sessions that keep their numbers.
