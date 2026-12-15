# ADR 25: TLA+ Formal Validation Report

> Companion verification report for [ADR 25: RPC Streaming](./0025-rpc-streaming.md).
> Specifications and TLC configurations live in [`./0025-rpc-streaming-tla/`](./0025-rpc-streaming-tla/).

## 1. Scope and Modeling Approach

To validate [ADR 25](./0025-rpc-streaming.md) and its [lifecycle diagrams](./0025-rpc-streaming-lifecycle-diagrams.md) against concurrency races, packet drops/redeliveries, and shared-subscription failover edge cases, the protocol is modeled in two focused TLA+ specifications checked exhaustively by TLC:

1. **[`Adr25Lifecycle.tla`](./0025-rpc-streaming-tla/Adr25Lifecycle.tla)** — Models the bidirectional exchange state machine (`Init`/`None`, `Active`, `Canceling`, `Completed`, `CanceledByPeer`, `CanceledOwn`, `Failed`, `TimedOut`) across all `__stream` message forms (`d`, `c:last`, `c:alive`, `s:499/500/429/412/408/400`), bounded consumer buffers (`Overflow`), liveness heartbeats and cancel re-issues, local exchange/liveness timeouts, MQTT per-topic FIFO ordering, broker message expiry/loss, QoS 1 duplicate delivery, and weak-fairness temporal liveness (`EventuallyTerminates`).
2. **[`Adr25Completeness.tla`](./0025-rpc-streaming-tla/Adr25Completeness.tla)** — Models per-producer HLC timestamp de-duplication, persistent-session TCP reconnects with windowed QoS 1 redelivery (`ReceiveMaximum >= 2`), `[CompleteDelivery]` and per-consumer `RequireCompleteStream`, post-`last` repeated `last` heartbeats, and a 2-executor shared-subscription group (`E1`, `E2`) under executor crash, manual-acknowledgement session-end redelivery, and `$partition` group rebalance.

Feature flags (`FixAliveCheck`, `FixOrphanedLast`, `FixTakeoverDedup`, `CancelingCompletesOnBothClosed`, `ControlUsesExchangeExpiry`) are exposed as TLA+ `CONSTANTS` so the same modules reproduce both the pre-fix counterexample traces (`Repro_*.cfg`) and the post-fix exhaustive proofs (`Verify_*.cfg`).

---

## 2. Initial Findings (Pre-Fix Counterexamples)

Model checking the initial ADR 25 rules uncovered five protocol issues, each with a minimal counterexample trace:

### Finding 1 (High) — QoS 1 redelivery of `c:N:alive` falsely aborts healthy `[CompleteDelivery]` exchanges on persistent reconnect

- **Reproducer**: [`Repro_1_AliveReconnect.cfg`](./0025-rpc-streaming-tla/Repro_1_AliveReconnect.cfg) on `Adr25Completeness.tla` (violates `HealthyPersistentReconnectNeverFails` in 12 states, with zero crashes and zero message loss).
- **Root cause**: Every streaming message is published at QoS 1, and ADR 25 originally stated that `alive` is never de-duplicated and under the completeness check is *"checked like `last`"* (`msg.index == expectedIndex`).
- **Counterexample trace**:
  1. A `[CompleteDelivery]` exchange runs with liveness enabled.
  2. `E1` publishes `c:0:alive` (`ts = 1`), then yields `d:0` (`ts = 2`).
  3. Invoker receives `c:0:alive` (`expectedIndex = 0`) and `d:0` (`expectedIndex` advances to `1`, `latestDataTs[E1] = 2`) within its MQTT `ReceiveMaximum` window before its `PUBACK`s reach the broker.
  4. Invoker experiences a brief TCP disconnect and reconnects with its persistent session intact (`CleanStart = false`).
  5. The broker redelivers unacknowledged QoS 1 packets in order: `c:0:alive` (`DUP`), then `d:0` (`DUP`).
  6. Because `alive` was not checked against seen timestamps, Invoker compares `c:0:alive`'s index (`0`) against `expectedIndex` (`1`) and aborts a healthy backfill with `412 Incomplete`.

### Finding 2 (High) — Invoker's post-`last` liveness heartbeat (`c:N:last`) causes silent data truncation in permissive mode

