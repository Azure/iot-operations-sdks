# ADR 25 (.NET SDK): Implementation Progress Tracker

> Branch: `maxim/dotnet-rpc-streaming` (based on `adr-25-review-fixes` @ `13cbae2af`)
> Normative spec: [ADR 25: RPC Streaming](./adr/0025-rpc-streaming.md) · [TLA+ Validation Report](./adr/0025-rpc-streaming-tla-validation.md)
> Commit log summaries: [0025-dotnet-commit-summaries.md](./0025-dotnet-commit-summaries.md)

## Design Decisions Locked In

- **Public API**: Strictly aligned to [ADR 25 Appendix](./adr/0025-rpc-streaming.md#illustrative-net-api) (`IExchangeHandle`, `IResponseStream<T>`, plain `IAsyncEnumerable<T>` for requests, `[CompleteDelivery]`, `LivenessMode`, `ReportProgress()`, single-request & batch-pull shortcuts).
- **Error Hierarchy**: `AkriMqttException` base across all streaming/protocol errors, with typed subclasses (`StreamingApplicationException`, `StreamOverflowException`, `StreamIncompleteException`) inheriting from `AkriMqttException`.
- **Backpressure (`$high_priority`)**: Omitted on all streaming messages so bulk streams preserve broker `PUBACK` pacing, do not starve unary mRPC / State Store, and maintain single-priority per-topic FIFO ordering.
- **Scope**: `.NET` runtime (`Azure.Iot.Operations.Protocol` + `Azure.Iot.Operations.Mqtt` session-loss hook) + deterministic unit tests + migrated integration tests.

## Wave & Commit Status

| Step | Wave | Slice / Commit Scope | Agent | Code Review Gate | Status |
| :--- | :---: | :--- | :--- | :--- | :--- |
| **1** | Wave 1 | `IMqttSessionMonitor` session-loss seam + `AkriMqttException` streaming hierarchy & error factories (`a8a9e7e65`) | Opus 5.5 (`w1-errors-session`) | Passed (4 comments fixed) | **Done** |
| **2** | Wave 1 | `StreamingVersion` (`1.0`) + `StreamHeaderCodec` (`__stream` canonical `<uint>`, property & QoS validation, expiry math) (`beb7ad691`) | Opus 5.5 (`w1-wire-codec`) | Passed (1 comment fixed) | **Done** |
| **3** | Wave 1 | `HlcDeduplicator` (TLA+ Fixes 1 & 4) + `ManualAckTracker` + `InMemoryMqttBroker` multi-client test harness (`672122c12`) | Opus 5.5 (`w1-dedup-ack-broker`) | Passed (1 comment fixed) | **Done** |
| **4** | Wave 2 | ADR 25 public API types (`[CompleteDelivery]`, `LivenessMode`, `IExchangeHandle`, `IResponseStream<T>`, metadata & entries) | Opus 5.5 (`w2-public-api`) | Pending | In Progress |
| **5** | Wave 2 | `StreamingExchange` & `ExchangeTable` (state machine, $2\times T$ tombstones, single-sequence pacing, bounded buffer, liveness & cancel timers) | Opus 5.5 (`w2-exchange-engine`) | Pending | In Progress |
| **6** | Wave 3 | Production `StreamingCommandInvoker` & `StreamingCommandExecutor` (concurrent exchanges, batch-pull shortcut, POC cleanup & test migration) | Opus 5.5 (`w3-invoker-executor`) | Pending | Pending |
| **7** | Wave 3 | Deterministic unit & multi-client `InMemoryMqttBroker` test suite (all 6 TLA+ traces, liveness, cancel, failover, violations) | Opus 5.5 (`w3-tla-e2e-tests`) | Pending | Pending |
