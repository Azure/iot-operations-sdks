# RPC Streaming Lifecycle Diagrams

> Supplementary, non-authoritative visual reference for [ADR 25: RPC Streaming](0025-rpc-streaming.md).
> The ADR is the source of truth.
> New to the pattern? Start with the [visual introduction](0025-rpc-streaming-overview-diagrams.md).

## 1. Shared Lifecycle

Both roles run the **same** local state machine. Each side **produces** one stream and **consumes** the
other, and the transition labels are written from that side's own view: *my* `last` closes the stream
I produce, and the *peer's* `last` closes the stream I consume. The exchange is **gracefully complete**
only once *both* streams are closed.

| Role | Produces — closed by *my* `last` | Consumes — closed by *peer's* `last` |
| --- | --- | --- |
| Invoker | request stream | response stream |
| Executor | response stream | request stream |

```mermaid
stateDiagram-v2
    [*] --> Active: exchange established

    state Active {
        [*] --> BothOpen
        BothOpen --> ProducedClosed: send my last
        BothOpen --> ConsumedClosed: receive peer's last
        ProducedClosed --> BothClosed: receive peer's last
        ConsumedClosed --> BothClosed: send my last
    }

    BothClosed --> Completed
    Active --> Canceling: send Canceled
    Active --> Canceled: receive Canceled, answer it
    Canceling --> Completed: receive peer's last<br/>after my last was sent
    Canceling --> Canceled: receive peer's Canceled,<br/>exchange timeout, or liveness timeout
    Canceling --> Failed: Failed, Overflow, Incomplete,<br/>or protocol error status received
    Canceling --> TimedOut: Unresponsive received
    Active --> TimedOut: exchange timeout,<br/>or liveness timeout (sends Unresponsive 408)
    Active --> Failed: local failure, Failed status received,<br/>or protocol violation

    Completed --> [*]
    Canceled --> [*]
    TimedOut --> [*]
    Failed --> [*]
```

A non-success terminal — `Canceled`, `TimedOut`, or `Failed` — ends the whole exchange from any active
state, regardless of which streams are still open. `Canceling` is the one non-terminal exit from
`Active`: the side that sent `Canceled` stops producing but keeps delivering the peer's in-flight entries
until the peer's `Canceled` answer arrives (or, if its own `last` was already sent, the peer's `last` closes both streams first), its exchange timeout fires, or — with liveness on — the peer is silent for 3×`L` (see §5, §6 and §11). A local failure sends a best-effort `Failed` (`500`) status toward the peer, which observes `Failed` or, if that is lost, its own timeout. Establishment is role-specific (the invoker sends
`request[0]`; the executor receives it); see §2.

## 2. Invoker Establishment and Full Duplex

The invocation returns after the mandatory first request is sent. It does not wait for a
second request or request-stream completion. A fast response can arrive through the broker
before the return and is retained until the application begins iteration.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IA->>IS: InvokeStreamingCommand, request stream
    IS->>B: Subscribe response topic
    IS->>B: PUBLISH request[0]<br/>command topic, $partition=P
    B->>ES: request[0]
    ES->>EA: OnStreamingCommandReceived, first request
    EA-->>ES: response[0]
    ES->>B: PUBLISH response[0]<br/>response topic
    B->>IS: response[0]
    Note over IS: Buffer response[0]<br/>call has not returned yet
    IS-->>IA: Return response stream and exchange handle
    Note over IA,IS: Return follows request[0] publication,<br/>it does not wait for more requests
    IA->>IS: Iterate response stream
    IS-->>IA: Deliver buffered response[0]
    Note over IA: response[0] enables request[1]
    IA->>IS: Yield request[1]
    IS->>B: PUBLISH request[1]<br/>command topic, $partition=P
    B->>ES: request[1]
    ES->>EA: Deliver request[1]
