# ADR 25: Scenario Coverage

A reading guide: for each item in the PM paper *Streaming Responses in the AIO SDK*, the sections of [ADR 25](./0025-rpc-streaming.md) that address it.

All four scenarios are one request answered by a stream of responses; in ADR 25 terms, a request stream of one entry followed by `last`. When the consumer may be slower than the producer, the same scenarios use batch pull instead: the request stream stays open and each request entry asks for the next batch (see back-pressure below).

## Problem statement and desired SDK experience

| Paper item | Read | How |
| ---- | ---- | ---- |
| Bespoke chunk identifiers, completion markers, correlation | [`__stream`](./0025-rpc-streaming.md#streaming-user-property), [completion](./0025-rpc-streaming.md#exchange-completion), [routing](./0025-rpc-streaming.md#topics-and-routing) | The protocol owns the entry index, `last`, and the correlation GUID |
| Requests over 10 minutes | [Timeout](./0025-rpc-streaming.md#timeout-support), [liveness](./0025-rpc-streaming.md#liveness) | The caller sets a total exchange budget as long as it needs, and, separately, an opt-in liveness interval: heartbeats during quiet periods, so a crashed or stuck peer is detected within 3 intervals instead of at the end of the budget. A long history read can report progress per page to keep its heartbeats going. Keep the executor count stable while such exchanges run: adding or removing an executor can move them to another executor ([accepted limitation](./0025-rpc-streaming.md#partition-affinity-broker-assumption)) |
| `await foreach (var item in client.ExecuteStreamingAsync(request))` | [Invoker](./0025-rpc-streaming.md#invoker-behavior), [errors](./0025-rpc-streaming.md#reporting-errors-to-the-application) | SDK shortcut: one request in, a plain async sequence out; terminal errors are raised from the loop |

## Representative scenarios

| Scenario | Read | How |
| ---- | ---- | ---- |
| 1. Incremental OPC UA browse | [Requirements](./0025-rpc-streaming.md#requirements), [producing](./0025-rpc-streaming.md#producing-and-consuming) | Each node is an entry sent when found; no total count needed up front |
| 2. Historic read / backfilling | [Producing](./0025-rpc-streaming.md#producing-and-consuming), [completeness check](./0025-rpc-streaming.md#completeness-check), [stream failure](./0025-rpc-streaming.md#stream-failure), [non-requirements](./0025-rpc-streaming.md#non-requirements) | Entries arrive in order with their index. The executor sends `last` only after every node's continuation chain has finished and its cleanup succeeded; a source, continuation-point or cleanup failure ends the stream with an application error after the records already sent. A backfill declares complete delivery, so the completeness check is always on: a lost entry, a missing tail before `last`, or an executor restart ends the stream with an incomplete-stream error. Measurement time belongs in the payload, and exactly-once ingestion stays with the application |
| 3. W3C WoT TD streaming | [Requirements](./0025-rpc-streaming.md#requirements) | One TD per entry as each device is discovered; every entry has the same payload type |
| 4. OpenUSD artefact download | [Requirements](./0025-rpc-streaming.md#requirements), [producing](./0025-rpc-streaming.md#producing-and-consuming) | The scene streams as self-contained USD layers, one per entry; the consumer composes each onto its stage as it arrives, so a partial scene renders before the stream ends (POC: `OpenUsdSceneComposition`) |

## Platform requirements

| Requirement | Read | How |
| ---- | ---- | ---- |
| Correlation | [Routing](./0025-rpc-streaming.md#topics-and-routing) | One SDK-generated correlation GUID on every message of the exchange |
| Ordering | [Producing](./0025-rpc-streaming.md#producing-and-consuming) | Responses use the invoker's own (non-shared) topic, so MQTT delivers them in publish order; a loss leaves a gap but never reorders |
| Completion | [Completion](./0025-rpc-streaming.md#exchange-completion), [why `last`](./0025-rpc-streaming.md#last-message-being-its-own-message) | Standalone `last` control message; the consumer's sequence simply completes |
| Error propagation | [Stream failure](./0025-rpc-streaming.md#stream-failure), [status codes](./0025-rpc-streaming.md#status-codes), [errors](./0025-rpc-streaming.md#reporting-errors-to-the-application) | `Failed` (`500`), with ADR 21 `AppErrCode` for an application error; the consumer's stream ends with the error after the earlier entries |
| Back-pressure | [Flow control](./0025-rpc-streaming.md#flow-control) | The next entry is taken only after the broker accepted the previous one, which paces the producer to the broker, not to the consumer. A bounded consumer buffer ends the exchange with `Overflow` (`429`) when full. To pace the producer to the consumer, use batch pull: the request stream stays open and each request entry asks for the next batch |
| Payload fidelity | [Producing](./0025-rpc-streaming.md#producing-and-consuming), [requirements](./0025-rpc-streaming.md#requirements) | Each entry is one MQTT message carrying one serialized item, so items arrive exactly as emitted, never merged or split |

The .NET POC exercises these in [`StreamingPocTests`](../../../dotnet/test/Azure.Iot.Operations.Protocol.IntegrationTests/).