- **Reproducer**: [`Repro_2_OrphanedLastTruncation.cfg`](./0025-rpc-streaming-tla/Repro_2_OrphanedLastTruncation.cfg) on `Adr25Completeness.tla` (violates `NoSilentTruncationWithoutMsgLoss` in 9 states, with zero message loss).
- **Root cause**: After closing its request stream, Invoker's periodic liveness heartbeat repeats `c:N:last`. ADR 25 originally allowed an unknown-correlation `c:N:last` ($N > 0$) at an executor to start a new exchange with an already-closed (0-entry) request stream and invoke the handler.
- **Counterexample trace**:
  1. Invoker sends `d:0` and `c:1:last` with liveness `L` enabled in default permissive mode.
  2. `E1` receives `d:0` and `c:1:last` and starts streaming responses.
  3. Group membership changes (`E2` joins, moving `$partition` to `E2`) — or `E1` crashes mid-stream.
  4. At interval `L`, Invoker sends its post-`last` heartbeat `c:1:last`, which routes to `E2`.
  5. `E2` starts an exchange with 0 request entries and invokes the handler.
  6. A standard `await foreach (var req in requests)` handler executes 0 iterations and completes normally, causing `E2`'s SDK to publish `c:0:last`.
  7. Invoker receives `c:0:last` (accepted in permissive mode) and transitions to `Completed`, silently truncating `E1`'s response stream without error.

### Finding 3 (Medium) — Invoker-only `RequireCompleteStream` on multi-request streams does not detect pre-response executor crash

- **Reproducer**: [`Repro_3_MultiReqOneSidedStrict.cfg`](./0025-rpc-streaming-tla/Repro_3_MultiReqOneSidedStrict.cfg) on `Adr25Completeness.tla` (violates `StrictInvokerCompletionIsComplete` in 10 states when `MaxReq = 2`, `InvStrict = TRUE`, `ExecStrict = FALSE`).
- **Root cause**: The completeness check covers only the stream that consumer receives. If an invoker sends multiple requests (`req[0]`, `req[1]`) with `RequireCompleteStream = true` while the executor is permissive (`false`), and `E1` consumes `req[0]` then crashes before emitting any response, permissive `E2` takes over on `req[1]` and emits a contiguous response stream starting at `d:0` (`nodeId = E2`). Because Invoker never observed a message from `E1`, it binds `expectedProducer = E2` at index `0` and completes with only `req[1]`'s results.

### Finding 4 (Medium) — Manual-ack shared-subscription redelivery dropped by single HLC high-water mark

- **Reproducer**: [`Repro_4_TakeoverUnackedDrop.cfg`](./0025-rpc-streaming-tla/Repro_4_TakeoverUnackedDrop.cfg) on `Adr25Completeness.tla` (violates `NoUnackedRequestSilentlyDropped` in 8 states).
- **Root cause**: A single per-node high-water mark (`ts <= latestTs`) assumes strict timestamp arrival order per producer. On the executor's shared subscription, if `E1` holds `req[0]` (`ts = 1`) unacknowledged (manual ack) and crashes, the broker can deliver `req[1]` (`ts = 2`) to `E2` first (`latestTs := 2`) and reclaim `req[0]` (`ts = 1`) to `E2` once `E1`'s session ends. Comparing `1 <= 2` silently discards `req[0]` as a duplicate even though neither executor processed it — and if `req[0]` is reclaimed after `last` already closed `E2`'s stream, treating it as new data after `last` would raise a false `400` protocol violation.

### Finding 5 (Medium) — Cancellation vs. completion races and control/status expiry

