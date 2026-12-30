---
marp: true
theme: default
paginate: true
size: 16:9
style: |
  section { font-size: 27px; }
  h1 { font-size: 52px; }
  h2 { font-size: 36px; }
  pre { font-size: 21px; line-height: 1.35; }
  table { font-size: 24px; }
  section.lead { text-align: center; }
  section.diagram { padding: 16px; display: flex; align-items: center; justify-content: center; }
  section.diagram p { margin: 0; }
---

<!-- _class: lead -->
<!-- _paginate: false -->

# RPC streaming

Many requests and many responses in one command, over MQTT 5

[ADR 25](./0025-rpc-streaming.md)

<!--
About 30 minutes, then discussion. The ADR is the source of truth.
-->

---

## The problem

A command today is one request and one response. These do not fit:

- **One request, many responses:** a history read, a browse, a large download in parts
- **Many requests, one response:** an upload
- **Many of both:** an interactive session

Each team builds its own markers, correlation, and cleanup on top of unary RPC.

**Out of scope:** splitting one large payload, built-in backpressure, resuming an interrupted exchange, exactly-once processing

---

<!-- _class: diagram -->

![h:685](./0025-rpc-streaming-conceptual-model.svg)

<!--
One invocation is one exchange with two independent streams. Completion, cancellation, and timeout belong to the exchange.
-->

---

## A normal exchange

```text
Invoker                                          Executor

first       c:0:first:P:60   ───────────────▶    begins the exchange (60 s)
request 0   d:0:P            ───────────────▶
            ◀───────────────   d:0:E             response 0
request 1   d:1:P            ───────────────▶
last        c:2:last:P       ───────────────▶    request stream closed
            ◀───────────────   d:1:E             response 1
            ◀───────────────   c:2:last:E        response stream closed

                  both streams closed: completed
```

The invocation returns once the broker accepts `first`, so a request can depend on an earlier response.

---

## The `__stream` property

| Kind | Format | Example |
| ---- | ---- | ---- |
| Begins the exchange | `c:0:first:<producer>:<timeout>[:<liveness>]` | `c:0:first:P:7200:10` |
| Data | `d:<index>:<producer>` | `d:0:P` |
| Closes the stream | `c:<count>:last:<producer>` | `c:4:last:P` |
| Heartbeat | `c:<count>:alive:<producer>` | `c:4:alive:P` |
| Status | `s:<index>`, with the code in `__stat` | `s:0` and `499` |

- **Index and count** reveal repeated and missing entries.
- **Producer ID**, a GUID for each stream, reveals a second executor.

<!--
This is the part that is expensive to change later, because it becomes protocol version 1.0.
-->

---

## Topics and routing

- **Request topic:** all messages from the invoker to the executor
- **Response topic:** all messages back; unique to the invoker
- **Correlation ID:** the same on every message of the exchange

Several executors share a subscription. Every request-topic message then needs the same `$partition`, so that the whole exchange reaches one executor.

Every message is QoS 1, and is acknowledged as soon as it is received.

---

## Flow control and lost entries

**Flow control**

- A producer sends the next entry only after the broker has accepted the previous message.
- A consumer has a limited buffer. If it is full, the exchange ends with `Overflow`.
- A slow invoker can ask for one batch at a time (batch pull).

**Completeness check**

- Off by default: a lost entry leaves a gap in the indexes.
- On: a lost entry ends the exchange with `Incomplete`.
- A command can require it, for example a backfill.

---

<!-- _class: diagram -->

![h:685](./0025-rpc-streaming-timeout-support.svg)

<!--
Two settings with two jobs: the exchange timeout limits how long an exchange may run, and liveness limits how long a dead peer goes unnoticed.
-->

---

<!-- _class: diagram -->

![w:1160](./0025-rpc-streaming-cancellation.svg)

<!--
Canceled both requests a cancellation and answers one. The side that canceled always ends as canceled.
-->

---

<!-- _class: diagram -->

![h:685](./0025-rpc-streaming-errors.svg)

<!--
Every status ends the exchange on both sides. Only Canceled is answered.
-->

---

<!-- _class: diagram -->

![w:1120](./0025-rpc-streaming-disconnection.svg)

<!--
A lost connection is harmless if the MQTT session survives. An exchange never outlives either of its sides.
-->

---

## In .NET

```csharp
// One request, many responses
await foreach (HistoryRecord r in invoker.ExecuteStreamingAsync(request)) { ... }

// Many of both
var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
    requests,
    exchangeTimeout: TimeSpan.FromHours(2),
    livenessInterval: TimeSpan.FromSeconds(10));

await foreach (var r in responses) { ... }
await exchange.Completion;

// Executor: requests in, responses out
executor.OnStreamingCommandReceived = (requests, metadata, exchange) => Respond(requests);
```

<!--
Illustrative: this is the API in the ADR's appendix. The .NET code still has to be updated to the current design.
-->

---

## Decisions needed

**1. The wire format**, which becomes protocol version `1.0`

**2. The limitations**

- A crash of either side ends the exchange.
- If the group of executors changes, a running exchange may fail, and in rare cases a command runs twice.
- Success proves to the invoker that it has every response, if the completeness check is on. It does not prove that every request arrived.
- Routing by `$partition` and `no matching subscribers` rely on the MQ broker, not on MQTT 5.

The rules are checked by a [TLA+ model](./0025-rpc-streaming-tla-validation.md).
