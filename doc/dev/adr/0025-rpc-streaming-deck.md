---
marp: true
theme: default
paginate: true
size: 16:9
header: 'ADR 25 — RPC Streaming'
footer: 'doc/dev/adr/0025-rpc-streaming.md'
style: |
  section { font-size: 25px; }
  section.lead { text-align: center; }
  section.lead h1 { font-size: 52px; }
  h1 { font-size: 38px; }
  h2 { font-size: 30px; }
  pre { font-size: 16px; line-height: 1.35; }
  table { font-size: 21px; }
  blockquote { font-size: 21px; color: #555; }
  section.divider { text-align: center; }
  section.divider h1 { font-size: 46px; }
---

<!-- _class: lead -->
<!-- _paginate: false -->
<!-- _header: '' -->

# ADR 25 — RPC Streaming

Many requests and many responses per command invocation, over MQTT 5

**60 min:** ~30 min walkthrough · ~30 min discussion

Source of truth: `doc/dev/adr/0025-rpc-streaming.md`
Visual companion: `0025-rpc-streaming-lifecycle-diagrams.md`

<!--
Opening: this ADR has been through a couple of focused reviews, but most of the room
has not read it. So today is a from-scratch walkthrough, not a diff review.
Set the contract up front: I will talk for about 30 minutes, please hold structural
questions to the marked pause points, and we keep the back half for discussion.
-->

---

## Agenda and what I need from you

| # | Segment | Time |
| --- | --- | --- |
| 1 | Problem, requirements, prior art | ~6 min |
| 2 | The model: exchange, two half-streams, completion | ~6 min |
| 3 | Happy paths on the wire | ~7 min |
| 4 | `__stream` property and routing | ~8 min |
| 5 | Failure semantics (timeout, cancel, errors, recovery) | ~3 min |
| — | **Discussion / decisions** | ~30 min |

**Asks:** (1) agree this is a *separate* communication pattern; (2) sign off on the
`__stream` wire shape before implementation; (3) confirm the accepted limitations.

<!--
Say explicitly: the wire shape is the expensive thing to change later, because it
becomes protocol version 1.0. Everything else is refactorable.
-->

---

<!-- _class: divider -->

# 1. Problem, requirements, prior art

---

## Today: one request, one response

Our command pattern is strictly unary — invoker sends one request, executor returns one response.

Customers have asked for the shapes that do not fit:

- upload/ingest: **many requests**, one summary response
- long-running query or subscription-like read: one request, **many responses**
- interactive session: **many of both**, interleaved, either side able to stop

Workarounds today mean inventing per-application correlation, chunking, and cleanup on top of
unary RPC — every team differently, none of it recoverable after a crash.

<!--
Keep this short. The point is only: the gap is real and recurring, and the workarounds
are the part that costs us, because each is a private protocol we do not test.
-->

---

## Requirements (the MUSTs)

- Arbitrary number of requests **and** responses per invocation; a stream may be exactly one entry
- A request stream has **at least one** entry; a response stream may have **none** (just `last` at
  index 0 — e.g. a history read over a range with no data)
- Every entry in a stream has the **same payload type** — the shape never changes mid-stream
- Producer may send its first entry **without knowing the total count**
- Each surfaced entry carries its **index** in the stream
- Multiple streaming commands run **simultaneously and independently**
- **No unbounded buffering** on either side: the producer is paced by the broker, the consumer's buffer is limited
- **Either** side may cancel at any time
- Entries flow at **arbitrary times relative to each other** — only rule: the invoker starts with a request
- Either side may **end its own stream gracefully** at any point, without a full final entry
- If an executor crashes, another executor in the group (or the same one restarted) can **pick the request stream up**
  (message routing only — the crashed handler's state is not recovered)

<!--
Highlight two: "without knowing the total count" kills any header-declared length,
and "end gracefully without a full entry" is what forces the standalone last message.
The executor-crash requirement is what forces shared subscriptions and partitioning.
-->

---

## Non-requirements (deliberately out of scope)

| Not doing | Why |
| --- | --- |
| Chunking one large payload across entries | We do not verify a stream arrived in full — a stricter layer on top does that (ADR 34) |
| Delivering entries in their **intended** order | Entries may be lost; we surface in receive order and expose index + timestamp |
| Resuming after the **invoker** crashes | Its response topic is unique to it — in-flight responses cannot be re-routed |
| A built-in consumer → producer **pace signal** (credits) | A consumer that needs to set the pace asks for batches on the request stream |
| Application timestamps / data-time ordering | The HLC timestamp is send time, not measurement time — that belongs in the payload |
| Exactly-once, or a cross-exchange resume cursor | A complete stream proves receipt of what was emitted; retries may repeat records |

These are the things people ask for first. They are accepted limitations, not oversights.

<!--
Pre-empt the loudest questions. Ordering is the one to dwell on: we hand the app the
index, the app decides whether it cares. Guaranteed ordering over a lossy transport
would require gap detection plus retransmission, which is a much bigger protocol.
-->

---

<!-- _class: divider -->

# 2. The model

---

## Decision at a glance

| Concern | Decision |
| --- | --- |
| Pattern | **New** pattern: streaming command invoker / executor, own protocol version `1.0` |
| Unit of work | One **exchange** = one correlation GUID = two streams |
| Wire marker | One `__stream` user property, three tagged forms: `d` data, `c` control, `s` status |
| End of a stream | Standalone **`last`** control message (`c:<idx>:last`) |
| Completion | Exchange completes only when **both** streams have closed |
| Timeout | Single **exchange budget**, local timers on both sides, remaining value on every request; opt-in **liveness** (heartbeats, 3× silence window) detects a dead peer separately |
| Cancellation | `Canceled` status, `__stat` `499` — one message both initiates and confirms |
| Errors | Protocol violations end the exchange; a producer's stream failure ends it with a `Failed` status (ADR 21 headers for application errors) |
| Flow control | Producer takes its next entry only after the broker accepts the previous one; bounded consumer buffer — full ends the exchange with `Overflow` (`429`) |
| Routing | Shared-subscription command topic + `$partition` = invoker client id |

<!--
This is the slide to photograph. Everything after it is elaboration; if someone drops
off, this is the summary they need.
-->

---

## One exchange, two streams

- Each side **produces** one stream and **consumes** the other:
  invoker produces requests / consumes responses; executor is the mirror
- Both together are one **exchange** — the unit of correlation, timeout, and cancellation
- Streams surface as plain async sequences: you **supply** the one you produce, **iterate** the one you consume
- Completion, cancellation, and timeout are **exchange-scoped** — one per invocation, never per direction

```text
             requests  (d:0:T, d:1:T, ..., c:n:last:T)
   Invoker  ───────────────────────────────────────────▶  Executor
            ◀───────────────────────────────────────────
             responses (d:0,   d:1,   ..., c:m:last)
```

<!--
The asymmetry to stress: the two directions are independent in progress but joined in
lifecycle. One cancel token, one timeout, two independent close events.
-->

---

## Entries and the two metadata scopes

Every entry is a user **payload** plus metadata, and metadata lives at two scopes:

| Scope | Applies to | On the wire |
| --- | --- | --- |
| **Message** metadata | the single entry it travels with | that entry's user properties |
| **Stream** metadata | the whole stream in one direction | derived by the SDK from the topic and MQTT properties every message carries |

- Stream metadata is **asymmetric**: request-stream metadata ≠ response-stream metadata
  (mirrors unary RPC's request/response metadata, minus user properties)
- It is **SDK-derived only** — correlation, invoker client id, topic tokens, partition (request), content type
  and payload format (both); app-defined properties are always per entry, so the two never collide on the wire
- Every message carries what it comes from, so **losing the first message does not lose it** — which is also
  what lets a replacement executor recover mid-stream, even from a lone `last`

<!--
"Repeat and read once" is the recurring trick in this design: anything a late joiner or
a replacement needs must be on every message, because there is no first-message guarantee.
-->

---

## Completion: both halves must close

- A producer ends **its own** stream with `last` — which asserts it **finished successfully**; any failure
  that leaves its result incomplete, including cleanup, ends the stream with `Failed` instead
- Closing one stream does **not** end the exchange — the side stays active for control traffic
- **Gracefully complete** = invoker sent its `last` request **and** received the `last` response
  (and symmetrically for the executor)
- Any other terminal — cancel, failure, timeout, protocol violation — ends the whole exchange immediately
- After terminal, state is kept as a **tombstone** so late or duplicate packets stay routable
  and are never mistaken for a new stream — all of them are acknowledged and ignored; only a re-issued
  cancel is re-answered

```text
BothOpen ──my last──▶ ProducedClosed ──peer last──▶ Completed
BothOpen ──peer last──▶ ConsumedClosed ──my last──▶ Completed
Active   ──cancel | failure | timeout | protocol error──▶ Terminal
```

<!--
This was the one real correctness bug found in review: an earlier draft let the response
last alone end the exchange, which left the request half unprotected. Both-halves is the
fix, and the state machine is identical for both roles.
-->

---

<!-- _class: divider -->

# 3. Happy paths on the wire

---

## Happy path 1 — establishment, and why we return early

```text
 1  INV   SUBSCRIBE  clients/<invoker-id>/...        response topic, before publishing
 2  INV   PUBLISH    <command topic>   corr=G   __stream=d:0:30   $partition=<invoker-id>
 3  ===>  InvokeStreamingCommandAsync RETURNS (responseStream, exchangeHandle)
 4  EXE   receives request[0]  ->  OnStreamingCommandReceived(requests, meta, exchange)
 5  EXE   PUBLISH    <response topic>  corr=G   __stream=d:0
 6  INV   buffers response[0] until the app starts iterating
```

- The invoker activates response reception, sends the **mandatory first request**, then returns —
  it does **not** wait for the second request or for the request stream to end
- Otherwise a full-duplex app deadlocks: request *n+1* depends on response *n*, which needs the call to return
- Empty request stream or setup failure → the invocation **fails before** an exchange exists

<!--
This ordering was validated against a formal model: making the return wait for the
request stream to end produces a genuine liveness failure. Mention it as evidence, not
as a tangent.
-->

---

## Happy path 2 — full duplex, interleaved

```text
INV ──▶ cmd    d:0:30    request[0]      $partition=P
EXE ──▶ resp   d:0       response[0]
INV ──▶ cmd    d:1:28    request[1]      $partition=P
EXE ──▶ resp   d:1       response[1]
EXE ──▶ resp   d:2       response[2]     executor may run ahead — no lock-step
INV ──▶ cmd    d:2:25    request[2]      $partition=P
```

- Indexes are **per producer**, so the two directions count independently
- Consumer de-dups on **correlationId + index + timestamp** (HLC) — QoS 1 may redeliver. On one
  session, delivery is ordered and one HLC's values strictly increase (ms, then counter — even if the wall
  clock steps back), so it keeps just the **latest timestamp per node ID**: anything not later is a
  redelivery (on an executor takeover, a separate mark covers pre-takeover entries reclaimed after later
  ones). Needs a unique node ID per clock instance (e.g. random). Memory stays constant however long the stream runs
- Entries are acknowledged automatically on receipt into the consumer's buffer; **manual ack is executor-only**
  (the invoker cannot resume a response stream after a crash, so holding an ack buys it nothing)
- Manual ack has a cost: acks go out in arrival order across the connection, so a held ack stalls every later
  ack on that client, and at Receive Maximum the broker stops delivering. Ack each entry once processed;
  the SDK acks leftovers when the exchange ends, and acks a redelivered duplicate along with its original

<!--
Two things to call out: the timeout field is a live countdown (30, 28, 25), and the
timestamp in the de-dup key is what separates a redelivery from a restarted producer
that reused index 0. Come back to that on the recovery slide.
-->

---

## Happy path 3 — graceful close

```text
INV ──▶ cmd    c:3:last:22    no payload, no app user properties, $partition=P
EXE                            signals "request stream ended" to the app
EXE ──▶ resp   c:3:last       no payload
INV                            signals "response stream ended" to the app
                               both closed  ->  Completed  ->  tombstone retained
```

- `last` shares the producer's index counter with data — it is the next index, not a flag on an entry
- **New** data for a stream **after** its `last` is a protocol violation (delivery order is guaranteed);
  a redelivered entry is dropped by de-dup first, and a repeated `last` is ignored
- Control traffic keeps flowing after `last` until the exchange is terminal

<!--
Pause point 1. Ask for questions on the model and the happy paths before going into
the wire format, because the rest only makes sense on top of these three traces.
-->

---

<!-- _class: divider -->

# 4. `__stream` and routing

---

## Topics and routing

| Direction | Topic | Subscription | Notes |
| --- | --- | --- | --- |
| Invoker → executor | **command topic** | **shared** subscription | same prefix/suffix and custom topic tokens as unary RPC |
| Executor → invoker | **response topic** `clients/{invoker id}/...` | invoker only, not shared | invoker subscribes **before** publishing |

- One **correlation GUID** identifies the whole exchange; every message of both directions carries it
- Each direction carries its own **data, control, and status** messages on the same topic
- Every request-direction message also carries the **response topic** and
  `$partition = <invoker client id>`

<!--
Shared subscription is what satisfies the executor-crash requirement: the group survives
an individual executor. It is also what creates the partitioning requirement on the next
slide.
-->

---

## `$partition` — on *every* command-topic packet

Shared subscription means the broker is free to hand any packet to any executor in the group.

**Every** command-topic packet for an exchange must carry the same `$partition`:

- request data (`d:…`)
- control: the `last` request and `alive` heartbeats (`c:…`)
- every invoker status (`s:…`) — `Canceled` whether initiating or confirming, `Failed`, `Unresponsive`,
  or an error about a received response

Otherwise a packet lands on an executor that holds **no state for that correlation** and is
silently dropped — a lost `last` or a lost cancel confirmation, with no error anywhere.

Response-topic packets need only the correlation, since that topic is already unique to the invoker.

<!--
This is a review finding, not an original design point: the first draft only partitioned
request data. It was proven with a two-executor routing model where the last request
routed to the wrong executor in four steps.
-->

---

## The `__stream` user property

Every streaming PUBLISH carries exactly one `__stream` value, in one of three **tagged** forms:

```txt
<property_value> ::= <stream_entity_metadata> | <stream_control_metadata> | <stream_status_metadata>

<stream_entity_metadata>  ::= "d" ":" <message_index> [ ":" <timeout_length> [ ":" <liveness_interval> ] ]
<stream_control_metadata> ::= "c" ":" <message_index> ":" <control_command_word> [ ":" <timeout_length> [ ":" <liveness_interval> ] ]
<stream_status_metadata>  ::= "s" ":" <message_index> [ ":" <timeout_length> [ ":" <liveness_interval> ] ]

<message_index>         ::= <uint>
<timeout_length>        ::= <uint>
<liveness_interval>     ::= <uint>
<control_command_word>  ::= "last" | "alive"
```

Because the form is **tagged**, a message only ever carries the fields that apply to it —
there are no fields to ignore, and no ambiguous empty positions.

<!--
Emphasise the tag choice: an earlier shape was a fixed positional tuple with empty slots,
which forced every reader to know which slots were meaningful for which message kind.
-->

---

## `__stream` fields

| Field | Type | Meaning |
| --- | --- | --- |
| `message_index` | uint | **d**: position in the **producer's** stream — each data message takes the next index. **c**: entries sent so far — takes no index. **s**: index of the **received** message the status is about (the *peer's* counter) — or `0`, ignored, for whole-exchange outcomes (`499`, `500`, `408`) and for a message with an unreadable `__stream`. |
| `control_command_word` | `last`, `alive` | **c** only — `last` closes the producer's stream; `alive` is a liveness heartbeat. No payload, no app user properties. |
| `timeout_length` | uint | Invoker's **remaining exchange budget in seconds**. **Request direction only**; omitted executor → invoker. |
| `liveness_interval` | uint | Invoker's **liveness interval in seconds**, after the timeout. **Request direction only**, present only when liveness is on. |

Companion property on status messages: `__stat` (`499` = `Canceled`, `500` = `Failed`, `429` = `Overflow`,
`412` = `Incomplete`, `408` = `Unresponsive`,
or a `400`/`415`/`505` protocol error), plus optional human-readable `__stMsg`.

<!--
The index switching reference frame on status messages is the subtle bit. Say it plainly:
d and c count my own stream, s points at your message.
-->

---

## Message properties

Same MQTT properties as vanilla RPC requests and responses, except:

- **every message:** `__stream`, message expiry in **both** directions, and `__protVer` — missing → `505`,
  not assumed `0.1`
- **data and control:** `__ts` is **required** — de-dup key, and its node ID identifies the producer
- **every request-direction message** (data, control, status): response topic and `$partition`
- **only data** has a payload, content type, and app user properties (plus a `Canceled` reason);
  status messages carry `__stat`, never `__apErr`

Missing or invalid → protocol violation, as in vanilla command errors (`400`/`415`/`505`). Unusable
correlation data, or no response topic on the message that begins an exchange → discarded.

<!--
Lists only the deltas; vanilla's message-metadata and command-errors references cover the rest.
-->

---

## `__stream` by example

**Request direction** (invoker → executor) — timeout present, `$partition` required:

| Value | Meaning |
| --- | --- |
| `d:0:10` | data entry 0; 10 s of exchange budget left |
| `c:4:last:6` | request stream's final message, after entries 0–3; budget down to 6 s |
| `s:1:10` | status about the **received response 1** — `__stat` carries the code |
| `s:0:10` + `__stat=499` | cancel the whole exchange (index 0 is meaningless here) |
| `d:0:7200:10` / `c:1:alive:7189:10` | with liveness: 2-hour budget, 10 s interval; a heartbeat after 10 s quiet |

**Response direction** (executor → invoker) — identical forms, timeout and liveness omitted:
`d:0` · `c:7:last` · `c:7:alive` · `s:3` · `s:0`

<!--
Walk one request-direction and one response-direction value out loud, character by
character. This is the slide people will reference during implementation.
-->

---

## Why `last` is its own message

Three options were considered:

| Option | Verdict |
| --- | --- |
| Final-message flag on a **fully-fledged entry** | Fails the requirement to end a stream when no entry is available to send |
| Flag allowed on **either** a full entry or a bare message | Ambiguous when the app sends no payload and no user properties — cannot tell "stream over" from "final entry" |
| **Standalone `last` control message** | Unambiguous, always available, costs one extra small publish per stream |

Consequence: `last` carries no payload and no application-provided user properties, and is
**never surfaced as a stream entry** — it is delivered as a "stream ended" signal.

<!--
Cheap slide, but it closes off a question that came up in every previous review.
-->

---

<!-- _class: divider -->

# 5. Failure semantics

---

## Timeout: one budget for the exchange

- Invoker configures an **exchange timeout** — total elapsed budget, **not** an inactivity timer,
  and it never resets. Configurable default; positive, finite, rounded up to whole seconds
- Both sides run **local** countdowns: invoker from sending request 0, executor from the first
  request-direction message it receives, using that message's remaining budget
- On expiry a side reports the timeout to its own app and stops — **no timeout status is sent** for
  the budget; the peer reaches its own timeout independently
- Every request-direction message repeats the **remaining** budget, so a replacement executor
  inherits the true time left

**Per-message expiry**: defaults to the remaining budget, always **capped** at it, positive and rounded up
— a message can never outlive its exchange (except an `alive`, whose expiry is `L`; a late one is simply
discarded), and is never sent with `0` (some clients read `0` as "never
expires"). Receivers don't check it: the broker may count it down to `0`.
No redelivery can arrive after it expires, so the tombstone outlasting it is enough for de-dup.

<!--
The budget caps how long an exchange may run. On its own it is also the only way a dead peer is noticed,
so a 2-hour backfill would hang 2 hours after its executor dies — that is what liveness (next slide) fixes.
-->

---

## Liveness: run long, detect failure fast

- **Two settings, two jobs:** the exchange budget caps how long the exchange may run; the opt-in
  **liveness interval `L`** caps how long a dead or stuck peer goes unnoticed
- The invoker sets `L` per exchange; it rides after the timeout on every request-direction message
- **Heartbeat** after `L` with nothing else sent: `c:<next index>:alive` while the stream is open —
  takes no index, never surfaced, expiry `L`; a repeat of its own `last` after sending it; a re-issued
  `Canceled` while `Canceling`. So a lost `last` or `Canceled` still gets through
- **Detection:** a 3×`L` timer, restarted by any message from the peer → liveness timeout + best-effort
  **`Unresponsive`** (`s:0`, `__stat=408`); only one side noticed, so it is announced
- **Signal source:** automatic (SDK timer — process is alive), or, executor only, **reported progress**
  (a heartbeat only after new progress, at least once per `L`, and at once if `L` has already passed —
  catches a hung handler). Executor default,
  per-exchange override

<!--
History: an idle timeout + SDK heartbeat replaced the budget for two days in July and was set aside
(complexity, no customer case, and an SDK heartbeat masks a hung handler). Alex's backfill case brought it
back in a different shape: alongside the budget rather than instead of it, opt-in, and with an app-level
progress mode that answers the hung-handler objection. Bonus: a crashed executor that already acked the
single request (takeover gap) is detected in 3×L instead of at the budget.
-->

---

## Cancellation: `499`, and one message does both jobs

- Either side may cancel while the exchange is active; cancellation is **exchange-scoped**
- Sent as a status message: `__stream=s:0` (+ timeout, and liveness interval if on, on the request
  direction), `__stat=499`; the initiator may attach its reason as user properties, the answer carries none
- **The initiating cancel and its confirmation are the same message** — so receiving `Canceled`
  always means the exchange is over, no matter who started it
- Idempotent: re-issue freely; the side that **answered** re-answers a repeated cancel from its
  tombstone. The answer itself is never answered, so the two sides can't loop
- The sender is **`Canceling`** (not terminal) until the answer arrives: it stops producing but keeps
  delivering **in-flight** entries to its app (completing gracefully if its own `last` was already sent and
  the peer's `last` arrives first); the exchange timeout — or, with liveness on, 3×`L` of
  silence — ends it if no answer comes
- The receiver answers and is **`Canceled`** at once — the sender's entries all precede its `Canceled`
  on the same topic, so nothing is left to drain
- An executor with **no state** for the exchange — a replacement after a crash — answers the cancel too
  (without running the handler), so a canceling invoker isn't left waiting

Invoker cancels on the command topic (with `$partition`); executor cancels on the response topic.

<!--
The symmetry is the point: one message shape, no separate ack type, no "who cancelled
first" race to resolve. Re-answering from the tombstone is what makes a lost confirmation
recoverable.
-->

---

## Errors: protocol violations and stream failures

A **protocol violation** is a correlation-matched message that breaks the wire contract:

- payload cannot be deserialized to the stream's type, or has an unsupported content type (`415`)
- missing or malformed `__stream` — incl. a non-canonical number, or the timeout on the wrong direction
- another required property missing or invalid — e.g. `__ts` on data or control, `__stat` on a status
- incompatible or missing streaming protocol version (`505`)
- published at **QoS 0**
- **sequencing break** — new data after `last`, or a request `last` at index 0 (an index going back is a
  restarted producer, not a violation — the completeness check turns it into `Incomplete`)

Any of these is **terminal**: recipient returns `s:<index>` + `__stat` (index is diagnostic only),
both sides end the exchange. A message for a terminal exchange is ignored. One for **no** exchange: the
invoker discards it; the executor treats data as the start of an exchange and validates it before
running the handler (a rejected first message never reaches it), rejects an unmatched `last` (`400` at
index 0, `412` above 0), answers a `Canceled`, and discards the rest.

A **stream failure** is a producer ending its own stream with an error: `s:0`, `__stat=500`, plus
ADR 21's `AppErrCode` / `AppErrPayload` for an **application error**, or none for an **execution failure**
(a throwing handler). Terminal, not answered; entries sent before it still arrive first, then the
consumer's stream ends with the error. `__apErr` is never set. Errors about one item that don't end the
stream stay ordinary entries. Success is implicit — no status means accepted. The SDK sends `last` only when
the app's stream completes normally (after its cleanup), and `Failed` if completing it throws — e.g. an OPC UA
backfill completes only after every node's continuation chain has finished. A producer never sends `Failed`
after its own `last`; one that arrives after a closed stream (a replacement executor that didn't know) ends
the exchange but leaves the stream's normal end in place.

<!--
This reopens application errors, removed in review 2 for lack of a requirement. The streaming-responses
scenario paper now requires failures to surface as stream errors. It keeps the review's constraints:
terminal (no per-entry linkage), no __apErr, ADR 21 headers, payload modeling still allowed.
-->

---

## Flow control: paced producer, bounded consumer

- **Producer pacing** — the SDK takes the next entry from the app only after the broker accepted
  the previous one (QoS 1 PUBACK). Not accepted before the exchange timeout → the exchange times out;
  rejected by the broker → best-effort `Failed`. Either way the producer sees the error
- **Publishing order** — data, `last`, `alive`, and a side's own statuses go to the MQTT client in one
  sequence; `c:N` counts only entries already handed over. Otherwise a timer's `alive` or a `Canceled`
  could overtake an entry in flight: a false `Incomplete`, or a status that arrives before data it follows
- **Bounded consumer buffer** — received entries wait until the app takes them; configurable limit,
  finite default. Auto-ack happens on receipt into the buffer, **not** when the app takes the entry
- **Overflow** — an entry arriving at a full buffer ends the exchange: `s:<index>` + `__stat=429`
  to the producer. Terminal, not answered; the consumer's app gets the buffered entries, then the error
- **Consumer-set pace** — broker pacing doesn't slow a producer to the consumer: a fast producer and a
  slow consumer end in `Overflow`. To avoid that, use **batch pull**: the invoker asks for the next
  batch on the request stream, which stays open until the last batch; the executor answers with up to
  that many entries. An integration picks single request (simple, can overflow) or batch pull (paced);
  an SDK shortcut may run batch pull for the caller
- The backlog between them waits at the broker, bounded by message expiry and the subscriber queue limit

<!--
Why not hold acks to slow the producer? MQTT acks go out in order across the whole connection, so holding
one back for a slow stream stalls every other stream and subscription on that client — and once Receive
Maximum is reached, the broker stops delivering anything. That answers the open "beyond receive maximum"
question: acks are not a pacing mechanism. Pacing by broker acceptance and retrying until the timeout is
what the scenario paper's AK7R6 comment asked for.
-->
---

## Completeness check: required for complete delivery

- **Default:** entries surface as they arrive; `last` completes the stream even if an entry was lost
  or another producer took over — the app can see index and timestamp and decide
- **Required:** a command whose result is treated as the complete set (e.g. a backfill) declares
  **complete delivery** in its definition → checked on both sides, every exchange, shortcut included;
  can't be turned off for a call. Other commands may opt in per consumer (checks only that consumer's
  received stream; multi-request end-to-end completeness requires both sides)
- **Check:** the consumer expects indexes `0, 1, 2…`
  from **one** producer (node ID in the HLC timestamp of the first message, even an `alive` — stale
  QoS 1 redelivered `alive`s are filtered by timestamp), and
  `c:N:last` right after entry `N−1`, from that same producer
- Any mismatch — lost entry at the start, middle, or **tail**, index going back, new node ID → the
  consumer sends **`Incomplete`** (`s:<index>` + `__stat=412`), terminal and not answered; its app gets
  the good entries, then an incomplete-stream error, and the producer's app gets it from the peer
- Why the SDK, not the app: `last` is never surfaced, so only the SDK can see a missing tail — and the
  single-request shortcut hides index and timestamp entirely
- Proves receipt of what was emitted — not that the producer read everything, nor exactly-once

<!--
Default stays permissive because takeover is legitimate for some uses (July 21/28 reviews). A complete-delivery
command can't skip the check (Alex's follow-up). Declared on the command, not flagged on the wire: the `last`
rule applies to every stream, so the executor needs no per-exchange signal. The executor-side check rejects a
takeover (first request index > 0) before the handler runs.
-->
---

## Disconnection and recovery

- Inherits session-client semantics: **if the session survives**, queued publishes flush and
  unacknowledged inbound messages redeliver (QoS 1, de-duplicated). If the session is lost, that
  side's stream state is gone and the peer falls back to its timeout
- A queued message keeps only its **remaining** expiry — it may lapse before reconnection.
  That entry is lost; entries are self-contained, so this is tolerated
- **Executor crash: routing survives, the work doesn't** — shared subscription hands the remaining
  request messages to another executor, which recovers the exchange's context from the correlation, the
  stream metadata every message carries, and the remaining budget. Requests the crashed executor already acknowledged
  are not redelivered (if that included `last`, the replacement gets nothing at first and answers a
  repeated `last` heartbeat with `Incomplete` `412`, or the invoker times out), and
  handler state or downstream sessions (e.g. OPC UA continuation points) are lost. A replacement knows
  it is one (first request index > 0) and should fail if it can't continue
- A replacement executor restarts response indexes at **0** — hence de-dup on index **and** HLC
  timestamp: a redelivery repeats both, a restart reuses an index with a **new** timestamp (its node ID
  differs, which also shows the app the producer changed)
- **Invoker crash is not survivable** — its response topic is unique to it, there is no load balancing
- **Keep the executor count stable during long exchanges** — an executor joining or leaving the
  group can move in-flight exchanges, even off a healthy
  executor (behaves like a takeover; with liveness on, ends the exchange within `L`). The completeness check
  turns it into a clean `Incomplete`
- `no matching subscribers` PUBACK → surfaced as **`NoAvailableStreamingExecutor`**, exchange ends —
  on the first request or any later one; the executor does the same on the response topic
  (**`NoAvailableStreamingInvoker`**: the invoker's session is gone) instead of producing for no one
  (broker-specific assumption, guarded by end-to-end tests)

<!--
Three accepted limitations on this slide: no invoker recovery, a stable executor count during long
exchanges, and reliance on broker behaviour for no-matching-subscribers and `$partition` affinity. All
should be explicitly acknowledged in discussion rather than discovered later.
-->

---

## What it looks like to a user (.NET sketch)

```csharp
// Invoker: supply the request stream, get back the response stream + exchange handle.
var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
    requests,                       // IAsyncEnumerable<StreamingExtendedRequest<TReq>>
    exchangeTimeout: TimeSpan.FromHours(2),
    livenessInterval: TimeSpan.FromSeconds(10));   // optional: dead executor detected within ~30 s

await foreach (var r in responses.Entries) { /* r.Payload, r.Metadata.Index, .Timestamp */ }
await exchange.Completion;          // faults or cancels on any non-graceful terminal

// Executor: request stream in, response stream out.
executor.OnStreamingCommandReceived = (requests, requestMeta, exchange) => responses;
executor.AutomaticallyAcknowledgeRequests = true;   // false -> ack each entry yourself
executor.DefaultLivenessMode = LivenessMode.ReportedProgress;   // handler calls exchange.ReportProgress()
invoker.StreamBufferLimit = 1000;                    // full buffer ends the exchange with Overflow
```

Illustrative only — Rust and Go will expose the equivalent shapes idiomatically.

<!--
Keep this brief; the API is the least expensive part to change. The one durable point is
that both roles are symmetric: supply one sequence, iterate the other, one handle for
lifecycle.
-->

---

## Where we are and what I need

**Status:** ADR drafted and reviewed in depth by a small group; wire shape, completion, routing, and
cancellation stabilised. Protocol version starts at **1.0**, independent of unary RPC.

Decisions I want from this room:

1. **Separate pattern** — agreed, or push to fold into unary RPC?
2. **`__stream` shape** — sign off, or last objections to the tagged-form grammar?
3. **Accepted limitations** — no invoker recovery, no ordering guarantee, no in-pattern chunking, a stable
   executor count during long exchanges
   (ADR 34)
4. **Application errors** — reopened: a terminal `Failed` status with ADR 21 headers, now that the
   streaming-responses scenarios require failures to surface as stream errors
5. **Timeout model** — total exchange budget, plus opt-in liveness (heartbeats, 3× window,
   `Unresponsive` `408`) so long exchanges still detect a dead peer quickly
6. **Flow control** — producer paced by broker acceptance, bounded consumer buffer with `Overflow`
   (`429`), consumer-set pace via the request stream; no credit signal

<!--
Land the plane here, then open the floor. If the room only settles items 1 and 2 today,
that is enough to start implementation.
-->

---

<!-- _class: divider -->

# Appendix

Backup slides for discussion

---

## Anticipated questions (1/2)

**"Why not guarantee ordering?"** Any entry can be lost to expiry; guaranteeing order needs gap
detection plus retransmission — a much larger protocol. We surface index + timestamp so the app decides.

**"Why no response cache like unary RPC?"** A response stream may be unbounded; replaying it is not
feasible. This is a core reason the patterns are separate.

**"What if two executors both take the exchange?"** They cannot — `$partition` pins every
command-topic packet of an exchange to one executor in the shared-subscription group.

**"Can the request stream be empty?"** Yes, as in gRPC. A gRPC call is opened by its request headers, not by a
message, and each stream carries zero or more messages ([gRPC over HTTP/2](https://github.com/grpc/grpc/blob/master/doc/PROTOCOL-HTTP2.md#outline));
a client can stream nothing and simply close its side.

**"Why does the timeout only travel one way?"** The invoker owns the budget. The executor derives its
own from the first request it sees, so a replacement executor gets the true remaining time.

---

## Anticipated questions (2/2)

**"Why is manual ack executor-only?"** Manual ack exists so an unprocessed entry is redelivered after
a crash. The invoker cannot resume a response stream after a crash, so it would buy nothing.

**"Does `last` mean the exchange is over?"** No — it closes **one** stream. Control still flows; the
exchange ends only when both close, or on cancel / failure / overflow / incomplete / timeout / protocol violation / unreachable peer.

**"What if the peer never sends `last`?"** With liveness on, its silence ends the exchange within 3×`L`;
otherwise the exchange timeout is the backstop. Each side terminates locally without needing the peer.

**"Don't two timers clash?"** Not when they have separate jobs: the budget limits how long the exchange
may run, liveness limits how long failure goes unnoticed. Whichever fires first ends the exchange and
says which one it was.

**"Why not slow the producer by holding acks?"** MQTT acks go out in order per connection, so holding
one for a slow stream stalls every other stream on that client. Acks are not a pacing mechanism.

---

## Rejected alternatives — quick reference

| Alternative | Why not |
| --- | --- |
| Executor decides per-invocation whether to stream | Forces the streaming API on every caller; awkward for the 1:1 case |
| Same protocol as unary RPC | Unrepresentable states, optional-handler problem, cache mismatch |
| Idle timeout kept alive by SDK heartbeats, **instead of** a budget | No cap on duration, and an SDK heartbeat masks a hung handler — liveness keeps the budget and adds a progress mode |
| Account for broker-side time so both sides expire together | Extra metadata for an uncommon case |
| gRPC-style "time from final request to final response" | Assumes a live connection; blind to a crashed peer |
| First message's expiry interval = exchange timeout | Misuses message expiry; risks long broker retention |
| Send a terminal status when the budget expires | Needs its own delivery budget; may arrive after the peer is already terminal (a liveness timeout *is* announced) |

---

## Further reading

- **ADR:** `doc/dev/adr/0025-rpc-streaming.md` — normative, includes the full `__stream` grammar
  and the illustrative .NET API
- **Diagrams:** `doc/dev/adr/0025-rpc-streaming-lifecycle-diagrams.md` — 10 rendered Mermaid diagrams
  (shared lifecycle, establishment, full duplex, timeout, both cancellation directions, protocol
  error, stream failure, packet classification, `__stream` anatomy)
- **Related ADRs:** 0006 decoupled caching · 0007 HLC timestamp · 0008 protocol split ·
  0009 protocol error structure · 0016 response topic pattern
- **Reference docs:** `doc/reference/command-timeouts.md` · `doc/reference/shared-subscriptions.md` ·
  `doc/reference/session-client.md`

<!--
If discussion goes deep on a diagram, switch to the lifecycle diagrams file in VS Code
preview rather than trying to describe it from the deck.
-->