- **Reproducers**: [`Repro_5a_CancelingStalledOnBothClosed.cfg`](./0025-rpc-streaming-tla/Repro_5a_CancelingStalledOnBothClosed.cfg) and [`Repro_5b_SimultaneousCancelDrop.cfg`](./0025-rpc-streaming-tla/Repro_5b_SimultaneousCancelDrop.cfg) on `Adr25Lifecycle.tla`.
- **Root causes**:
  1. **Diagram 1 vs. Diagram 9 discrepancy**: Diagram 1 omitted `Canceling -> Completed` when both streams close. If Invoker sends `d:0`, `c:1:last`, and then cancels while Executor has already received `c:1:last` and sent `c:0:last` (entering `Completed`), Executor's `Completed` tombstone ignores `Canceled` forever — leaving Invoker stranded in `Canceling` until timeout even with zero packet loss. Conversely, Diagram 9 (`Canceling -> Completed` on `BothClosed`) is split-free if and only if `last` uses the remaining exchange timeout so it cannot expire at the broker ahead of a later `Canceled`.
  2. **Simultaneous cancellation with broker packet drop**: Because one message form (`s:0`, `__stat = 499`) both initiates and confirms cancellation, if both sides cancel simultaneously and one `Canceled` is dropped at the broker (e.g., subscriber queue full) after the other moved its receiver to *canceled after its own cancellation was answered*, re-issued `Canceled` messages are ignored by that tombstone and the remaining `Canceling` side relies on its `3×L` liveness window or exchange timeout to finish as `Canceled`.

---

## 3. Applied Fixes

