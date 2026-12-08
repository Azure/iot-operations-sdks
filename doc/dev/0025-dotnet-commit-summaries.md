# ADR 25 (.NET SDK): Commit Summaries

> Companion per-commit engineering log for `maxim/dotnet-rpc-streaming`.
> Each commit is reviewed against [ADR 25](./adr/0025-rpc-streaming.md), the [TLA+ invariants](./adr/0025-rpc-streaming-tla-validation.md), and `.NET` build/test gates (`TreatWarningsAsErrors=true`) before advancing to the next wave.

---

## Commit 1 — `a8a9e7e65`: Session-Loss Seam & Streaming Error Hierarchy

- **Summary**: Added `IMqttSessionMonitor` (`SessionLostAsync`) in `Azure.Iot.Operations.Protocol` and implemented it on `MqttSessionClient` so streaming endpoints can terminate exchanges locally on MQTT session loss without circular package references. Unified all streaming exceptions (`StreamingApplicationException`, `StreamOverflowException`, `StreamIncompleteException`, `NoAvailableStreamingExecutorException`, `NoAvailableStreamingInvokerException`) under `AkriMqttException`, and added `StreamingErrors` factories covering all 15 rows of ADR 25's error-reporting table.
- **Review Findings & Fixes**:
  1. Prevented `LocalStreamFailure` from passing through downstream `AkriMqttException` instances with `IsRemote = true` or foreign `CorrelationId`/`CommandName`; now only locally raised `StreamingApplicationException` (`!IsRemote`) is preserved (stamped with the current exchange's metadata), while other exceptions are wrapped as local `UnknownError`.
  2. Kept `AkriMqttErrorKind.Cancellation` across streaming cancellation factories (removing duplicate `Canceled` enum member) to stay consistent with unary RPC, `IExchangeContext` docs, and Rust/Go.
  3. Aligned `StreamingApplicationException` `Kind` with `error-model.md` (`ExecutionException` when `isRemote: true`, `UnknownError` when local).
  4. Hardened `MqttSessionClient.FinalizeSessionAsync` to transition `_isDesiredConnected` atomically, isolate per-subscriber exceptions/faulted tasks without holding `_disconnectedEventLock` across async continuations, and cancel queued requests in a `finally` block.
- **Validation**: `Azure.Iot.Operations.sln` built with 0 warnings/errors; 42 new/updated unit tests in `StreamingErrorsTests` and `MqttSessionMonitorTests` passed.

## Commit 2 — `beb7ad691`: ADR 25 Wire Codec, Canonical Parsing, Expiry Math & Packet Validation

- **Summary**: Added `StreamingVersion` (`1.0`, major `1`) and `StreamHeaderCodec` implementing strict canonical `<uint>` parsing (`0` or `[1-9][0-9]*` $\le$ `uint.MaxValue`), `__stream` encoding/decoding across `d`, `c:last`, `c:alive`, and `s` forms with direction-specific `<timeout>` and `<liveness>` rules, message-expiry rounding/capping (`>= 1` s, never `0`), incoming packet validation (`QoS 1`, `__protVer` `505`, `__ts`, `$partition`, payload/user-property rules, `499` cancel reason properties, `500` ADR 21 headers, `__apErr` ignore), and outgoing builders omitting `$high_priority` and `__apErr`.
- **Review Findings & Fixes**:
  1. Updated `ValidateIncomingPacket` for `isKnownCorrelation: false` so unknown-correlation response packets on the invoker and unknown-correlation `alive` or non-`499` status packets on the executor always return `Discard` (even if malformed) rather than triggering protocol-violation replies or tombstones, and exposed `ParsedHeader` on all results.
- **Validation**: `Azure.Iot.Operations.sln` built with 0 warnings/errors; 258 unit tests in `StreamHeaderCodecTests` passed.

## Commit 3 — `672122c12`: `HlcDeduplicator`, `ManualAckTracker` & `InMemoryMqttBroker` Test Harness

- **Summary**: Added `HlcDeduplicator` (constant-size per-`NodeId` watermarks `(FirstTs, LatestTs, ReclaimedLatestTs)` implementing TLA+ Fix 1 for stale QoS 1 redelivered `alive` heartbeats and TLA+ Fix 4 for pre-takeover manual-ack redeliveries before and after `last`), `ManualAckTracker` (once-only handler ack, pending duplicate coalescing, immediate post-ack redelivery auto-ack, and terminal flush), and `InMemoryMqttBroker` (multi-client MQTT v5 harness with `$share` `$partition` affinity, rebalance, `NoMatchingSubscribers`, `ReceiveMaximum` windowing, persistent reconnect redelivery, and session-end unacked reclaim).
- **Review Findings & Fixes**:
  1. Fixed `InMemoryMqttBroker.DisconnectAsync` / `ConnectAsync` to separate MQTT 5 `CleanStart` (applied only at `CONNECT`) from `SessionExpiryInterval > 0` (which keeps subscriptions, `$share` membership, and queued messages intact across `DISCONNECT` and `ReconnectAsync`).
- **Validation**: `Azure.Iot.Operations.sln` built with 0 warnings/errors; 22 unit tests across `HlcDeduplicatorTests`, `ManualAckTrackerTests`, and `InMemoryMqttBrokerTests` passed (610 total in `Protocol.UnitTests`, 170 in `Mqtt.UnitTests`).

## Commit 4 — `b25b40c28`: ADR 25 Public API Types, `IMqttSessionMonitor` Test Wiring & `OutboundStreamPump`

- **Summary**: Added `[CompleteDeliveryAttribute]`, `LivenessMode`, `IExchangeHandle`, `IResponseStream<T>`, and `ResponseStream<T>`; updated `ReceivedStreamingExtendedRequest<TReq>`, `RequestStreamMetadata`, and `StreamMessageMetadata`; wired `IMqttSessionMonitor` onto `InMemoryMqttClient`; and implemented `OutboundStreamPump` enforcing single-sequence outbound handoff (`d`, `c:last`, `c:alive`, `s:*`), `PUBACK` producer pacing, `NoMatchingSubscribers` mapping, `uint.MaxValue` index guard, and `Automatic` / `ReportedProgress` heartbeat rules.
- **Review Findings & Fixes**:
  1. Handled a subtle pre-existing `HybridLogicalClock.Update()` issue where sub-millisecond `DateTime.UtcNow` comparisons could repeat `(ms, 0)` within the same millisecond or fault on wall-clock step-backs > 1 minute: `OutboundStreamPump` passes `maxClockDrift: TimeSpan.MaxValue` and monotonically advances `(_lastStamp.Timestamp, checked(_lastStamp.Counter + 1))` on step-back or clock-drift exceptions, and routes `last`/`alive`/status publish failures through `FailStream(..., sendFailedStatus: false)`.
  2. Guarded `OutboundStreamPump` against empty request streams (`IsRequestDirection && count == 0`), failing shallowly with zero packets published instead of emitting `c:0:last` (while empty response streams still validly emit `c:0:last`).
- **Validation**: `Azure.Iot.Operations.sln` built with 0 warnings/errors; 15 `OutboundStreamPumpTests` + `SessionLostAsync` broker test passed.

## Commit 5 — `2656c758c`: `ExchangeStateMachine`, `InboundStreamBuffer`, `ExchangeTable` & `TimeProvider` Timers

- **Summary**: Implemented `ExchangeStateMachine` matching the TLA+-verified ADR 25 state machine (`Active`, `Canceling`, and tombstones `Completed`, `CanceledByPeer`, `CanceledOwn`, `Failed`, `TimedOut`, including TLA+ Fixes 1, 2, 4, and 5a and post-`last` `Failed` preservation of already-closed streams), `InboundStreamBuffer<T>` (yielding buffered entries before throwing `Overflow`/`Incomplete`/`Failed`), `ExchangeTable` (concurrent exchanges + $2\times T$ tombstone retention + session-loss termination), and `StreamingClock` (`TimeProvider`-backed deterministic timers for $T$, $L$, $3\times L$, and $2\times T$).
- **Review Findings & Fixes**:
  1. Fixed `TryFailLocalStream` in `ExchangeStateMachine` to return `false` (`sendFailedStatus = false`) without mutating state when called in `Canceling`, matching `Adr25Lifecycle.tla` so an unwinding producer iterator after `CancelAsync` never emits `500 Failed` after `499 Canceled` or overrides `Canceled` with `Failed`.
- **Validation**: `Azure.Iot.Operations.sln` built with 0 warnings/errors; 70 new unit tests across `ExchangeStateMachineTests`, `InboundStreamBufferTests`, and `ExchangeTableTests` passed (696 total in `Protocol.UnitTests`).

## Commit 6 — `6b974226e`: Production `StreamingCommandInvoker` & `StreamingCommandExecutor`, `ExchangeHandle`, Batch Pull & POC Cleanup

- **Summary**: Replaced the single-exchange POC classes with full production `StreamingCommandInvoker<TReq, TResp>` and `StreamingCommandExecutor<TReq, TResp>` supporting concurrent exchanges, `[CompleteDelivery]` enforcement, `ExchangeHandle`, `ExecuteStreamingAsync` and consumer-paced `ExecuteStreamingBatchedAsync`, `IMqttSessionMonitor` session-loss handling, unknown-correlation validation/tombstones, manual request acknowledgement, and `ResponseStreamMetadata` resolution. Deleted all 9 obsolete POC types, locked metadata setters to `internal init`, migrated all 4 integration test files (`StreamingPocTests*.cs`, `StreamingIntegrationTests.cs`), and added `StreamingEndToEndSmokeTests`.
- **Review Findings & Fixes**:
  1. Eliminated a race between `ExchangeHandle.RetireAsync` and concurrent `OnTerminated` timer callbacks disposing `_abortCts` / `_deadlineCts` by synchronizing cancel/dispose under a lock with `_ctsDisposed`, guaranteeing manual-ack flush and `_completion` resolution in `finally`, and awaiting `_onTerminatedCompleted` before disposing tokens.
  2. Chained long-duration `StreamingClock` timers in $\le 45$-day slices (`MaxTimerDueTime = uint.MaxValue - 1` ms), drove `_deadlineCts` via `StreamingClock`, scaled `2×T` / `3×L` safely in `double` seconds, and isolated `SignalTerminated` callbacks in `try`/`catch` so `uint.MaxValue`-second (`4,294,967,295` s) timeouts and liveness intervals never throw `ArgumentOutOfRangeException` or skip cleanup.
- **Validation**: `Azure.Iot.Operations.sln` built with 0 warnings/errors; 712 unit tests in `Protocol.UnitTests` and 170 in `Mqtt.UnitTests` passed.

## Commit 7 — `e4f19c8d8`: End-to-End TLA+ Regression, Strict Completeness, Failover, Manual Ack & Session-Loss Tests

- **Summary**: Added 19 deterministic multi-client tests in `StreamingTlaAndRecoveryTests` over `InMemoryMqttBroker` + `ManualTimeProvider`, directly encoding all 6 TLA+ counterexample traces (`Repro_1` stale QoS 1 `alive` reconnect under `[CompleteDelivery]`, `Repro_2` post-`last` heartbeat hitting replacement/rebalanced executor, `Repro_3` `[CompleteDelivery]` takeover rejection & single-request invoker-only strict completeness, `Repro_4` pre-takeover manual-ack redelivery before and after `last`, `Repro_5a` `Canceling -> Completed` on `BothClosed`, and `Repro_5b` simultaneous cancel with dropped reply finishing via `3×L` / `T`), plus post-`last` `500 Failed` from a replacement executor, manual-ack duplicate coalescing & terminal flush, `SessionLostAsync`, and `NoMatchingSubscribers` in both directions.
- **Verification**: Temporarily toggling off each of the 5 TLA+ fixes in `src/` confirmed each corresponding test fails without its fix; 19/19 passed across repeated runs.

## Commit 8 — `8e36c1476`: End-to-End Lifecycle, Liveness, Cancellation, Flow Control, Batch-Pull & Wire Violation Tests

- **Summary**: Added 22 deterministic multi-client tests in `StreamingLifecycleAndFlowTests` covering reactive full-duplex ping-pong, 5-way concurrent independent exchanges on shared invoker/executor instances, liveness (`Automatic` over 50 s quiet window, `ReportedProgress` hang detection -> `408 Unresponsive`, immediate `alive` on `ReportProgress()` after `L`, post-`last` repeated `last` recovering dropped `last`), cancellation (executor-initiated after `c:0:last`, lost `499` reply recovered via `CanceledByPeer` tombstone re-answer, unknown-correlation `499` answered by replacement executor without invoking handler), flow control (`429 Overflow` in both directions yielding buffered items before throwing, `ExecuteStreamingBatchedAsync` preventing overflow, early `break` canceling exchange), and raw wire violations (`QoS 0`, missing/unsupported `__protVer` `505`, `415`, post-`last` `d` `400`, unary RPC coexistence).
- **Findings Surfaced for Commit 9**: Identified 3 edge cases across the test runs (`ExchangeHandle.ReleaseStreams` ordering, unary `CommandExecutor`/`CommandInvoker` ignoring `__stream`, and failed property-initializer handler cleanup).

## Commit 9 — `2f1db9ad8`: Fix `ReleaseStreams` Ordering, Unary `__stream` Filtering & Lazy Event-Handler Attachment

- **Summary**:
  1. Reordered `ExchangeHandle.ReleaseStreams` to stop the outbound pump and cancel `_abortCts` *before* completing/faulting the inbound buffer so an executor handler waking from `await foreach (var req in requests)` on peer cancel or session loss never enqueues a spurious `500 Failed`.
  2. Filtered out messages carrying `__stream` at the entry of unary `CommandExecutor.MessageReceivedCallbackAsync` and `CommandInvoker.MessageReceivedCallbackAsync` (before `AutoAcknowledge` is modified) per ADR 25 Diagram 9, and enabled `UnaryExecutorOnTheSameTopicIgnoresStreamingRequests`.
  3. Attached `ApplicationMessageReceivedAsync` and `SessionLostAsync` lazily under `_lock` (`StartAsync` on executor, `EnsureTable` on invoker) so invalid property initializers (`RequireCompleteStream = false` on `[CompleteDelivery]`, `StreamBufferLimit <= 0`) leave zero handlers attached while keeping post-start setter validation safe.
- **Final Review & Validation**: Full-branch Opus 5.5 audit (`rev-final`) verified thread safety of concurrent `EnsureTable`, `StartAsync`/`StopAsync` idempotency, `ConfigureAwait(false)` usage, and resource disposal; 467/467 Streaming tests, 756/756 `Protocol.UnitTests`, and 170/170 `Mqtt.UnitTests` passed with 0 warnings/errors.

## Commit 10 — `afe89661b`: Live-Broker Liveness, Exchange Timeout & Complete Delivery Integration Tests

- **Summary**: Added `StreamingIntegrationTests.LivenessAndCompleteness.cs` exercising live TCP MQTT v5 over Podman Eclipse Mosquitto 2.1.4 (`127.0.0.1:1883`) for `LivenessMode.Automatic` (`c:0:alive` keeping a quiet exchange alive past `3×L`), `LivenessMode.ReportedProgress` hang detection (`408 Unresponsive` announced over the broker), independent local `ExchangeTimeout` on both sides, `[CompleteDelivery]` full & empty (`c:0:last`) response metadata, sequential `$share` failover rejected with `412 Incomplete`, and permissive-mode orphaned post-`last` heartbeat rejected with `412 Incomplete` (TLA+ Fix 2).
- **Review Findings & Fixes**:
  1. Disconnected `executor1MqttClient` immediately after `executor1.StopAsync()` in the permissive post-`last` failover test so `executor1` genuinely simulates a dead executor rather than racing `executor2`'s `412` with a late `408` on slow CI hosts, and synchronized wire-tap assertions via async bounded waits.
- **Validation**: 6/6 passed across 3 consecutive runs (plus parallel stress runs) against live Mosquitto 2.1.4.

## Commit 11 — `79474e110`: Live-Broker Concurrency, Peer-Unreachable, Session-Loss & Protocol-Violation Integration Tests

- **Summary**: Added `StreamingIntegrationTests.ConcurrencyAndProtocol.cs` testing live Mosquitto 2.1.4 `PUBACK` `NoMatchingSubscribers` (`16`) on `request[0]`, later requests, and response topics; 8 concurrent bidirectional exchanges with topic tokens, `TopicNamespace`, user properties, and monotonic HLC checks on a single shared invoker/executor pair; `IMqttSessionMonitor.SessionLostAsync` on both sides; live `400`/`415`/`505` wire protocol violations (`QoS 0`, missing/unsupported `__protVer`, unsupported `ContentType`, post-`last` data); and concurrent unary + streaming coexistence on the same clients and topic.
- **Review Findings & Fixes**:
  1. Cleared `_subscriptionTopic = null` under `_lock` in `StreamingCommandExecutor.SessionLostCallbackAsync` (matching `StreamingCommandInvoker`), eliminating a 5-second `UNSUBSCRIBE` disposal stall after executor session loss.
  2. Scoped the `$share` subscription topic filter in `ConcurrencyStreamingExecutor` by `{testId}` so concurrent test runs against the same broker never collide on the shared group.
- **Validation**: Full live-broker streaming integration suite passed **44/44** tests against Mosquitto 2.1.4, and `Protocol.UnitTests` passed **756/756** tests with 0 warnings/errors.

## Commits 12–18 — Wave 7: Simplification Pass

- **`d557e3735` Inbound parsing**: canonical `<uint>` via `uint.TryParse(NumberStyles.None)`; `__stream` split once in `ValidateIncomingPacket`; one `505` branch; dropped `StreamIncomingPacket` pass-through properties, `DiscardReason`, `GetDiagnosticIndex` and `FormatStreamHeader` self-checks.
- **`e40ef1644` Outgoing messages**: `CreateDataMessage` / `CreateControlMessage` / `CreateStatusMessage` over a `StreamRoute` record replace `StreamOutgoingPacket` and the self-validating `BuildOutgoingMessage`; user property names are validated in one place.
- **`89d117a43` Errors**: `StreamStatusCode` is the only status-code source; every `AkriMqttException` is built by one `Create` helper; `415` is classified by exact header names.
- **`1708f76f4` BCL helpers**: `Channel<T>` replaces `InboundStreamBuffer`, `SemaphoreSlim` replaces `BatchPullSignal`, `HlcDeduplicator` compares `HybridLogicalClock` directly, `ManualAckTracker` keys by `(index, HLC)`.
- **`4c2d0423a` One exchange object**: `ExchangeHandle` owns the state machine, buffer, produced stream and timers; `ExchangeTable`, `OutboundStreamPump` and `StreamingClock` (with their white-box tests) are removed; `ManualTimeProvider` moved to its own test file.
- **`2d0073804` Tests**: end-to-end coverage for executor tombstone eviction after 2xT and an unknown-correlation `c:0:last` (`400`).
- **`0303564c5` Review fixes**: deadline and eviction timers re-arm until due, so exchanges longer than ~49.7 days no longer time out early; an invocation racing `DisposeAsync` is rejected.
- **Timeout limit**: the exchange timeout and liveness interval are limited to ~49.7 days instead, so the deadline and eviction timers are plain one-shot timers again; the invoker rejects longer values and the executor limits a longer `timeout_length` or `liveness_interval` from another SDK.
- **Validation**: `Protocol.UnitTests` 683/683 passed (2 pre-existing skips), solution build 0 warnings/errors; live-broker streaming suites 44/44 in 3 consecutive runs against native Mosquitto 2.1.4, and the full `Protocol.IntegrationTests` project 72/72 (2 pre-existing skips) with the faultable broker.

## Commits 19–22 — Wave 7: Second Simplification Pass

- **`1b49c3f0a` Redundant guards**: the timer clamp derives from `StreamingProtocol.MaxIntervalSeconds`; remaining-timeout, expiry and `ReifyInterval` math drops clamps and checks the ~49.7-day limit made unreachable (a manual expiry above the remaining timeout is now capped rather than rejected); `StreamIncomingPacket.ProtocolVersion` is gone; the executor's route is replaced only when the response topic changes; no empty dictionary is allocated per message; `Reject` reuses `TryFail`.
- **`aa68281ab` State machine**: one optional terminated callback passed to the constructor replaces the callback list; no matching subscribers, exchange timeout and liveness timeout share one `End` helper.
- **`ee7a6ec85` Route and codec**: `ExchangeHandleOptions.Route` replaces four topic/partition/source properties; `ValidateIncomingPacket` names an illegal application property from the dictionary it already built.
- **Docs**: internal XML comments that only restated a member's name or signature are removed (internal `///` lines 315 → 258); the kept deadline timer and unread-entry retention are documented, and ADR 25 notes the .NET ~49.7-day limit.
- **Validation**: `Protocol.UnitTests` 677 passed (2 pre-existing skips), `Mqtt.UnitTests` 170 passed (1 pre-existing skip), solution build 0 warnings/errors; live-broker streaming suites 44/44 in 3 consecutive runs against Mosquitto 2.1.4.

## Commits 23–24 — Wave 7: Third Simplification Pass

- **`76f5847fe` Production, metadata and batch pull**: `ProduceAsync` handles a stopped production with one catch; a received entry's metadata takes over the codec's application property dictionary instead of copying it; `BatchRequests` leaves with `yield break` instead of a flag; `AcknowledgeAllRemainingAsync` drops a token no caller passed.
- **`25d6167ed` Private helpers and one correlation ID**: `ViolationToError`, `ClassifyDeserializationFailure` and `Observe` become private members of `ExchangeHandle`, `MaxIntervalSeconds` moves to `StreamHeaderCodec`, and `StreamingProtocol` is gone; `StreamPacketValidationResult` no longer carries the correlation ID the executor already parsed.
- **Validation**: `Protocol.UnitTests` 677 passed (2 pre-existing skips), solution build 0 warnings/errors; live-broker streaming suites 44/44 in 3 consecutive runs against Mosquitto 2.1.4.

## Commits 25–27 — `__ts` From the Application Clock

- **`c6689c238` (branch `maxim/dotnet-hlc-whole-ms`, off `main`) HLC within one millisecond**: `HybridLogicalClock` floors its `Timestamp`, but `Update` compared it with the unfloored wall clock, so two updates within one millisecond produced the same stamp with a counter of 0, and merging a received stamp from the same millisecond could leave the clock behind it. `Update` now floors the wall clock first. Two regression tests fail without the fix.
- **`6c855bbbd` Merge**: this branch stacks on the HLC fix by merging it, without rewriting history.
- **`4ad744925` Streaming stamps**: data, `alive` and `last` take their stamp from `ApplicationHlc.UpdateNowAsync` under the publish gate, replacing the per-exchange clock that reused the application's node ID; status messages take no stamp. One clock per process satisfies ADR 25's rule that no two clocks share a node ID, and two producers of one stream in one process can no longer emit identical stamps that the consumer would drop as redeliveries.
- **Validation**: HLC branch alone: `Protocol.UnitTests` 291, `Services.UnitTests` 213, `Protocol.MetlTests` 346, unary live-broker `Protocol.IntegrationTests` 26 passed (pre-existing skips only). This branch: `Protocol.UnitTests` 679 passed, live-broker streaming suites 44/44 in 3 consecutive runs.

## Commits 28–31 — Best-Practice Review Fixes

- **`1ea5e5031` Cancellation callbacks off the receive loop**: an exchange ended by a received message ends on the MQTT client's receive loop, where `CancellationTokenSource.Cancel()` ran the application's callbacks on the handle's token, and continuations such as `ProduceAsync` disposing the application's stream, inline. The tokens are now canceled with `CancelAsync()`: they read as canceled at once, but their callbacks run on the thread pool. A new test fails with the old `Cancel()`.
- **`064288299` One entry point to an exchange**: `ExchangeHandle` gains `IsTerminal`, `TerminalError` and `Fail`, so the invoker and executor no longer reach into its state machine; it stays visible only for the TLA+ trace tests.
- **`aae5b3e79` Batch pull and single enumeration**: `ExecuteStreamingBatchedAsync` validates its arguments at the call rather than at the first enumeration; `IResponseStream.Entries` and the handler's request stream are documented as enumerable once.
- **`aac110e5f` `MaxConcurrentExchanges` and `Busy`**: an executor limit (unlimited by default) answers a data entry that would begin one exchange too many with the new `Busy` (`503`) status and keeps its tombstone; the invoker reports `NoAvailableStreamingExecutorException`, marked as coming from the peer. A slot is released synchronously when its exchange ends, before the executor's `last` goes out. ADR 25 documents the status, the limit, its reporting, and backing off before retrying.
- **Validation**: `Protocol.UnitTests` 681 passed (2 pre-existing skips), solution build 0 warnings/errors; live-broker streaming suites 44/44 in 3 consecutive runs against Mosquitto 2.1.4.

## Commit 32 — `037f73066`: One `Canceled` Status Code

- **`037f73066` One `Canceled` status code**: the codec decided whether a status for an unknown correlation may be answered by comparing `__stat` with its own `"499"` string; it now parses `__stat` canonically and compares it with `StreamStatusCode.Canceled`, so each status code is defined once. Only `"499"` parses to 499, so the same messages are accepted or discarded.
- **Validation**: `Protocol.UnitTests` 681 passed (2 pre-existing skips), solution build 0 warnings/errors.
