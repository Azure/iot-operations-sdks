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