```

## 3. Normal Bidirectional Exchange

A fuller happy path across both apps and SDKs. Beyond the interleaved data flow it shows per-entry
**indexes**, the `__stream` header, de-dup on receipt, standalone `last`, and independent stream-close.
Requests and responses may interleave, either stream may close first, and control still flows until the
exchange is terminal.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    Note over IA,EA: One correlation GUID for the whole exchange<br/>invoker produces requests, executor produces responses

    IA->>IS: Yield request[0]
    IS->>B: PUBLISH request[0]<br/>__stream=d:0:T, expiry=T, $partition=P
    B->>ES: request[0]
    Note over ES: De-dup by correlationId+index+timestamp
    ES->>EA: Deliver request[0] (index 0)

    EA-->>ES: Yield response[0]
    ES->>B: PUBLISH response[0]<br/>__stream=d:0
    B->>IS: response[0]
    Note over IS: Deliver in index order
    IS-->>IA: Deliver response[0] (index 0)

    IA->>IS: Yield request[1]
    IS->>B: PUBLISH request[1]<br/>__stream=d:1:T
    B->>ES: request[1]
    ES->>EA: Deliver request[1] (index 1)

    EA-->>ES: Yield response[1]
    ES->>B: PUBLISH response[1]<br/>__stream=d:1
    B->>IS: response[1]
    IS-->>IA: Deliver response[1] (index 1)

    Note over IA,EA: Either stream may close first, they are independent

    IA->>IS: End request stream
    IS->>B: last request<br/>__stream=c:2:last:T, no payload, $partition=P
    B->>ES: last request
    ES->>EA: Signal request stream ended
    Note over IS,ES: Request stream closed<br/>control still flows

    EA-->>ES: End response stream
    ES->>B: last response<br/>__stream=c:2:last, no payload
    B->>IS: last response
    IS-->>IA: Signal response stream ended
    Note over IS,ES: Response stream closed

    Note over IA,EA: Both streams closed, exchange Completed<br/>tombstone retained for late or duplicate packets
```

## 4. Exchange Timeout

The exchange timeout is a single overall budget for the whole exchange, not an inactivity timer — it
does **not** reset on activity. The optional liveness timer, which does reset on every message from the
peer, is separate (see §11). The invoker starts its countdown when it sends its first request; the
executor starts when it receives its first request-direction message, from that message's remaining
budget. Each request-direction message carries the invoker's
**remaining** budget in `__stream` (`d:0:T`, `c:…:T`, `s:…:T`), so a replacement executor can resume
mid-stream with the true time left.