1. **Timestamp-gated `alive` completeness check** ([ADR 25 — Completeness check](./0025-rpc-streaming.md#completeness-check), [Liveness](./0025-rpc-streaming.md#liveness)):
   - Under the completeness check, after verifying `nodeId == expectedProducer`, `c:N:alive` is checked for `N == expectedIndex` only when its HLC timestamp is newer than every data entry already received from that producer (`ts > latestTs`); older QoS 1 redelivered `alive` heartbeats (`ts <= latestTs`) ignore the stale count.
2. **Reject unknown-correlation `last` at the executor** ([ADR 25 — Exchange lifetime](./0025-rpc-streaming.md#exchange-lifetime), [Producing and consuming](./0025-rpc-streaming.md#producing-and-consuming), [Disconnection and recovery](./0025-rpc-streaming.md#disconnection-and-recovery)):
   - `last` never begins an exchange at an executor: index `0` remains a `400` protocol violation, and index `> 0` for an unknown correlation is rejected with `Incomplete` (`412`) plus a tombstone without invoking the handler. This both prevents silent `c:0:last` truncation on post-`last` heartbeats and lets liveness detect a crashed post-`last` executor within `L`.
3. **Explicit scope of per-consumer `RequireCompleteStream`** ([ADR 25 — Completeness check](./0025-rpc-streaming.md#completeness-check)):
   - Documented that a per-consumer completeness check verifies only that consumer's received stream: with Fix 2 in place, single-request invoker-only `RequireCompleteStream` is end-to-end complete (`Verify_Completeness_SingleReqInvokerStrict.cfg`), whereas multi-request streams require the completeness check on both sides (`[CompleteDelivery]`).
4. **Pre-takeover reclaimed watermark on executor takeover** ([ADR 25 — Producing and consuming](./0025-rpc-streaming.md#producing-and-consuming)):
   - On an executor takeover (`first received entry > 0`), the executor records `firstTs` alongside `latestTs` and checks reclaimed pre-takeover entries (`ts < firstTs`) against a separate constant-size high-water mark (`reclaimedLatestTs`); if one arrives after `last` has already closed the stream, it is acknowledged and ignored rather than treated as a `400` violation.
5. **Cancellation completion transition & control/status message expiry** ([ADR 25 — Message level timeout](./0025-rpc-streaming.md#message-level-timeout), [Sending a cancellation](./0025-rpc-streaming.md#sending-a-cancellation), [Lifecycle diagrams](./0025-rpc-streaming-lifecycle-diagrams.md)):
   - Specified that `last` and status messages always use the remaining exchange timeout as their message expiry (user `MessageExpiry` applies only to `d` entries, and `L` to `alive`).
   - Aligned the ADR text, Diagram 1, and overview diagram with Diagram 9: if a `Canceling` side had already sent its own `last` and receives the peer's `last` before `Canceled`, both streams have closed and the exchange enters `Completed`; also documented the `3×L` / exchange-timeout completion fallback for simultaneous cancellation when a `Canceled` packet is dropped at the broker.

---

## 4. Final Verification Results (Post-Fix)

All eight verification configurations pass with **zero invariant or temporal property violations**:

| Configuration | Module | Verified Properties | States Generated | Distinct States | Result |
| :--- | :--- | :--- | ---: | ---: | :--- |
| [`Verify_Completeness_DedupAndNoProtoErr.cfg`](./0025-rpc-streaming-tla/Verify_Completeness_DedupAndNoProtoErr.cfg) | `Adr25Completeness` | `NoDuplicateAppDelivery`, `NoSpuriousProtoErr` (all faults enabled) | 1,202,808 | 328,043 | **PASS** |
| [`Verify_Completeness_HealthyReconnect.cfg`](./0025-rpc-streaming-tla/Verify_Completeness_HealthyReconnect.cfg) | `Adr25Completeness` | `NoDuplicateAppDelivery`, `HealthyPersistentReconnectNeverFails` | 4,562 | 1,567 | **PASS** |
| [`Verify_Completeness_CompleteDelivery.cfg`](./0025-rpc-streaming-tla/Verify_Completeness_CompleteDelivery.cfg) | `Adr25Completeness` | `NoDuplicateAppDelivery`, `StrictInvokerCompletionIsComplete` (`[CompleteDelivery]` + all faults) | 614,614 | 176,012 | **PASS** |
| [`Verify_Completeness_SingleReqInvokerStrict.cfg`](./0025-rpc-streaming-tla/Verify_Completeness_SingleReqInvokerStrict.cfg) | `Adr25Completeness` | `NoDuplicateAppDelivery`, `NoSpuriousProtoErr`, `StrictInvokerCompletionIsComplete` (`MaxReq = 1`, invoker-only strict + all faults) | 210,094 | 60,825 | **PASS** |
| [`Verify_Completeness_PermissivePostLastHeartbeat.cfg`](./0025-rpc-streaming-tla/Verify_Completeness_PermissivePostLastHeartbeat.cfg) | `Adr25Completeness` | `NoSilentTruncationWithoutMsgLoss` | 6,538 | 2,597 | **PASS** |
| [`Verify_Completeness_SharedSubUnackedRedelivery.cfg`](./0025-rpc-streaming-tla/Verify_Completeness_SharedSubUnackedRedelivery.cfg) | `Adr25Completeness` | `NoUnackedRequestSilentlyDropped`, `NoSpuriousProtoErr` | 1,145 | 604 | **PASS** |
| [`Verify_Lifecycle_SafetyAndCoherence.cfg`](./0025-rpc-streaming-tla/Verify_Lifecycle_SafetyAndCoherence.cfg) | `Adr25Lifecycle` | `TypeOK`, `CompletedMeansBothClosed`, `NoSpuriousProtocolViolation`, `BoundedWireTraffic`, `NoCompletedVsCanceledSplit`, `SimultaneousCancelNeverStranded`, `NoStrandedCancelingWhenSettled` | 3,134,102 | 593,308 | **PASS** |
| [`Verify_Lifecycle_Liveness.cfg`](./0025-rpc-streaming-tla/Verify_Lifecycle_Liveness.cfg) | `Adr25Lifecycle` | `TypeOK`, `CompletedMeansBothClosed`, `NoSpuriousProtocolViolation`, `BoundedWireTraffic`, temporal `EventuallyTerminates` (all faults + timeouts) | 61,802,323 | 5,929,558 | **PASS** |

---

## 5. Running the Models Locally

Requires Java 11+ and `tla2tools.jar` (v1.8.0+):

```powershell
cd doc/dev/adr/0025-rpc-streaming-tla

# Download TLC once (ignored by git)
Invoke-WebRequest -Uri "https://github.com/tlaplus/tlaplus/releases/download/v1.8.0/tla2tools.jar" -OutFile tla2tools.jar

# Run post-fix safety & coherence checks
java -XX:+UseParallelGC -cp tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config Verify_Completeness_CompleteDelivery.cfg Adr25Completeness.tla
java -XX:+UseParallelGC -cp tla2tools.jar tlc2.TLC -workers auto -cleanup -deadlock -config Verify_Lifecycle_SafetyAndCoherence.cfg Adr25Lifecycle.tla

# Run full temporal liveness check (~6M distinct states)
java -XX:+UseParallelGC -cp tla2tools.jar tlc2.TLC -workers auto -cleanup -config Verify_Lifecycle_Liveness.cfg Adr25Lifecycle.tla

# Reproduce an initial pre-fix counterexample trace (exits with invariant violation)
java -XX:+UseParallelGC -cp tla2tools.jar tlc2.TLC -workers 1 -cleanup -deadlock -config Repro_1_AliveReconnect.cfg Adr25Completeness.tla
```
