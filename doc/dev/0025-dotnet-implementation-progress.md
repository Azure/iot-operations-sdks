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
| **4** | Wave 2 | ADR 25 public API types, `IMqttSessionMonitor` test wiring & `OutboundStreamPump` (`b25b40c28`) | Opus 5.5 (`w2-public-and-outbound`) | Passed (2 comments fixed) | **Done** |
| **5** | Wave 2 | `ExchangeStateMachine`, `InboundStreamBuffer`, `ExchangeTable` & `TimeProvider` timers (`2656c758c`) | Opus 5.5 (`w2-state-and-timers`) | Passed (1 comment fixed) | **Done** |
| **6** | Wave 3 | Production `StreamingCommandInvoker` & `StreamingCommandExecutor` (concurrent exchanges, batch-pull shortcut, POC cleanup & test migration) (`6b974226e`) | Opus 5.5 (`w3-invoker-executor`) | Passed (2 comments fixed) | **Done** |
| **7** | Wave 4 | Deterministic `InMemoryMqttBroker` tests: all 6 TLA+ traces, completeness, failover, manual ack & session loss (`e4f19c8d8`) | Opus 5.5 (`w4-tla-recovery-tests`) | Passed | **Done** |
| **8** | Wave 4 | Deterministic `InMemoryMqttBroker` tests: concurrent exchanges, liveness, cancellation, flow control, batch-pull & protocol violations (`8e36c1476`) | Opus 5.5 (`w4-lifecycle-flow-tests`) | Passed | **Done** |
| **9** | Wave 5 | Fix `ReleaseStreams` stop-before-fault ordering, unary RPC `__stream` filtering & lazy event handler attachment (`2f1db9ad8`) | Opus 5.5 (`w5-edge-fixes`) | Passed (`rev-final`) | **Done** |
| **10** | Wave 6 | Live-broker (Podman Mosquitto 2.1.4) integration tests: liveness (`Automatic` & `ReportedProgress` `408`), exchange timeout, `[CompleteDelivery]`, sequential `$share` failover & post-`last` heartbeat `412` (`afe89661b`) | Opus 5.5 (`it-liveness-completeness`) | Passed (1 comment fixed) | **Done** |
| **11** | Wave 6 | Live-broker integration tests: 8-way concurrency, `NoMatchingSubscribers`, `SessionLost` (plus executor `_subscriptionTopic` reset fix), `400`/`415`/`505` wire violations & unary coexistence (`79474e110`) | Opus 5.5 (`it-concurrency-protocol`) | Passed (2 comments fixed) | **Done** |
| **12** | Wave 7 | Simplification: inbound `__stream` parsing (`d557e3735`), direct outgoing message builders (`e40ef1644`), single status-code/error-factory source (`89d117a43`), BCL helpers (`1708f76f4`) | — | Passed | **Done** |
| **13** | Wave 7 | Simplification: one `ExchangeHandle` per correlation with a gated publisher and plain `TimeProvider` timers, replacing `ExchangeTable`, `OutboundStreamPump` and `StreamingClock` (`4c2d0423a`), new end-to-end tombstone tests (`2d0073804`), review fixes (`0303564c5`) | — | Passed (2 comments fixed) | **Done** |
| **14** | Wave 7 | Second simplification pass: guards made redundant by the ~49.7-day limit (`1b49c3f0a`), one terminated callback and a shared canceling-transition helper (`aa68281ab`), one `StreamRoute` per exchange and no second property scan (`ee7a6ec85`), internal doc trim and documented trade-offs | — | Passed | **Done** |
| **15** | Wave 7 | Third simplification pass: one production-stop catch, no metadata copy per received entry, `yield break` batch pull (`76f5847fe`), `ExchangeHandle`-private helpers and no duplicate correlation ID on validation results (`25d6167ed`) | — | Passed | **Done** |
| **16** | Wave 7 | `__ts` from the application clock: `HybridLogicalClock` strictly increasing within a millisecond on its own branch `maxim/dotnet-hlc-whole-ms` (`c6689c238`), merged here (`6c855bbbd`); streaming stamps data, `alive` and `last` from `ApplicationHlc` under the publish gate (`4ad744925`) | — | Passed | **Done** |
| **17** | Wave 7 | Best-practice review fixes: cancellation callbacks off the receive loop (`1ea5e5031`), owners routed through `ExchangeHandle` (`064288299`), eager batch-pull validation and single-enumeration docs (`aae5b3e79`), `MaxConcurrentExchanges` with the new `Busy` (`503`) status in ADR 25 (`aac110e5f`) | — | Passed | **Done** |
| **18** | Wave 7 | `Canceled` defined once: a status for an unknown correlation is compared with `StreamStatusCode.Canceled` after a canonical parse, not with a second `"499"` string (`037f73066`) | — | — | **Done** |

## Simplification Pass (Wave 7)

A review for unnecessary complexity found the same exchange state tracked in several places (two registries, two completion sources, the deadline three times, two 2xT tombstone timers, a pump with its own terminal flags), self-validating internal DTOs, duplicated constants and hand-rolled replacements for BCL types. Wave 7 removed them without changing the public API or the wire protocol:

- **Structure**: each exchange is one `ExchangeHandle` (state machine, bounded `Channel<T>`, produced stream, timers) in one dictionary per invoker/executor. Messages are handed to the MQTT client under a `SemaphoreSlim` gate; every decision comes from `ExchangeStateMachine`, whose decisions are just `(Action, Reply)`.
- **Timers**: plain `TimeProvider` timers instead of `ChainedTimer`. The exchange timeout and liveness interval are limited to about 49.7 days (the longest a `TimeProvider` timer waits): the invoker rejects longer values and the executor limits a longer `timeout_length` from another SDK. A terminal exchange keeps only its tombstone (no background task, no liveness/heartbeat timers) until one eviction timer forgets it after 2xT, or after ~49.7 days when that is shorter.
- **Behavior notes**: the executor replies to the response topic of the latest request-direction message; data, `alive` and `last` take their HLC stamp from the application clock (`ApplicationContext.ApplicationHlc`) under the publish gate, so one clock per process keeps every stream's stamps strictly increasing in send order (ADR 25: no two clocks share a node ID); the exchange's cancellation tokens are canceled with `CancelAsync()`, so application callbacks never run on the MQTT client's receive loop; an executor with `MaxConcurrentExchanges` answers a data entry that would begin one exchange too many with `Busy` (`503`); a manual message expiry is capped at the remaining exchange timeout however large it is.
- **Kept on purpose**: a terminal exchange keeps its deadline timer, which still cancels publishes in flight (such as the final status) once the exchange timeout passes, and keeps entries the application never read until the tombstone is evicted, because entries received before a failure are still delivered. Every unknown correlation that is answered rather than discarded gets a full tombstone, so a later `d:1` cannot begin a takeover exchange.
- **Size**: production code under `Streaming/` went from 7,688 to 4,515 lines (`Streaming/Internal/` from 5,708 to 2,674).

## Final Validation Summary

- **After the Wave 7 simplification pass**: solution build 0 warnings, 0 errors; `Azure.Iot.Operations.Protocol.UnitTests` **683 passed, 0 failed** (2 pre-existing skipped); the 394 streaming tests passed in repeated runs. Live-broker streaming suites (`StreamingIntegrationTests`, `StreamingPocTests`) passed **44/44 in 3 consecutive runs** against native Windows Mosquitto 2.1.4 (`winget install EclipseFoundation.Mosquitto`, local-only listener on `127.0.0.1:1883`), and the whole `Azure.Iot.Operations.Protocol.IntegrationTests` project passed **72/72** (2 pre-existing skips) with the faultable broker on port 1884. The Wave 6 numbers below predate Wave 7.
- **After the second simplification pass**: solution build 0 warnings, 0 errors; `Azure.Iot.Operations.Protocol.UnitTests` **677 passed** (2 pre-existing skips; 6 cases for removed guards dropped, 1 added), `Azure.Iot.Operations.Mqtt.UnitTests` **170 passed** (1 pre-existing skip); live-broker streaming suites **44/44 in 3 consecutive runs** against Mosquitto 2.1.4.
- **After the third simplification pass**: solution build 0 warnings, 0 errors; `Azure.Iot.Operations.Protocol.UnitTests` **677 passed** (2 pre-existing skips); live-broker streaming suites **44/44 in 3 consecutive runs** against Mosquitto 2.1.4.
- **After moving `__ts` to the application clock**: on `maxim/dotnet-hlc-whole-ms` alone, `Protocol.UnitTests` **291 passed**, `Services.UnitTests` **213 passed**, `Protocol.MetlTests` **346 passed** and the unary live-broker `Protocol.IntegrationTests` **26 passed** (pre-existing skips only); on this branch, `Protocol.UnitTests` **679 passed** and live-broker streaming suites **44/44 in 3 consecutive runs**.
- **After the best-practice review fixes**: solution build 0 warnings, 0 errors; `Protocol.UnitTests` **681 passed** (2 pre-existing skips; the new `Busy` test passed 10 runs in a row); live-broker streaming suites **44/44 in 3 consecutive runs** against Mosquitto 2.1.4.
- **After defining `Canceled` once**: solution build 0 warnings, 0 errors; `Protocol.UnitTests` **681 passed** (2 pre-existing skips).
- **Solution build (`dotnet build dotnet/Azure.Iot.Operations.sln`)**: **0 warnings, 0 errors** (`TreatWarningsAsErrors=true`, `net8.0` & `net9.0`).
- **Streaming unit & multi-client broker simulation tests**: **467 passed, 0 failed** (including deterministic regression tests for all 6 TLA+ counterexample traces).
- **`Azure.Iot.Operations.Protocol.UnitTests`**: **756 passed, 0 failed** (2 pre-existing skipped unary cache tests).
- **`Azure.Iot.Operations.Mqtt.UnitTests`**: **170 passed, 0 failed** (1 pre-existing skipped queue signal test).
- **Live MQTT v5 Broker Integration Tests (`Azure.Iot.Operations.Protocol.IntegrationTests` over Podman Eclipse Mosquitto 2.1.4)**: **44 passed, 0 failed** across `StreamingIntegrationTests` (`StreamingIntegrationTests.cs`, `StreamingIntegrationTests.LivenessAndCompleteness.cs`, `StreamingIntegrationTests.ConcurrencyAndProtocol.cs`) and `StreamingPocTests` (`StreamingPocTests.cs`, `StreamingPocTests.FlowControl.cs`, `StreamingPocTests.StreamFailure.cs`).