A side moves to `TimedOut` once its budget elapses before [graceful completion](0025-rpc-streaming.md#exchange-completion)
— a lost final message, or a stalled or crashed peer. Timeout is purely local: the side reports it to
its own application and sends no timeout status, so the peer reaches its own timeout independently. The
sequence below shows the executor going silent; the invoker's budget then elapses. The symmetric case —
the invoker going silent and the executor timing out — works identically.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IS->>B: PUBLISH request[0]<br/>__stream=d:0:T, $partition=P
    Note over IS: Sent first request<br/>start exchange budget T
    B->>ES: request[0]
    Note over ES: First request received<br/>start exchange budget T
    ES->>EA: Deliver request[0]
    EA-->>ES: response[0]
    ES->>B: PUBLISH response[0]<br/>__stream=d:0
    B->>IS: response[0]
    IS-->>IA: Deliver response[0]
    IS--xB: PUBACK for response[0] lost

    Note over ES,EA: Executor disconnects or crashes<br/>stops sending responses
    Note over IS: Budget T elapses with no completion
    Note over IS: Local exchange enters TimedOut<br/>stop request production
    IS-->>IA: Report timeout
    Note over IS,B: Invoker sends no timeout PUBLISH

    B->>IS: response[0] redelivered (DUP)<br/>QoS 1, because the earlier PUBACK was lost
    IS-->>B: PUBACK response[0]
    Note over IS: Invoker already TimedOut<br/>tombstone acknowledges and ignores the duplicate
```

Because no timeout status is ever sent, each side simply retains a tombstone for as long as any
in-flight data packet could still arrive. In the example, the invoker's PUBACK for `response[0]` is
lost, so the broker redelivers it (QoS 1, `DUP` set); arriving after the invoker has timed out, it is
matched to the tombstone, acknowledged, and ignored.

## 5. Invoker-Initiated Cancellation

Cancellation is carried by a **`Canceled` status message** (`__stream=s:0`, `__stat=499`) — the
initiating cancel and its confirmation are the *same* message, so a received `Canceled` always means
the exchange is over. The invoker's travels on the **command topic** and therefore keeps `$partition`
and the remaining timeout (`s:0:T`); the executor's answer travels on the **response topic**. The
status index is `0` and carries no meaning here, since cancellation is exchange-scoped rather than
about a received entry. The side that sends `Canceled` is **canceling** until the answer arrives: it stops
producing but still delivers in-flight entries. The side that receives it becomes **canceled** at once and
answers — the sender's entries all precede its `Canceled` on the same topic, so nothing is left to drain. A
lost answer is recovered by re-issuing the cancellation — it is idempotent — and the answering side
re-answers from its terminal tombstone. The answer itself is never answered, so the two sides can't loop.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IS->>B: request[0]<br/>__stream=d:0:T, command topic, $partition=P
    B->>ES: request[0]
    ES->>EA: Deliver request[0]
    IA->>IS: Cancel
    IS->>B: Canceled<br/>__stream=s:0:T, __stat=499, command topic, $partition=P
    Note over IS: Local exchange becomes Canceling<br/>stops producing, in-flight responses still reach the app<br/>until the peer's Canceled arrives
    B->>ES: Canceled
    ES->>EA: Stop callback
    Note over ES: Local exchange becomes Canceled<br/>nothing more can arrive from the invoker
    ES->>B: Canceled<br/>__stream=s:0, __stat=499, response topic

    alt Canceled is delivered
        B->>IS: Canceled
    else Canceled dropped before delivery
        Note over B: e.g. subscriber queue full at broker
        IS->>B: re-issue Canceled<br/>__stream=s:0:T, __stat=499, $partition=P
        B->>ES: Canceled (re-issued)
        Note over ES: Canceled tombstone re-answers
        ES->>B: resend Canceled<br/>__stream=s:0, __stat=499
        B->>IS: Canceled
    end

    Note over IS: Answer received while Canceling<br/>becomes Canceled, no reply
    IS-->>IA: Exchange Canceled, cancel completes
    Note over IS,ES: Late data is acknowledged and ignored
```

## 6. Executor-Initiated Cancellation

This example starts after the executor has closed its response stream. The executor's `Canceled`
status travels on the **response topic** (no timeout field), and the invoker's answering `Canceled` —
the same message form — travels on the **command topic** with `$partition` and the remaining timeout:
control still flows after `last`.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IS->>B: request[0]<br/>__stream=d:0:T, command topic, $partition=P
    B->>ES: request[0]
    ES->>B: last response<br/>__stream=c:0:last
    B->>IS: last response
    Note over IS,ES: Response stream closed<br/>control still flows
    EA->>ES: Cancel
    ES->>B: Canceled<br/>__stream=s:0, __stat=499, response topic
    Note over ES: Local exchange becomes Canceling<br/>stops producing, in-flight requests still reach the app<br/>until the peer's Canceled arrives
    B->>IS: Canceled
    IS->>IA: Signal cancellation
    Note over IS: Stop request production<br/>local exchange becomes Canceled
    IS->>B: Canceled<br/>__stream=s:0:T, __stat=499, command topic, $partition=P

    alt Canceled is delivered
        B->>ES: Canceled
    else Canceled dropped before delivery
        Note over B: e.g. subscriber queue full at broker
        ES->>B: re-issue Canceled<br/>__stream=s:0, __stat=499, response topic
        B->>IS: Canceled (re-issued)
        Note over IS: Canceled tombstone re-answers
        IS->>B: resend Canceled<br/>__stream=s:0:T, __stat=499, $partition=P
        B->>ES: Canceled
    end

    Note over ES: Answer received while Canceling<br/>becomes Canceled, no reply
    ES-->>EA: Exchange Canceled, cancel completes
```

## 7. Protocol Error Terminates the Exchange

A **protocol violation** — a correlation-matched message that breaks the wire contract (an undeserializable
payload, a malformed `__stream`, an incompatible protocol version, a QoS 0 publish, or a sequencing break) —
is **terminal**. The recipient sends a status message (`s:<index>` + `__stat` `4xx`/`5xx`) back to the
sender identifying the offending entry, and **both parties then end the exchange** and send no further
entries. The index is diagnostic context only. A failure of the sender's own stream — an application
error or an execution failure — is reported differently, with a `Failed` status (see §8).

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IS->>B: request[0]<br/>__stream=d:0:T, command topic, $partition=P
    B->>ES: request[0]
    ES->>EA: Deliver request[0]
    EA-->>ES: response[0]
    ES->>B: response[0]<br/>__stream=d:0
    B->>IS: response[0]
    IS-->>IA: Deliver response[0]

    IS->>B: request[1]<br/>__stream=d:1:T, malformed payload
    B->>ES: request[1]
    Note over ES: Cannot deserialize payload - protocol violation
    ES->>B: status<br/>__stream=s:1, __stat=4xx, response topic
    B->>IS: status about request[1]
    Note over IA,EA: Terminal - both sides end the exchange<br/>no further entries are sent
    IS-->>IA: Exchange faulted - protocol error at index 1
    ES->>EA: Signal exchange ended
```

A protocol violation ends the exchange for both parties (see §1 and the ADR
[error handling](0025-rpc-streaming.md#error-handling)). A message with no reported status was accepted —
success is implicit.

## 8. Stream Failure

A producer ends its own stream with a **`Failed`** status (`s:0`, `__stat` `500`) when it fails — an
application error, which also carries ADR 21's `AppErrCode` and optional `AppErrPayload`, or an execution
failure the SDK detects, such as the request pump or the executor's handler throwing. Like a protocol
violation, `Failed` is terminal and not answered. The example shows the executor's handler raising an
application error after two responses.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IS->>B: request[0]<br/>__stream=d:0:T, command topic, $partition=P
    B->>ES: request[0]
    ES->>EA: Deliver request[0]
    EA-->>ES: Yield response[0], response[1]
    ES->>B: response[0], response[1]<br/>__stream=d:0, d:1
    B->>IS: response[0], response[1]
    IS-->>IA: Deliver response[0], response[1]
    EA-->>ES: Raise application error "sourceOffline"
    Note over ES: Stop response production<br/>local exchange becomes Failed
    ES->>B: Failed<br/>__stream=s:0, __stat=500, AppErrCode=sourceOffline, response topic
    B->>IS: Failed
    Note over IS: Entries before the failure were already delivered
    IS-->>IA: Response stream ends with application error "sourceOffline"
    Note over IS: Stop request production<br/>local exchange becomes Failed
```

The consumer receives every entry produced before the failure, then the error. An unhandled exception in the
executor's handler produces the same trace without `AppErrCode`, and the invoker reports an execution error. A
crashed peer sends nothing, so its peer reaches its own timeout.

## 9. Incoming Packet Classification and Terminal Races

This classifier assumes correlation lookup has found an active exchange or a retained
terminal tombstone. A message for an unknown correlation — including the one that begins an exchange — follows the
ADR's [unknown-correlation rules](./0025-rpc-streaming.md#exchange-lifetime) instead. Data is de-duplicated
before any other rule, so a redelivery never counts as a sequencing break. A timeout is never
received as a packet — it is a local event (see §4 and §11) — so it does not appear here. A side that is
`Canceling` is not terminal: it still delivers data and processes `last`. A `Failed` that arrives after the stream's
`last` leaves that stream's normal end in place and faults only the exchange. With liveness on, every packet
that reaches the exchange also restarts the liveness timer.

```mermaid
flowchart TD
    P["Incoming MQTT PUBLISH"] --> S{"__stream present?"}
    S -- "No" --> O["Route to another protocol handler"]
    S -- "Yes" --> T{"Exchange already terminal?"}
    T -- "Yes" --> RC{"Canceled 499 received and this side<br/>entered Canceled by answering one?"}
    RC -- "Yes" --> RA["Re-send Canceled"]
    RC -- "No" --> AI["Acknowledge and ignore"]
    T -- "No" --> TAG{"__stream tag"}
    TAG -- "c : alive" --> SA{"Strict completeness on and<br/>producer changed, or newer than<br/>seen data with wrong index?"}
    SA -- "Yes" --> IN
    SA -- "No" --> AL["Liveness timer restarted<br/>nothing surfaced to the app"]
    TAG -- "c : last" --> SL{"Strict completeness on and index<br/>or producer not the expected one?"}
    SL -- "Yes" --> IN["Send Incomplete 412 about this message<br/>report incomplete stream to the app, enter Failed"]
    SL -- "No" --> HC["Ignore if already closed<br/>else close this data stream"]
    HC --> BC{"Both streams closed?"}
    BC -- "Yes" --> CO["Enter Completed"]
    BC -- "No" --> AC["Remain Active or Canceling<br/>control still flows"]
    TAG -- "s status" --> ST{"__stat code"}
    ST -- "Canceled 499" --> CS{"This side Canceling?"}
    CS -- "No" --> CAN["Notify application<br/>send Canceled, stop production<br/>enter Canceled"]
    CS -- "Yes" --> CC["The answer to our cancel<br/>enter Canceled, no reply"]
    ST -- "Failed 500" --> FA["Report the stream error to the app<br/>stop production, enter Failed"]
    ST -- "Overflow 429" --> OR["Report the peer's overflow to the app<br/>stop production, enter Failed"]
    ST -- "Incomplete 412" --> IR["Report the peer's incomplete-stream error<br/>to the app, stop production, enter Failed"]
    ST -- "Unresponsive 408" --> UR["Report the peer's liveness timeout<br/>to the app, stop production, enter TimedOut"]
    ST -- "400, 415, or 505" --> PE["Protocol error<br/>surface to app, end the exchange"]
    ST -- "Unrecognized code" --> UK["Report an unknown error from the peer<br/>stop production, enter Failed"]
    TAG -- "d data" --> D["Deduplicate by correlation, index, and timestamp"]
    D --> SD{"Strict completeness on and index<br/>or producer not the expected one?"}
    SD -- "Yes" --> IN
    SD -- "No" --> BF{"Consumer buffer full?"}
    BF -- "No" --> DE["Deliver data entry"]
    BF -- "Yes" --> OV["Send Overflow 429 about this entry<br/>report overflow to the app, enter Failed"]
    CAN --> TS["Retain terminal tombstone"]
    CC --> TS
    FA --> TS
    OR --> TS
    IN --> TS
    IR --> TS
    UR --> TS
    OV --> TS
    CO --> TS
    PE --> TS
    UK --> TS
```

## 10. `__stream` Property Anatomy

Every streaming PUBLISH carries a `__stream` user property whose value takes one of **three tagged
forms**, chosen by a leading tag: **data** (`d`) for a stream entry, **control** (`c`) whose command word
is `last` or the liveness heartbeat `alive`, and **status** (`s`) for an outcome — an error about a
received message, a failure, a liveness timeout, or cancellation of the whole exchange — with the
details in the companion `__stat`. Because the form is tagged, a value only ever carries the fields that
apply to it. Each data message takes the next index in the producer's stream; a control message takes
none and carries the number of entries sent so far. A status message's index instead names the
**received** (peer's) message it reports on, and is `0` and meaningless for outcomes about the whole
exchange. The optional trailing timeout — the invoker's remaining exchange budget in whole seconds — and,
after it, the optional liveness interval appear **only on request-direction messages** (invoker →
executor) and are omitted on the response direction, since the invoker sets them. See
[the ADR](0025-rpc-streaming.md#streaming-user-property) for the authoritative grammar.

```mermaid
flowchart TD
    V["__stream value"] --> TAG{"leading tag"}

    TAG -->|d| D["Data form<br/>d : index [ : timeout [ : liveness ] ]"]
    TAG -->|c| C["Control form<br/>c : index : last or alive [ : timeout [ : liveness ] ]"]
    TAG -->|s| S["Status form<br/>s : index [ : timeout [ : liveness ] ]"]

    D --> DN["index = position in the producer stream<br/>each data message takes the next index"]
    C --> CN["index = entries sent so far, takes no index<br/>last closes the stream, alive is a heartbeat"]
    S --> SN["index = the received peer message this reports on<br/>0 and meaningless for whole-exchange outcomes<br/>outcome details carried in __stat"]

    DN --> TN["optional timeout = exchange time remaining in seconds<br/>optional liveness = heartbeat interval in seconds<br/>present on request-direction messages only, invoker to executor<br/>omitted on response-direction messages, executor to invoker"]
    CN --> TN
    SN --> TN
```

Concrete values — **request direction** (invoker → executor), timeout `T` present: `d:0:T` (data entry
0), `c:2:last:T` (the request stream's final message after entries 0 and 1), `s:1:T` (an error status
about received response 1), `s:0:T` with `__stat` `499` (cancel the exchange); with liveness interval
`L`: `d:0:T:L`, `c:1:alive:T:L`. **Response direction** (executor → invoker), timeout and liveness
omitted: `d:0`, `c:7:last`, `c:7:alive`, `s:3`, `s:0`.

## 11. Liveness

The optional liveness interval `L` separates *how long an exchange may run* (the exchange timeout, §4)
from *how quickly a dead or unresponsive peer is noticed*. Each side sends a heartbeat after `L` without
sending anything else — `alive` while its stream is open, a repeat of its own `last` once it has sent one,
or a re-issued `Canceled` while canceling — and ends the exchange after 3×`L` without hearing from the
peer, with a best-effort `Unresponsive` (`408`) status. Repeating `last` rather than sending `alive` means
a `last` lost on the way still arrives. The trace shows a backfill with a 2-hour budget and `L` = 10 s
whose executor crashes mid-stream.

```mermaid
sequenceDiagram
    autonumber
    participant IA as Invoker app
    participant IS as Invoker SDK
    participant B as MQTT broker
    participant ES as Executor SDK
    participant EA as Executor app

    IS->>B: request[0]<br/>__stream=d:0:7200:10, $partition=P
    IS->>B: last request<br/>__stream=c:1:last:7199:10
    B->>ES: request[0], last request
    ES->>EA: Deliver request[0]
    EA-->>ES: yield record[0..41]
    ES->>B: response[0..41]<br/>__stream=d:0 .. d:41
    B->>IS: response[0..41]
    IS-->>IA: deliver records 0-41
    Note over EA: Waiting on the historian,<br/>reports progress on each empty page
    ES->>B: heartbeat<br/>__stream=c:42:alive
    B->>IS: heartbeat - liveness timer restarted
    IS->>B: heartbeat - its last, repeated<br/>__stream=c:1:last:7189:10
    B->>ES: repeated last - ignored, liveness timer restarted
    Note over ES,EA: Executor crashes
    Note over IS: 30 s with nothing from the executor
    IS->>B: Unresponsive<br/>__stream=s:0:7135:10, __stat=408
    IS-->>IA: response stream ends with a liveness timeout - exchange TimedOut
    Note over IS,ES: Without liveness the invoker would wait<br/>for the rest of its 2-hour budget
```

In reported-progress mode, a hung handler that stops reporting progress has the same effect as a crash:
its heartbeats stop and the invoker times out. A peer that is alive but stuck receives `Unresponsive`,
stops producing, and reports the liveness timeout to its application.

## Coverage

| Diagram | ADR concern |
| --- | --- |
| Shared lifecycle | Core abstractions, graceful completion, terminal states |
| Invoker establishment | Full-duplex return semantics and early-response buffering |
| Normal exchange | Interleaving, independent stream-close, control lifetime after `last` |
| Timeout | Overall exchange budget from each side's start, no reset, both sides terminate locally with no wire status, tombstones |
| Invoker cancellation | `Canceled` status on the command topic with `$partition`, one message both initiates and confirms, the sender drains in `Canceling`, re-issue |
| Executor cancellation | Cancellation after stream-close, invoker's answering `Canceled` on the command topic |
| Protocol error | Terminal status about a violating message, ends the exchange for both sides |
| Stream failure | `Failed` (`500`) status for an application error (ADR 21 headers) or an execution failure; entries before it still delivered; not answered |
| Packet classification | `__stream` tag routing, terminal precedence, late packets, `Canceling` answer vs. re-answer, `alive` heartbeats, strict completeness checks and `Incomplete` (`412`), `Unresponsive` (`408`), bounded consumer buffer and `Overflow` (`429`) |
| `__stream` anatomy | The three tagged value forms, data messages take indexes and control messages carry the count, `last` and `alive` control words, status `__stat`, request-direction-only timeout and liveness interval |
| Liveness | Liveness interval separate from the exchange timeout, `alive` heartbeats, 3× silence window, best-effort `Unresponsive` (`408`), dead executor detected in seconds |
