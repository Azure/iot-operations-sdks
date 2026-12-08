# ADR 25: RPC Streaming

## Context

Users have expressed a desire to allow more than one request and/or more than one response per RPC invocation.

## Requirements

The key words "MUST", "MUST NOT", "SHOULD", and "MAY" in this document are to be interpreted as described in [RFC 2119](https://www.rfc-editor.org/rfc/rfc2119) and [RFC 8174](https://www.rfc-editor.org/rfc/rfc8174) when, and only when, they appear in all capitals.

 - A single command invocation MUST support an arbitrary number of command requests and responses.
   - A producer MUST be able to send its first request or response without knowing the total number of entries in advance.
   - A stream MAY contain exactly one entry.
   - A request stream MUST contain at least one entry, since the first request establishes the exchange. A response stream MAY contain none: an executor that has nothing to return — for example a history read over a range with no data — sends only `last` at index `0`, and the exchange completes normally with an empty result.
 - All entries in a given stream MUST be deserializable as the same type by the consumer; the payload shape MUST NOT change mid-stream.
 - When exposed to the user, each request and response MUST include the index of its position within the stream.
 - The protocol MUST support multiple independent streaming commands simultaneously.
 - How long an exchange may run and how quickly a dead or unresponsive peer is detected MUST be configurable separately, so a long-running exchange does not delay failure detection (see [liveness](#liveness)).
 - A command MUST be able to declare **complete delivery**, for an operation whose result the caller treats as the complete set — for example a historian backfill. For such a command the SDK MUST apply [strict completeness](#strict-completeness) to every exchange, on both sides, and MUST NOT allow it to be turned off for a call. Other commands MAY remain permissive, which is the default.
 - The SDK MUST NOT buffer stream entries without bound on either side: a producer is paced by the broker, and a consumer's buffer is limited (see [flow control](#flow-control)).
 - The invoker and the executor MUST each be able to cancel the exchange — both streams together — at any time.
 - The invoker and the executor MUST be able to send their requests and responses at arbitrary times relative to one another, except that the invoker MUST initiate the streaming invocation with a request.
   - For instance, the executor MAY send a response as soon as it receives a request, or it MAY wait until the request stream ends before sending its first response.
   - Likewise, the invoker MAY send a request in reaction to a received response.
 - The invoker and the executor MUST each be able to end their own stream gracefully at any time.
   - A side that does not know in advance whether an entry will be its last MUST still be able to end its stream afterward without sending another full entry.
 - If an executor crashes for any reason, the exchange's later request messages MUST reach another executor in the group — or the same executor after it restarts — rather than being stranded.
   - This is routing only: a message the crashed executor had already received reaches a replacement only if the broker redelivers it, the crashed handler's state is not recovered, and a command that declares complete delivery rejects the takeover (see [disconnection and recovery](#disconnection-and-recovery)).

## Non-requirements

 - Chunking a single large payload across multiple stream messages
   - Any stream message may be lost (message expiry or other circumstances). This pattern surfaces entries as they arrive and does not verify that a stream was received in full, so it does not by itself reassemble a split payload.
   - This is a scope boundary, not an impossibility: because every entry carries its index, the consumer can detect a gap and fail the whole transfer so the application re-requests it (see [strict completeness](#strict-completeness)). Chunking is specified separately in [ADR 34](./0034-large-message-chunking.md), following the options compared in [ADR 33](./0033-large-message-chunking-options.md).
 - Delivering streamed requests/responses in their **intended** order.
   - Any stream message may be lost, so entries are surfaced in the order received; reconstructing the intended order is left to the application.
 - A built-in signal from consumer to producer that sets the producer's pace (credit-based flow control).
   - A consumer that needs to set the pace can do so with the request stream, asking for entries in batches (see [flow control](#flow-control)).
 - Resuming an exchange after the **invoker** crashes or loses its session.
   - The invoker's response topic is unique to it (no load-balancing), so in-flight responses cannot be re-routed.
 - Carrying the application's own timestamps or ordering in protocol metadata.
   - The HLC timestamp on each entry records when the producer sent it, for de-duplication and restart detection. It is not the time the payload's data was measured or recorded, and entries need not be in data-time order — a historian may read forward or backward, and records from several sources are interleaved. Measurement time, source identity, and quality belong in the payload.
 - Exactly-once processing, or a durable position to resume an interrupted stream from.
   - A stream that completes normally proves only that the consumer received what the producer emitted in that exchange. It does not prove the producer emitted everything the application intended, and retrying an interrupted exchange can deliver the same records again. The index and HLC timestamp identify an entry within one exchange and are not a resume cursor across exchanges; an application that needs exactly-once results de-duplicates or resumes using keys in its own data.

## State of the art

gRPC supports these patterns for RPC:
- [Unary RPC](https://grpc.io/docs/what-is-grpc/core-concepts/#unary-rpc) (1 request message, 1 response message)
- [Server streaming RPC](https://grpc.io/docs/what-is-grpc/core-concepts/#server-streaming-rpc) (1 request message, many response messages)
- [Client streaming RPC](https://grpc.io/docs/what-is-grpc/core-concepts/#client-streaming-rpc) (many request messages, one response message)
- [Bi-directional streaming RPC](https://grpc.io/docs/what-is-grpc/core-concepts/#bidirectional-streaming-rpc) (many request messages, many response messages. Request and response stream may send concurrently and/or in any order)

[gRPC also allows for either the client or server to cancel an RPC at any time](https://grpc.io/docs/what-is-grpc/core-concepts/#cancelling-an-rpc)

## Decision

### Conceptual model

The model is defined here language-agnostically; the [appendix](#illustrative-net-api) gives a concrete C# sketch.

While RPC streaming shares a lot with normal RPC, we define a new communication pattern with two roles — a **streaming command invoker** and a **streaming command executor** — analogous to the existing command invoker and executor.

#### Stream entries and metadata scopes

Each entry in a request or response stream pairs a user **payload** with **metadata**. That metadata combines two scopes:

- **Message metadata** is scoped to the individual stream entry it travels with.
- **Stream metadata** applies to a whole stream. The request and response streams carry **different** stream metadata, so this scope is **asymmetric** across directions. It holds only values the SDK derives from the messages' topic and MQTT properties — for the request stream, the correlation, the invoker's client id, the topic tokens, and the partition; for both streams, the content type and payload format indicator of the entries — and never application-defined properties, which are message metadata. Every message carries what these values come from (content type and payload format indicator on every data message), so stream metadata survives first-message loss and is read once.

#### Core abstractions

Each side both produces and consumes a stream — the invoker produces requests and consumes responses, the executor does the reverse — and the two together form one **exchange**, the unit of cancellation and timeout.

The streams themselves surface as plain async sequences — you **supply** the one you produce and **iterate** the one you consume — so producing and consuming take different shapes. Completion, cancellation, and timeout are **exchange-scoped** — one per invocation, not per direction — so a single cancel or timeout covers the whole exchange rather than either individual stream (see [cancellation](#cancellation-support) and [timeout](#timeout-support)).

#### Exchange completion

Each producer ends its own stream with a **`last`** signal. `last` asserts that the producer **finished its stream successfully**: it has produced everything it set out to produce, and any work that result depends on — including cleanup — has succeeded. A producer that cannot make that claim ends its stream with a [`Failed` status](#stream-failure) instead, never with `last`.

An exchange is **gracefully complete** only when *both* of its streams have closed: the invoker has sent its `last` request **and** received the `last` response, and symmetrically the executor has received the `last` request **and** sent the `last` response. Closing one stream (via `last`) does **not** end the exchange — a side that finishes its own stream early stays active until the other stream closes too, or until the [exchange timeout](#exchange-level-timeout) fires. Any other terminal — cancellation or timeout — ends the whole exchange immediately. Requiring both streams to close is the shared definition of completion used by [timeout](#timeout-support) and [cancellation](#cancellation-support).

#### Invoker behavior

The invoker supplies the outbound **request stream**; it must contain at least one entry. The invocation establishes the exchange; it does **not** represent completion of the request stream. The invoker activates response reception, sends the mandatory first request, and then returns the inbound **response stream** — without waiting for the second request or for the request stream to end. The common case is a single request answered by a stream of responses; an SDK may offer a shortcut for it that takes that one request and returns the response payloads as a plain async sequence. Such a shortcut may also take a batch size and run [batch pull](#flow-control) itself, keeping the request stream open and asking for the next batch as the caller consumes the previous one. Because a shortcut hides each entry's index and timestamp, its caller cannot detect a lost entry or a producer change itself; a shortcut MUST support [strict completeness](#strict-completeness), and MUST apply it whenever the command declares complete delivery.

An empty request stream or setup error fails the invocation before an exchange is returned. Any later request-sending error — including the supplied request stream throwing — terminates the local exchange, stops request publication, and triggers a best-effort [`Failed` status](#stream-failure); it is surfaced through the exchange's completion signal and, while still open, the response stream.

#### Executor behavior

The streaming command executor receives the inbound **request stream** and that request stream's metadata, returns the outbound **response stream**, and can cancel or observe the exchange's completion and timeout.

An executor may limit how many exchanges it runs at once. A message that would begin an exchange beyond that limit is answered with a `Busy` (`503`) status instead of invoking the handler, and the executor keeps that exchange's [tombstone](#exchange-lifetime) like any other answered message, so the exchange's later messages are ignored rather than beginning it again. The invoker reports `Busy` as `NoAvailableStreamingExecutor`. Because the broker routes all of an invoker's exchanges to the same member of a shared-subscription group (see the [partition affinity assumption](#partition-affinity-broker-assumption)), an invoker that retries at once is likely to reach the same busy executor, so it should back off first.

### MQTT layer protocol

#### Streaming user property

To convey streaming context, each message carries a `__stream` MQTT user property with the value:

```txt
<property_value> ::= <stream_entity_metadata> | <stream_control_metadata> | <stream_status_metadata>
<stream_entity_metadata>  ::= "d" ":" <message_index> [ ":" <timeout_length> [ ":" <liveness_interval> ] ]
<stream_control_metadata> ::= "c" ":" <message_index> ":" <control_command_word> [ ":" <timeout_length> [ ":" <liveness_interval> ] ]
<stream_status_metadata>  ::= "s" ":" <message_index> [ ":" <timeout_length> [ ":" <liveness_interval> ] ]
<message_index> ::= <uint>
<timeout_length> ::= <uint>
<liveness_interval> ::= <uint>
<control_command_word> ::= "last" | "alive"
```

**Table 1. `__stream` value fields.** The value takes one of three mutually exclusive forms distinguished by a leading tag — a **data** form (`d:…`) for stream entries, a **control** form (`c:…`) for stream control, and a **status** form (`s:…`) for reporting an outcome (an error about a received message, or an outcome for the whole exchange such as a failure of the sender's own stream, a liveness timeout, or cancellation). Because the form is tagged, a message only ever carries the fields that apply to it; there are no fields to ignore.

| Field | Type | Meaning |
| ---- | ---- | ---- |
| `message_index` | uint | **data**: position of this entry within the producer's stream; each data message takes the next index. **control**: the number of entries the producer has sent so far — `c:N:…` means entries `0` to `N−1` have been sent; a control message takes no index. **status**: for a status about a **received** message — a protocol violation (`400`, `415`, `505`), `Overflow` (`429`), or `Incomplete` (`412`) — that message's `message_index` (the peer's counter, not the producer's); `0` when the message had no readable `__stream` to take it from. For a status about the **whole exchange** — `Canceled` (`499`), `Failed` (`500`), `Unresponsive` (`408`), or `Busy` (`503`) — always `0`, and the receiver ignores it. |
| `control_command_word` | `last`, `alive` | **control** form only — `last` is the standalone final message that closes the producer's stream; `alive` is a [liveness](#liveness) heartbeat that changes nothing in the stream. Neither carries a payload or application-provided user properties. |
| `timeout_length` | uint | The invoker's current timeout counter (exchange time remaining), in seconds, rounded up so it is never `0`; **request-direction only** (invoker → executor), omitted on response-direction messages. |
| `liveness_interval` | uint | The invoker's [liveness](#liveness) interval for the exchange, in seconds; **request-direction only**, after `timeout_length`, and present only when liveness is enabled. |

Examples:

- ```d:0:10``` — a request-direction data message at stream index `0`; the invoker's remaining exchange timeout is 10 seconds.
- ```c:4:last:6``` — the request stream's final (`last`) message after entries `0` to `3`; the invoker's remaining exchange timeout has dropped to 6 seconds (the field is a live countdown).
- ```d:0:7200:10``` / ```c:1:alive:7189:10``` — with liveness enabled: the first request of a 2-hour exchange with a 10-second liveness interval, then a request-direction heartbeat sent after 10 seconds without other request-direction traffic.
- ```s:1:10``` — a request-direction status about the received response at index `1`; its `__stat` carries the error code: `400`, `415`, or `505` for a protocol violation, `429` when it did not fit in the sender's buffer, `412` when it failed the sender's strict completeness check.
- ```s:0:10``` — a request-direction status about the whole exchange: `__stat` `499` (`Canceled`), `500` (`Failed`) when the sender's own stream failed, or `408` (`Unresponsive`); the index has no meaning.
- ```d:0``` / ```c:7:last``` / ```c:7:alive``` / ```s:3``` — the response-direction counterparts (executor → invoker); identical forms except `timeout_length` and `liveness_interval` are omitted.

Every MQTT PUBLISH belonging to a streaming exchange must include `__stream` in exactly one of these three forms: data messages use the `d` form, control messages use the `c` form (`c:…:last` or `c:…:alive`), and status messages use the `s` form. Whatever its form, every request-direction message carries `timeout_length`, followed by `liveness_interval` when liveness is enabled; no response-direction message carries either. Each `<uint>` is written in decimal, with no sign, spaces, or leading zeros (`0` itself excepted), and is at most `4294967295` (32 bits); a producer whose stream would need a larger index ends it with a [`Failed` status](#stream-failure). A status message carries no stream entry; its `__stat` property carries the outcome — an error about a received message (including `429` `Overflow` and `412` `Incomplete`), `500` (`Failed`) when the sender's own stream failed, `408` (`Unresponsive`) when the sender stopped hearing from the peer, `503` (`Busy`) when an executor refuses a new exchange, or `499` (`Canceled`) for the whole exchange (see [status codes](#status-codes)).

[see cancellation support](#cancellation-support) and [timeout support](#timeout-support) for how these fields are used.

#### Topics and routing

A single **correlation GUID** identifies the whole exchange; every message of both streams carries it. The exchange uses **two MQTT topics** — the **request topic** (invoker → executor) and the **response topic** (executor → invoker) — and each carries that direction's data, control, and status messages together.

The executor subscribes to the **command topic** with a **shared subscription** (so that, with multiple executors, only one handles each exchange), with the same topic pre/suffixing and custom-topic-token support as vanilla RPC. The **response topic** is `clients/{invoker client id}/...` (prefixed like vanilla RPC), unique to the invoker and not shared; the invoker subscribes to it before publishing. Every request-direction message the invoker publishes — data, control, or status — carries the response topic (so the executor knows where to reply) and a `$partition` user property set to the invoker's client id.

Because the command topic is a shared subscription, **every** command-topic packet for an exchange — data, control, or status, including a `Canceled` that answers the executor's cancellation — must carry that same `$partition`, so the broker routes them all to the same executor while the executor group's membership is stable (see the [partition affinity assumption](#partition-affinity-broker-assumption)); otherwise a packet could reach a different executor that holds no state for the correlation and be silently dropped. Response-topic packets need only the correlation data, since that topic is already unique to the invoker.

#### Message properties

A streaming message carries the MQTT properties of vanilla RPC ([message metadata](../../reference/message-metadata.md)) — a request-direction message those of a request, a response-direction message those of a response — with these differences:

- **Every message** carries `__stream`, a positive message expiry in both directions — set by the sender and not checked by the receiver (see [message level timeout](#message-level-timeout)) — and `__protVer` with the streaming protocol version (see [protocol versioning](#protocol-versioning)); a missing version is answered with `505`, not taken as `0.1`.
- **Data and control messages** must carry `__ts`: the HLC timestamp is part of the de-dup key, and its node ID identifies the producer.
- **Every request-direction message** — data, control, or status — carries the response topic and `$partition` (see [topics and routing](#topics-and-routing)).
- **Only data messages** carry a payload, content type, and payload format indicator. A status message carries `__stat` with a code from [status codes](#status-codes), and never `__apErr`.
- **Application user properties** appear only on data messages, as the entry's message metadata, and on an initiating `Canceled` and its re-issues, as the reason for the cancellation.
- A missing or invalid property is a [protocol violation](#error-handling), answered as in vanilla RPC's [command errors](../../reference/command-errors.md) (`400`, `415`, or `505`). The exception is a message with unusable correlation data, or one that begins an exchange without a response topic: it can be neither tied to an exchange nor answered, so it is acknowledged and discarded.

#### Exchange lifetime

Because closing one stream does not end the exchange (see [exchange completion](#exchange-completion)), each endpoint keeps its per-correlation state active until the exchange is terminal, so control still flows after a `last`. A side that is [canceling](#sending-a-cancellation) is not yet terminal. Once a side is terminal, every further message for that correlation — data, control, or status, well-formed or not — is acknowledged and ignored, and none is answered with a status; the only reply is a re-sent `Canceled` for a re-issued cancellation (see [receiving a cancellation](#receiving-a-cancellation)). The per-correlation state is kept as a **tombstone** so late or duplicate packets remain routable and are not treated as a new stream; it is retained for about **twice the exchange timeout**. No message's expiry exceeds the exchange timeout (see [message level timeout](#message-level-timeout)), so this outlasts any packet that could still arrive, with margin for late delivery by the broker. The one exception is an `alive`, whose expiry is the [liveness](#liveness) interval and may be longer; a late `alive` is harmless, since one that finds no state is discarded and never starts an exchange (see [unknown correlation](#exchange-lifetime)).

**Unknown correlation.** A message whose correlation matches no state — neither an active exchange nor a tombstone — is handled by its kind. The invoker never takes over an exchange, so it acknowledges and discards every such message. The executor:

- **Data entry** — begins an exchange: a new one at index `0`, or a [takeover](#disconnection-and-recovery) when its index is above `0`. A message whose `__stream` is present but cannot be parsed is treated the same way. The executor validates it before invoking the handler: if it is a [protocol violation](#error-handling), or a takeover under [strict completeness](#strict-completeness), the executor sends the error status, keeps a tombstone so the exchange's later messages do not begin it again, and never invokes the handler.
- **`last`** — never begins an exchange. At index `0` it is a [protocol violation](#error-handling) (`400`); above `0` every request entry went to an earlier executor so none remains for this one, and the executor answers with `Incomplete` (`412`), keeps a tombstone so repeated `last` heartbeats do not re-trigger it, and never invokes the handler.
- **`Canceled`** — answered as described in [receiving a cancellation](#receiving-a-cancellation), without invoking the handler.
- **`alive` or any other status** — acknowledged and discarded: there is no exchange for it to affect.

A message with no usable correlation data or response topic can be neither tied to an exchange nor answered, so it is acknowledged and discarded.

#### Producing and consuming

A side **consumes** one stream and **produces** the other. The consuming and producing rules below are identical for both roles; two further rules apply to the **executor** only.

**Consuming a stream:**

- **De-duplication.** A consumer de-dups received data messages (QoS 1 may re-deliver) by correlationId + index + timestamp, before applying any other rule — the index distinguishes duplicates within a stream, while the per-entry HLC timestamp separates a genuine redelivery (same index *and* timestamp) from a producer that restarted and reused an index with a new timestamp (see [disconnection and recovery](#disconnection-and-recovery)). Every HLC timestamp includes its clock's node ID, so two different producers never produce the same timestamp. The consumer need not remember every entry it has received. One clock's timestamps strictly increase — the counter orders values within the same millisecond, and the clock never moves back even if the wall clock does. A producer takes each entry's timestamp as it sends that entry and sends a stream's entries one at a time (see [producer pacing](#flow-control)), so on one subscriber's session its entries arrive in timestamp order, and any entry no later than the latest one already received with the same node ID (comparing milliseconds and then counter; timestamps with different node IDs are never compared) is a redelivery. On an executor [takeover](#disconnection-and-recovery) (first received entry above index `0`), an entry the crashed executor held unacknowledged may be reclaimed once its session ends and arrive *after* later entries, with a timestamp below the first one (`firstTs`) this executor received from that node ID; for `ts < firstTs`, the executor therefore compares against a separate high-water mark of reclaimed pre-takeover entries rather than `latestTs`. This requires that no two clock instances share a node ID — for example, a random node ID per clock — so a producer that restarts gets a new node ID even if its wall clock is now behind. Per stream, the consumer keeps only these constant-size watermarks for each node ID it has heard from — one, or a few after takeovers — however long the stream runs. It keeps them with the exchange's state, tombstone included, rather than clearing them when the stream finishes: a late redelivery treated as new would be unsafe for non-idempotent commands.
- **Stream entry acknowledgement.** Acknowledging an entry is a **stream-level** signal that the consumer is done with it; the framework maps it to the underlying transport acknowledgement, which the consumer never handles directly. By default an entry is acknowledged as soon as the SDK receives it into the consumer's buffer (see [flow control](#flow-control)). **Manual** acknowledgement — holding the ack until processing finishes, so an unacknowledged entry is redelivered rather than lost if the consumer crashes first — is available only to the **executor** (request consumption); the invoker cannot resume a response stream after a crash, so it always auto-acknowledges.
  - **Cost of holding an ack.** The session client sends acknowledgements in the order messages arrived on the connection (see [ack ordering](../../reference/session-client.md#ack-ordering)), so an entry held unacknowledged also holds back the acknowledgement of every later message on that client — other exchanges and subscriptions included. Once the client's Receive Maximum of unacknowledged messages is reached, the broker delivers nothing more to it, not even this exchange's later entries, `last`, or `Canceled`. A handler using manual acknowledgement therefore acknowledges each entry as soon as it has processed it, and never waits for a later entry before acknowledging an earlier one.
  - **End of the exchange.** When the exchange ends, for any reason, the SDK acknowledges every entry the handler has not, so a finished exchange never holds up the connection. Only a crash or a lost connection leaves entries unacknowledged, which is what lets them be redelivered.
  - **Redelivery.** An entry the broker redelivers after a reconnect is a duplicate of one the consumer already has, so it is not surfaced again, and it is acknowledged along with its original. Because the session client abandons acknowledgements queued before a disconnect, a redelivery whose original was already acknowledged is acknowledged at once; otherwise its acknowledgement waits for the handler's.
- **`last` receipt.** On a `last` control message (`c:…:last`), the consumer notifies the user that the stream has ended; it is **not** surfaced as a stream entry ([why `last` is its own message](#last-message-being-its-own-message)). Because a producer's outbound order is guaranteed, receiving further **new** data for that stream after its `last` — data that isn't a de-duplicated redelivery or, on a takeover executor, a reclaimed pre-takeover entry (`ts < firstTs`), which is acknowledged and ignored — is a protocol violation. A repeated `last` for a stream that has already closed is ignored.

**Producing a stream:** every data message carries the same correlation data, the appropriate [`__stream` metadata](#streaming-user-property), the serialized user payload, and the entry's message metadata as user properties, at QoS 1. Every data message, `last`, and `alive` also carries the producer's HLC timestamp (`__ts`), whose node ID identifies the producer. The producer ends its stream with a standalone `last` message on the same topic and correlation, once it has [finished successfully](#exchange-completion). Which topic each side uses, and the `$partition` requirement on the command topic, are covered in [topics and routing](#topics-and-routing) above.

**Publishing order.** MQTT delivers one client's messages on a topic in the order the client publishes them, and several rules rely on that order: new data after `last` is a violation, `c:N` counts the entries sent before it, and a status arrives after every entry its sender produced. A side therefore hands every message on the topic it produces on — data, `last`, `alive`, and its own statuses — to its MQTT client in a single sequence, in the order it decides them, and the count in `c:N` covers only entries already handed over. Only data entries wait for the previous message's PUBACK (see [producer pacing](#flow-control)); a control or status message goes out as soon as everything before it has been handed over.

**Executor-only rules:**

- A `last` at index `0` in the request stream is a [protocol violation](#error-handling) (a request stream must have at least one entry): the executor returns the error status and the exchange ends. On an active exchange, a `last` at a higher index closes the request stream even if earlier entries went to an executor that crashed; for an [unknown correlation](#exchange-lifetime) it carries no entries at all and is rejected with `Incomplete` (`412`) (see [disconnection and recovery](#disconnection-and-recovery)). A response `last` at index `0` is valid: it is an empty response stream.
- Unlike vanilla RPC, the executor keeps **no replay cache**: streams may grow without bound, so replaying a response stream isn't feasible.

#### Flow control

Each side bounds what it holds in memory; entries the consumer has not yet received wait at the broker, bounded by their [message expiry](#message-level-timeout) and the broker's per-subscriber queue limit. The rules are the same for both directions.

- **Producer pacing.** The SDK takes the next entry from the application's stream only after the broker has accepted the previous message (its QoS 1 PUBACK), so a producer never runs ahead of the broker. If the connection drops, the SDK keeps retrying the pending message; if the broker hasn't accepted it when the [exchange timeout](#exchange-level-timeout) fires, the exchange times out and the producer sees the timeout. A message the broker rejects (a failure reason code in its PUBACK) ends the exchange with a best-effort [`Failed` status](#stream-failure); `no matching subscribers`, which is not a failure code, is handled separately (see [disconnection and recovery](#disconnection-and-recovery)). In both cases the error reaches the producer through the exchange's completion signal.
- **Bounded consumer buffer.** Received entries wait in a buffer until the application takes them. The buffer's limit is configurable, with a finite default. Automatic acknowledgement happens when an entry enters the buffer, not when the application takes it: MQTT acknowledgements go out in order across the whole connection, so holding one back to slow a single stream would stall every other stream and subscription on that client.
- **Overflow.** If a new entry arrives while the buffer is full, the consumer ends the exchange with an **`Overflow` status** (`__stat` `429`, `s:<index>` referencing the entry that did not fit) sent to the producer. Like a protocol violation, it is terminal and not answered. The consumer's application first receives the buffered entries, then the overflow error; the producer's application receives the overflow error from the peer.
- **Consumer-set pace.** Producer pacing keeps a producer from running ahead of the **broker**, not of the consumer: the broker accepts entries as fast as they are published, so a producer faster than its consumer fills the consumer's buffer and the exchange ends with `Overflow`. There is no built-in consumer-to-producer signal. A consumer that may be slower than its producer — for example a caller ingesting a historian backfill — sets the pace with the request stream: the invoker sends a request entry asking for the next batch, and the executor answers with up to that many entries before waiting for the next request. The request stream then stays open for the whole exchange, and the invoker sends its `last` only after the final batch; a batch no larger than the consumer's buffer never overflows. An integration therefore chooses between a single request, which is simplest but can overflow, and batch pull, which is paced end to end; an SDK may offer batch pull through its single-request shortcut (see [invoker behavior](#invoker-behavior)).

#### Strict completeness

By default a consumer surfaces entries as they arrive and a stream that ends with `last` completes normally, even if an entry was lost on the way or a different producer took over mid-stream (see [disconnection and recovery](#disconnection-and-recovery)). **Strict completeness** changes that: a lost entry or a change of producer ends the exchange with an error instead. It applies to the stream a side consumes — the invoker's response stream, the executor's request stream — and is enabled in one of two ways:

- **Required, by declaration.** A command whose result the caller treats as the complete set declares **complete delivery** in its definition, which both the invoker and the executor are built from (for example generated from the same model). For such a command the SDK applies strict completeness to every exchange, on both sides, including exchanges made through the single-request shortcut, and it cannot be turned off for a call. A complete-delivery operation therefore cannot end with what looks like success while data is missing in transport.
- **Optional, per consumer.** Any other command may enable it on the side that wants it. It is off by default, so streams where a gap or a takeover is acceptable stay permissive. Because it checks only the stream that consumer receives, enabling it on the invoker alone for a multi-request command verifies that one executor's response stream arrived intact, not that that executor saw earlier requests if a predecessor crashed before responding; end-to-end completeness across both streams requires both sides (**complete delivery**).

A failed check is reported to the producer with an `Incomplete` status.

With it enabled, the consumer tracks the next index it expects, starting at `0`, and the producer of the stream, identified by the node ID in the HLC timestamp of the **first message it receives on that stream** — a data entry, `alive`, or `last`, whichever comes first. After de-duplication, it checks every message:

- **Data entry** — its index must be the expected one and its producer the same. A higher index means entries were lost (at the start of the stream or in the middle); a lower index or a different node ID means a different or restarted producer.
- **`last`** — its index must be the expected one and its producer the same. `c:N:last` follows entries `0` to `N−1`, so a lower expected index means entries were lost at the end of the stream, which the application could not detect because `last` is not surfaced to it; a different node ID means a different producer ended the stream.
- **`alive`** — its producer must be the same, and if its HLC timestamp is later than every data entry already received from that producer, its index must be the expected one (`c:N:alive` older than an already-accepted entry is a QoS 1 redelivery from before that entry and its stale count is ignored). With [liveness](#liveness) on, this catches a lost entry or a restarted producer while the stream is otherwise quiet, not only when the next entry or `last` arrives. An `alive` that arrives before any entry — for example while an executor is still waiting for its first page — fixes the producer, so a producer that restarts even before sending data is detected.

On a mismatch, the consumer ends the exchange with an **`Incomplete` status** (`__stat` `412`, `s:<index>` referencing the message that failed the check, and an `__stMsg` with the expected index or the change of producer) sent to the producer. Like `Overflow`, it is terminal and not answered. The consumer's application first receives the entries that passed the checks, then an incomplete-stream error, and the exchange's completion signal faults with the same error; the producer stops producing and its application receives the incomplete-stream error from the peer. Entries that arrive afterward are acknowledged and ignored, as for any terminal exchange.

Because MQTT delivers each stream's messages in order, a lost entry is detected when the next message after it arrives — a heartbeat, the next entry, or at the latest `last`. A stream whose remaining messages are all lost ends with the [exchange timeout](#exchange-level-timeout) instead. Strict completeness proves only that the consumer received everything the producer emitted in this exchange (see [non-requirements](#non-requirements)); that the producer emitted everything it should — for example that it read every page of a history read — is the producer's responsibility, expressed by sending `last` only once it has [finished successfully](#stream-failure).

An executor with strict completeness on its request stream rejects a takeover: a replacement that receives an entry at an index above `0` for an [unknown correlation](#exchange-lifetime) sends `Incomplete` and never invokes the handler (a `last` with no preceding entry is rejected the same way even without strict completeness).

### Timeout support

Timeout support avoids either side getting stuck — waiting for a final message that was lost or never sent, or for a peer that has silently stalled (the invoker waiting on responses, or the executor waiting on requests).

#### Approach

The invoker configures an **exchange timeout** — a single total budget for the whole exchange — plus a per-message expiry for request/response data, and optionally a [liveness](#liveness) interval. If the user does not specify an exchange timeout, a configurable default applies; a user-supplied value must be positive and finite and is rounded up to whole seconds. Every exchange therefore has a positive, finite timeout of at least one second.

The exchange timeout bounds **total elapsed time from when the exchange begins**, not inactivity; it caps the whole exchange and is the backstop for one that never reaches [graceful completion](#exchange-completion) — a stream that never closes, a lost final message, or a crashed peer. With liveness enabled, a crashed or unresponsive peer is detected much sooner, so the exchange timeout only needs to cap how long the exchange may run.

##### Exchange level timeout

Each side runs its own countdown from the start of the exchange and does **not** reset it:

- The **invoker** starts its timer when it sends its first request. If it elapses before [graceful completion](#exchange-completion), it reports the timeout to the user and stops sending.
- The **executor** starts its timer on the first request-direction message it receives, set to that message's `timeout_length`; later values don't reset it. If it elapses before [graceful completion](#exchange-completion), it reports the timeout to the user.

Every **request-direction** message (invoker → executor) carries the **current invoker timeout counter value** in the `timeout_length` field of `__stream` (in seconds), repeated on each so the timeout survives loss of earlier messages and lets a different executor recover the exchange mid-stream; response-direction messages (executor → invoker) omit it. Seconds align with the MQTT message expiry interval used for other timeouts, keep the header small for long-running streams, and avoid implying a sub-second precision that isn't meaningful.

An SDK may limit the exchange timeout and the liveness interval to the longest its timers can wait. The .NET SDK limits both to 4,294,967 s (about 49.7 days): it rejects a longer value from its caller, and its executor uses the limit in place of a longer received `timeout_length` or `liveness_interval`.

A local timeout terminates only that side's exchange state; neither side sends a timeout status to the other. The peer reaches its own timeout independently if no further progress occurs. (A [liveness](#liveness) timeout differs: it is announced.)

##### Message level timeout

We will allow users to set the message expiry interval of each data message in a request/response stream manually; if unset, it defaults to the exchange timeout's **current remaining value** at the moment the message is sent. A manually set value is always **capped** at that same current remaining exchange timeout — so a message can never outlive the exchange, and the usable expiry only shrinks as the exchange counts down. `last` and status messages always use that current remaining exchange timeout (`alive` uses the [liveness](#liveness) interval), so they do not expire at the broker before the exchange itself times out. A sender always sets a positive message expiry: it rounds a partial second up and never sends `0` — some MQTT clients use `0` to mean no expiry at all, so the message would never expire — and it sends nothing for an exchange whose timeout has already passed. `timeout_length` is rounded the same way, so a replacement executor never receives `0`. A receiver does not check the expiry: the broker decrements it by the time the message waited and may forward `0` once less than a second remains, which some clients cannot tell apart from a message with no expiry. Because no redelivery can arrive after its message expires, the expiry also bounds how long a consumer must remember what it has received, which the [tombstone](#exchange-lifetime) outlasts (vanilla RPC has the [same requirement](../../reference/command-timeouts.md#input-values)).

##### Liveness

The exchange timeout limits how long an exchange may run; **liveness** limits how long a dead or unresponsive peer goes unnoticed. They are separate settings, so a historian backfill can have a budget of hours and still detect a crashed executor within seconds. Liveness is off unless the invoker enables it.

- **Enabling.** The invoker sets a **liveness interval** `L` (whole seconds, positive) for the exchange. It travels in the `liveness_interval` field of every request-direction message, after `timeout_length`, so a replacement executor learns it from any request-direction message.
- **Heartbeats.** Each side sends a heartbeat on the topic it produces on whenever it has sent nothing on that topic for `L`. Any message counts — data, `last`, status — so a busy stream sends no heartbeats. The heartbeat depends on the side's state, and it keeps sending one until its exchange is terminal, since the peer still needs to know it is listening:
  - **While its stream is open:** an **`alive`** control message (`c:<next index>:alive`, plus `:<timeout>:<L>` on the request direction).
  - **After its own `last`:** a repeat of that `last` (`c:N:last`). The peer ignores a repeated `last` for a stream it already closed, so nothing changes when the original arrived, but a `last` that was lost on the way still reaches the peer and closes the stream. An `alive` here would hide the lost `last` — the peer would keep waiting for it and eventually time out, while this side completed normally.
  - **While [canceling](#sending-a-cancellation):** a re-issued `Canceled`. A peer that missed the original cancels and answers it; a peer that already answered re-answers it, so a lost answer is recovered.

  An `alive` takes no index, carries no payload or application-provided user properties, carries the sender's HLC timestamp, and is never surfaced to the application or cached (under [strict completeness](#strict-completeness), its timestamp distinguishes a fresh heartbeat from a QoS 1 redelivery); its message expiry is `L`. An executor ignores an `alive` for a correlation it holds no state for: it does not start an exchange.
- **Detection.** Each side runs a **liveness timer** of 3×`L`, restarted by every message it receives from the peer for the exchange. The invoker starts it when it sends its first request; the executor when it receives its first request-direction message. Three intervals tolerate two lost or late heartbeats.
- **Liveness timeout.** If the timer elapses, the side ends its exchange, reports a liveness timeout to its application — distinct from the exchange timeout — and sends a best-effort **`Unresponsive` status**: `s:0` (plus `:<timeout>:<L>` on the request direction), `__stat` `408`, and an `__stMsg` stating how long the peer was silent. `Unresponsive` is terminal and not answered. A peer that is alive but stuck stops producing and reports the error to its application; a crashed peer never sees it. Unlike the exchange timeout, which both sides reach at about the same time, a liveness timeout is known only to the side that noticed the silence, so it is announced.

What keeps a side's heartbeats going is chosen for the stream it produces:

- **Automatic** (default): the SDK sends `alive` on its timer. This shows that the process and its connection are alive, not that the application's work is progressing. The invoker always uses this mode.
- **Reported progress** (executor only): the application reports progress through the exchange handle, which only records it; a data entry also counts as progress. The SDK sends `alive` as soon as both hold: at least `L` has passed since the last message on the response stream, and progress has been reported since that message. Sending any message on the response stream — a data entry or an `alive` — clears the recorded progress, so each heartbeat needs new progress, and progress reported after `L` has already passed goes out at once rather than at the next interval. A handler that hangs stops reporting, its heartbeats stop, and the invoker detects it. To keep the tolerance of two lost or late heartbeats, the application reports progress at least once every `L` — for example on every page of a history read, including an empty page that still carries a continuation point; a gap approaching 3×`L` leaves no margin, and a longer one is treated as a hang. After the executor's own `last`, its heartbeats revert to automatic.

The executor sets a default mode for its exchanges and may override it per exchange through the exchange handle. The mode is not on the wire; the peer only sees heartbeats arrive or stop.


#### Alternative timeout designs considered

- An **idle (inactivity) timeout kept alive by SDK heartbeats, instead of a total budget** — the timer resets on every message received from the peer, and each side emits periodic heartbeats so a live-but-quiet peer keeps it from firing.
  - Rejected: it removes any cap on how long an exchange may run, and an SDK-generated heartbeat keeps the peer's timer alive even when the application's handler has hung. [Liveness](#liveness) keeps the total budget and adds the idle timer alongside it, with distinct roles — how long the exchange may run versus how quickly failure is noticed — and an application-reported progress mode for hang detection.
- The above approach, but trying to calculate time spent on broker side (using message expiry interval) so that invoker and executor timeout at the same exact time
  - This would require additional metadata in the ```__stream``` user property (intended vs received message expiry interval) and is only helpful in the uncommon scenario where a message spends extended periods of time at the broker
- Specify the number of milliseconds allowed between the executor receiving the final command request and delivering the final command response.
  - This is the approach that gRPC takes, but it doesn't account for scenarios where the invoker/executor dies unexpectedly (since gRPC relies on a direct connection between invoker and executor)
- Use the message expiry interval of the first received message in a stream to indicate the exchange timeout
  - Misuses the message expiry interval's purpose and could lead to the broker storing messages for extended periods of time unintentionally
- Send a terminal timeout status when the exchange timeout expires
  - Both sides already have local timers and terminate independently. A post-timeout status would require a separate delivery budget and could arrive after the peer is already terminal. (A liveness timeout is different and is announced; see [liveness](#liveness).)

### Cancellation support

Either side may cancel a streaming RPC at any time while the exchange is active — for instance when a long-running request or response stream is no longer wanted. Cancellation is **exchange-scoped** and is signaled with a **`Canceled` status message** (`__stat` `499`), the initiating cancel and its confirmation are the **same** message, so receiving a `Canceled` status from the peer — whether it started the cancellation or is answering yours — always means the exchange is over. `Canceled` is used only for deliberate cancellation; a failure is reported with a [`Failed` status](#stream-failure) instead.

#### Sending a cancellation

Either side cancels by publishing a [`Canceled` status message](#streaming-user-property) — no payload, the same correlation data — carrying:

- `__stream`: `s:0` — status form; the index is `0` and has no meaning, since cancellation is exchange-scoped rather than about a received entry (request-direction messages append the remaining timeout and, with [liveness](#liveness) on, the liveness interval: `s:0:<timeout>[:<L>]`).
- `__stat`: `499` (`Canceled`), plus an optional human-readable `__stMsg`.
- Optionally, application-provided user properties giving the reason for the cancellation — on the initiating `Canceled` and its re-issues only. The receiver exposes them to its application. Names starting with `__` or `$` are reserved for the protocol and the broker.

The sender publishes it on the topic it uses to reach the other party: the **invoker** on the command topic (so its `__stream` also carries the remaining timeout), the **executor** on the invoker's response topic.

After sending `Canceled`, the sender is **canceling** — not yet terminal — until the peer answers:

- It stops producing: no further entries and no `last`.
- It keeps consuming: entries the peer sent before it saw the cancellation are still delivered to the application, and the peer's `last` still closes that stream. If this side had already sent its own `last` before canceling and the peer's `last` arrives before any `Canceled`, both streams have closed and the exchange [completes gracefully](#exchange-completion) — the peer finished before seeing the cancellation and, now terminal, will not answer it.
- It may re-issue `Canceled` — cancellation is **idempotent** — for example when an answer seems lost. With [liveness](#liveness) on, it re-issues it as its heartbeat every `L`.
- It becomes **canceled** (terminal) when the peer's `Canceled` arrives, which it does not answer. If no answer arrives — including when both sides canceled at once and one `Canceled` was dropped at the broker after the other moved its receiver to *canceled after its own cancellation was answered* — it becomes canceled without confirmation when its [exchange timeout](#exchange-level-timeout) fires or, with [liveness](#liveness) on, when it has heard nothing from the peer for 3× the liveness interval, whichever comes first. It sends no `Unresponsive` then: it has already announced the cancellation. It also ends at once if the broker answers its `Canceled` with `no matching subscribers`, since no peer is left to answer (see [disconnection and recovery](#disconnection-and-recovery)). Any other terminal status from the peer — `Failed`, `Overflow`, `Incomplete`, `Unresponsive`, or a protocol error — ends the exchange as it would for an active one.

#### Receiving a cancellation

Receiving a `Canceled` status means the peer has stopped and will send no further entries. It travels on the same topic as the peer's entries and after them, so every entry the peer produced has already arrived. What the receiver does depends on its state:

- **Active** — notifies the application, stops production of its outbound stream, replies with its own `Canceled` status (identical in form to the initiating one, but without application-provided user properties), and becomes canceled at once: nothing more can arrive from the peer, so there is nothing to drain.
- **Canceling** — this is the answer to its own cancellation, or both sides canceled at once: it becomes canceled and does not reply.
- **Canceled after answering a cancellation** — re-sends `Canceled`, so a re-issued cancellation whose answer was lost is answered again.
- **Canceled after its own cancellation was answered, or any other terminal state** — acknowledges the message and sends nothing. Replying here would make the two sides answer each other indefinitely.
- **No state** (executor only) — the executor that held the exchange is gone, and this is a [replacement](#disconnection-and-recovery): it replies with `Canceled` without invoking the handler and keeps a tombstone as *canceled after answering*, so a canceling invoker is answered even after an executor crash.

### Error handling

A **protocol violation** is a message that **belongs to the exchange** — its correlationId matches an active exchange, or it begins one at the executor (see [unknown correlation](#exchange-lifetime)) — yet breaks the wire contract. Concretely, a correlation-matched message violates the protocol when it:

- carries a payload that cannot be **deserialized** to the stream's expected type, a content type or payload format indicator the receiver does not support, or a payload on a control or status message;
- has a missing or **malformed `__stream`** property — including a number not in the `<uint>` form, or `timeout_length` missing on a request-direction message or present on a response-direction one;
- lacks another required [property](#message-properties), or carries an invalid value for one — for example `__ts` on a data or control message, or `__stat` on a status message;
- declares an **incompatible streaming protocol version**, or none;
- is published at **QoS 0** (every stream message must be QoS 1); or
- **breaks stream sequencing** — a new (not de-duplicated) data entry after the stream's `last`, or a request stream whose `last` is at index `0`.

Without [strict completeness](#strict-completeness), an index that goes back or repeats with a new timestamp, or a `last` that counts fewer entries than were already received, is not a violation: it is how a restarted or replacement producer looks (see [disconnection and recovery](#disconnection-and-recovery)). Strict completeness ends such a stream with `Incomplete` instead.

Any such violation is **terminal**: the recipient sends a [status message](#streaming-user-property) back to the sender (`s:<index>` references the offending message — `s:0` when its `__stream` is missing or unreadable — `__stat` carries the error code from [status codes](#status-codes), with an optional human-readable `__stMsg`), and **both parties then treat the exchange as over and send no further entries**. The referenced index is **diagnostic context only** — since the exchange ends, nothing needs to correlate it back to a specific message. A message for a terminal exchange is ignored, and one for no exchange is handled as described in [exchange lifetime](#exchange-lifetime); neither ends an active exchange.

None of these should occur between conforming implementations — they indicate data corruption or a peer that does not follow the protocol. The vanilla-RPC `__apErr` (`IsApplicationError`) header is **never set on a streaming message** and is **not** part of the streaming protocol. A streaming message that nonetheless carries `__apErr` is accepted and ignored. Accepted messages carry no status; success is implicit.

#### Stream failure

A producer can end its own stream — before sending its `last` — with a **`Failed` status**, so that a failure reaches the consumer as a stream error rather than as data in the application's own format. There are two causes:

- **Application error.** The application deliberately fails the stream with an error code and an optional payload, for example by raising an SDK-provided application error.
- **Execution failure.** The SDK detects that the application's code failed: the stream the application supplies throws, or the executor's handler throws.

The `Failed` status uses the [status form](#streaming-user-property) with:

- `__stream`: `s:0` — the index is `0` and has no meaning, as for cancellation (request-direction messages append the remaining timeout and, with liveness on, the liveness interval: `s:0:<timeout>[:<L>]`).
- `__stat`: `500`.
- For an application error, the [ADR 21](./0021-error-modeling-headers.md) headers: `AppErrCode` (required) and `AppErrPayload` (optional). Their presence is what distinguishes an application error from an execution failure, so `__apErr` is not needed.
- An optional human-readable `__stMsg`; for an execution failure, the SDK sets it to the error's message, as vanilla RPC does.

`Failed` is **terminal** and, like a protocol violation, not answered: the sender stops producing and ends its exchange; the receiver stops producing its own stream and ends its exchange. It travels on the same topic as the sender's entries and after them, so the consumer first receives every entry produced before the failure, then the error. If the status is lost, the peer falls back to its [liveness](#liveness) timeout, if enabled, or its [exchange timeout](#exchange-level-timeout).

A producer never sends `Failed` after its own `last`: by then its result is final. A `Failed` can still arrive after a stream's `last` — from a replacement executor that does not know the response stream has already closed (see [disconnection and recovery](#disconnection-and-recovery)). It ends the exchange as usual, but the closed stream keeps its entries and its normal end; only the exchange's completion signal faults.

A failure that concerns one item while the stream continues — for example one record that could not be read during a backfill — is not a stream failure; it remains an ordinary entry in the application's own schema. An application may mark such an entry with the ADR 21 headers in its user properties; the protocol attaches no meaning to them.

**`last` or `Failed`.** Since `last` asserts success (see [exchange completion](#exchange-completion)), any failure that leaves the producer's result incomplete — at the source, in processing, or in cleanup — ends the stream with `Failed`. A step that leaves more to come is not the end: the producer keeps its stream open, even if it has nothing to send for a while — with [liveness](#liveness) in reported-progress mode, it reports progress so its heartbeats continue. The SDK applies this mechanically: it sends `last` only when the stream the application supplies completes normally, and `Failed` when completing it throws. Cleanup that belongs to the result therefore runs inside that stream, before it completes — in .NET, for example, an iterator's `finally` block runs before the SDK observes the end of the sequence, so a cleanup failure surfaces as an exception and becomes `Failed`.

*Example (non-normative): OPC UA history read.* An executor backfilling several nodes reads each node's history page by page, following continuation points. It completes its response stream — so the SDK sends `last` — only after every requested node's continuation chain has finished and its continuation points have been released. An empty page that still carries a continuation point means more is coming, so the stream stays open and the executor reports it as progress. An invalid continuation point, a node that fails, or a failure to release continuation points ends the stream with `Failed` as an application error (for example `AppErrCode` `BadContinuationPointInvalid`), after the records already sent. The binding rules for this operation belong to the Connector's backfill operation, not to this ADR.

#### Status codes

**Table 2. `__stat` values on status messages.** Protocol-violation codes follow vanilla RPC's [command errors](../../reference/command-errors.md).

| `__stat` | Meaning | Sent when |
| ---- | ---- | ---- |
| `400` | Bad request | A [protocol violation](#error-handling) not listed below: undeserializable payload, missing or invalid [property](#message-properties), QoS 0, or a sequencing break |
| `415` | Unsupported media type | A protocol violation: content type or payload format indicator not supported by the sender's serializer |
| `505` | Version not supported | A protocol violation: incompatible or missing streaming protocol version |
| `429` | `Overflow` | A received entry did not fit in the sender's full buffer ([flow control](#flow-control)) |
| `412` | `Incomplete` | A received message failed the sender's [strict completeness](#strict-completeness) check (an entry was lost or the producer changed), or a replacement executor received only `last` with none of the exchange's requests |
| `408` | `Unresponsive` | The sender heard nothing from the peer for 3× the [liveness](#liveness) interval |
| `500` | `Failed` | The sender's own stream failed ([stream failure](#stream-failure)) |
| `499` | `Canceled` | Deliberate [cancellation](#cancellation-support) |
| `503` | `Busy` | The executor already runs as many exchanges as it allows, so it refuses a new one ([executor behavior](#executor-behavior)) |

A status code the receiver does not recognize still ends the exchange: like every status other than `Canceled`, it is terminal and not answered, and the receiver reports it to its application as an unknown error from the peer.

#### Reporting errors to the application

The SDK reports every terminal outcome through one error surface: the stream the application is consuming **ends with an error** instead of completing normally — after delivering the entries that arrived before it — and the exchange's completion signal ends with the same error: canceled for a cancellation, faulted for any other outcome. A shortcut that returns the response payloads as a plain sequence raises it.

| Outcome | Error reported |
| ---- | ---- |
| `Failed` received with `AppErrCode` | Application error: the code, the payload, and the message, marked as coming from the peer |
| `Failed` received without `AppErrCode` | Execution error: the message, marked as coming from the peer |
| This side's own stream failed (`Failed` sent) | The error the application's stream or handler raised, or, for a message the broker rejected, the broker's reason code |
| Protocol violation (sent or received) | Invalid header, invalid payload, or unsupported version, as in vanilla RPC; marked as coming from the peer when received |
| `Overflow` (sent or received) | Overflow, marked as coming from the peer when received |
| `Canceled` | Cancellation, marked as coming from the peer when the peer canceled |
| `Incomplete` sent | Incomplete stream: the index expected and the index received, or the change of producer |
| `Incomplete` received | Incomplete stream: the index of this side's message that failed the peer's check (from `s:<index>`) and the peer's `__stMsg`, marked as coming from the peer |
| Exchange timeout | Timeout, naming the exchange timeout |
| Liveness timeout | Timeout, naming liveness: the peer was silent for 3× the liveness interval |
| `Unresponsive` received | Timeout, naming liveness: the peer heard nothing from this side for 3× the liveness interval; marked as coming from the peer |
| No executor subscribed (invoker side) | `NoAvailableStreamingExecutor` |
| `Busy` received (invoker side) | `NoAvailableStreamingExecutor`, marked as coming from the peer |
| Invoker no longer subscribed (executor side) | `NoAvailableStreamingInvoker` |
| Unrecognized `__stat` received | Unknown error: the code and the message, marked as coming from the peer |
| This side's MQTT session lost | Session lost, as reported by the [session client](../../reference/session-client.md); nothing is sent to the peer |

### Exchange termination

An exchange terminates in exactly one of nine ways:

- **Graceful** — each producer closes its own stream with `last`; the exchange completes once both streams have closed (see [exchange completion](#exchange-completion)).
- **Cancellation** — either side sends a `Canceled` (`499`) status; the receiver ends the exchange at once and answers, and the sender ends it when the answer arrives or its exchange timeout fires (see [cancellation support](#cancellation-support)).
- **Failure** — a producer ends its stream with a `Failed` (`500`) status and the exchange ends (see [stream failure](#stream-failure)).
- **Timeout** — the [exchange timeout](#exchange-level-timeout) fires, or, with [liveness](#liveness) on, nothing is heard from the peer for 3× the liveness interval; a liveness timeout also sends a best-effort `Unresponsive` (`408`) status.
- **Overflow** — a consumer's buffer is full when another entry arrives; it sends an `Overflow` (`429`) status and both sides end the exchange (see [flow control](#flow-control)).
- **Incomplete** — a consumer with strict completeness detects a lost entry or a changed producer; it sends an `Incomplete` (`412`) status and both sides end the exchange (see [strict completeness](#strict-completeness)).
- **Protocol violation** — the recipient of a malformed in-exchange message returns an error status and both sides end the exchange (see [error handling](#error-handling)).
- **Peer unreachable** — the broker answers a message with `no matching subscribers`: the invoker ends with `NoAvailableStreamingExecutor`, the executor with `NoAvailableStreamingInvoker`, and nothing is sent to the peer (see [disconnection and recovery](#disconnection-and-recovery)).
- **Executor busy** — an executor at its limit of concurrent exchanges answers the message that would begin a new one with `Busy` (`503`), and the invoker ends with `NoAvailableStreamingExecutor` (see [executor behavior](#executor-behavior)).

A fatal failure — an unhandled exception or a request pump that throws — surfaces as a best-effort **`Failed`** status, or, failing that, as the peer's timeout. A crashed peer can't send anything, so its peer reaches its liveness timeout, if enabled, or its exchange timeout.

### Disconnection and recovery

Streaming inherits the [MQTT session client](../../reference/session-client.md)'s reconnection and recovery semantics — which are **more restrictive** than raw MQTT 5's — so recovery hinges on whether the disconnected side's **session** survives the reconnect. With a persistent session (clean start off, within its session-expiry interval), queued outbound PUBLISHes flush and unacknowledged inbound PUBLISHes redeliver at QoS 1 — de-duplicated by index and HLC timestamp (see [producing and consuming](#producing-and-consuming)) — so the exchange resumes where it left off. If the session is lost, that side's stream state is gone, the exchange cannot resume, and the peer falls back to its [liveness](#liveness) timeout, if enabled, or its [exchange timeout](#exchange-level-timeout).

An in-flight message survives at the broker only for its [message expiry](#message-level-timeout), which the broker **decrements by the time the message sat queued** — so a redelivered entry has less remaining expiry than when sent and may lapse before reconnection (that entry is then lost, which is tolerated since entries are self-contained). A message's remaining expiry therefore does **not** track the exchange-timeout countdown; the two are independent clocks.

Because the command topic is a [shared subscription](#topics-and-routing), an executor crash does not strand the exchange's routing — another executor in the group receives the exchange's remaining request-direction messages and recovers the exchange's context from the correlation, the stream metadata every request-direction message carries, and each request's `timeout_length`. Takeover is at the **message** level only:

- A replacement receives only the request messages the broker delivers to it after the crash. Entries the crashed executor had already **acknowledged** are not redelivered; with automatic acknowledgement that is every entry it received, even ones it hadn't finished processing. An entry it received but never acknowledged may reach the replacement once the crashed session ends, though MQTT only recommends this for shared subscriptions (MQTT 5 §4.8.2). If the crashed executor had already acknowledged the whole request stream, including `last`, the replacement receives nothing at first, and the invoker learns of the crash from its timers: with [liveness](#liveness) on, within 3× the liveness interval, since the crashed executor's heartbeats stop — sooner if the invoker's repeated `last` heartbeat reaches a replacement once the crashed session has ended, because the replacement receives `last` for an [unknown correlation](#exchange-lifetime) and answers with `Incomplete` (`412`) without invoking the handler — otherwise at its [exchange timeout](#exchange-level-timeout).
- Nothing of the crashed handler carries over: its partial results, its position in the work, or any session it held with a downstream system — for example an OPC UA session, on which browse and history-read continuation points depend.

A handler can tell it is a replacement: its first request entry has an index above `0` (a `last` with no preceding entry never reaches the handler). Takeover suits work that can be redone or continued from the remaining requests alone, such as writing each request entry to shared storage. Otherwise the replacement should end its response stream with a [`Failed` status](#stream-failure), and a command that needs a complete result should declare complete delivery, so [strict completeness](#strict-completeness) fails the stream on a producer restart.

**Changing the number of executors.** A takeover can also happen without a crash. When an executor joins or leaves the group, the broker may move an in-flight exchange's later request-direction messages to another executor while the original is still running (see the [partition affinity assumption](#partition-affinity-broker-assumption)). The new executor sees an unknown correlation and takes over as above. The original keeps producing responses but never sees the invoker's later messages — requests, heartbeats, or a cancellation — so it runs until its own liveness or exchange timeout. With [liveness](#liveness) on, the invoker's next heartbeat reaches the new executor within `L`, which can end the exchange even though the original executor was healthy. This is an **accepted limitation**: a deployment keeps the number of executors stable while long exchanges are running, and a command that needs a complete result declares complete delivery, so [strict completeness](#strict-completeness) ends a moved exchange with `Incomplete` rather than mixing two executors' responses.

The **invoker has no equivalent**: its response topic is unique to it, so if the invoker's session is lost, in-flight responses cannot be re-routed and are **lost with no recovery** (there is no invoker-side load-balancing). This is an accepted limitation.

A replacement executor — or the same executor restarted without context — resumes the **response** stream from index 0 rather than continuing, since the executor keeps [no replay cache](#producing-and-consuming). Every entry already carries an HLC **timestamp** alongside its index, and the consumer de-dups on **both**: a genuine QoS 1 redelivery repeats the same index *and* timestamp, whereas a restarted producer reuses an index with a **new** timestamp, so its fresh entries are not mistaken for duplicates. Exposing the timestamp and index on each entry also lets the consumer detect that the producer changed or restarted mid-stream: the timestamp's node ID differs for a different producer. By default the SDK leaves that decision to the application; with [strict completeness](#strict-completeness) it ends the stream instead.

If the invoker publishes a request-direction message and the broker replies `no matching subscribers` — **no executor is subscribed** — the message reaches no one. Although that reason code is an MQTT-level success, the streaming layer maps it to a distinct **`NoAvailableStreamingExecutor`** error, the same way for the first request and for any later message: on the first request the invocation fails before an exchange is returned; on a later message the invoker surfaces the error to the user (the stream cannot push messages right now) and ends the exchange; while [canceling](#sending-a-cancellation), it becomes canceled at once, since no executor is left to answer.

The executor applies the same rule to the response topic. The invoker subscribes to its response topic before it sends its first request and stays subscribed while any of its exchanges is active, so `no matching subscribers` on a response-direction message means the invoker's session has ended — which the exchange cannot survive. The executor ends its exchange at once, sends nothing further, and reports **`NoAvailableStreamingInvoker`** to its application, instead of producing for no one until a timeout fires. Both rules rely on a broker-delivery assumption spelled out in the [appendix](#no-matching-subscribers-broker-assumption).

### Protocol versioning

By maintaining RPC streaming as a separate communication pattern from normal RPC, we introduce an independent protocol version for RPC streaming. It starts at ```1.0``` and follows the same protocol versioning rules as telemetry and normal RPC. Every message carries it in the `__protVer` user property. A receiver that does not support its major version, or finds none, ends the exchange with a `505` status carrying `__supProtMajVer` and `__requestProtVer`, as vanilla RPC does.

## Alternative designs considered

 - Allow the command executor to decide at run time of each command if it will stream responses independent of the command invoker's request
   - This would force users to always call the ```InvokeCommandWithStreaming``` API on the command invoker side, and that returned object isn't as easy to use for single responses
 - Treat streaming RPC as the same protocol as RPC
   - This introduces error cases such as: an invoker that thinks a method is non-streaming while the executor tries streaming responses; or an executor that receives a streaming command but has no streaming handler set (which must be optional, since not every executor has streaming commands)
   - The API is messy because an invoker/executor should not expose streaming APIs if it has no streaming commands
   - The caching behavior of normal RPC doesn't fit streamed RPCs, which may grow indefinitely large

## Appendix

### Illustrative .NET API

The following C# sketches one possible implementation of the [conceptual model](#conceptual-model) above. It is illustrative only — the Rust implementation will expose equivalent shapes idiomatically.

Two base classes define the pattern — `StreamingCommandInvoker` and `StreamingCommandExecutor` — reusing "extended" request/response types that pair each payload with its message metadata:

```csharp
public class StreamingExtendedRequest<TReq>
    where TReq : class
{
    public TReq Payload { get; set; }
    public StreamMessageMetadata Metadata { get; set; }
    // Per-message expiry; defaults to the exchange timeout's remaining value and is capped at it,
    // rounded up to whole seconds (never 0).
    public TimeSpan? MessageExpiry { get; set; }
}

public class StreamingExtendedResponse<TResp>
    where TResp : class
{
    public TResp Payload { get; set; }
    public StreamMessageMetadata Metadata { get; set; }
    public TimeSpan? MessageExpiry { get; set; }
}

// Stream index + HLC timestamp (used together for de-dup and to detect an executor restart) and per-message user properties.
public class StreamMessageMetadata
{
    public uint Index { get; init; }
    // Part of the de-dup key; its node ID identifies the producer. Set by the SDK when sending; always present on a received entry.
    public HybridLogicalClock? Timestamp { get; init; }
    public Dictionary<string, string> UserData { get; init; } = new();
}

// A consumed request entry adds manual stream entry acknowledgement (used when the executor's auto-ack is off).
// Only the executor exposes manual ack; the invoker always auto-acknowledges responses.
public class ReceivedStreamingExtendedRequest<TReq> : StreamingExtendedRequest<TReq>
    where TReq : class
{
    // Signals this stream entry is done (once-only); the framework maps it to the transport ack.
    public Task AcknowledgeAsync() { ... }
}

// Stream metadata is asymmetric, mirroring vanilla RPC's request/response metadata without UserData:
// the SDK derives it from the messages; application user properties are per entry (StreamMessageMetadata.UserData).
public class RequestStreamMetadata
{
    public Guid CorrelationId { get; }
    public string? InvokerClientId { get; }
    public Dictionary<string, string> TopicTokens { get; }
    public string? Partition { get; }
    public string? ContentType { get; }
    public MqttPayloadFormatIndicator PayloadFormatIndicator { get; }
}

public class ResponseStreamMetadata
{
    public string? ContentType { get; }
    public MqttPayloadFormatIndicator PayloadFormatIndicator { get; }
}

// Raised by a producer's stream to end it with a Failed status carrying the ADR 21 headers;
// raised to a consumer when the peer's stream ends that way.
public class StreamingApplicationException : Exception
{
    public string ErrorCode { get; }        // AppErrCode
    public string? ErrorPayload { get; }    // AppErrPayload
}
```

A consumed stream is just an `IAsyncEnumerable<T>` of entries (stream metadata delivered separately as `RequestStreamMetadata` / `ResponseStreamMetadata`), except the invoker's response stream — `IResponseStream<T>` wraps the entries so its metadata can be **awaited**, since the invoker returns before the first response. The **exchange handle** carries per-exchange completion, cancellation, and timeout:

```csharp
public interface IResponseStream<T>
    where T : class
{
    IAsyncEnumerable<T> Entries { get; set; }

    // Resolves on the first response data entry or `last` (no content type for an empty response stream);
    // faults if the exchange ends before either arrives.
    Task<ResponseStreamMetadata> StreamMetadata { get; }
}

public interface IExchangeHandle
{
    // Completes on graceful close; canceled on cancellation; faults with the reported error on any other terminal.
    Task Completion { get; }

    // userProperties: the reason for cancelling, sent on the initiating Canceled and its re-issues.
    Task CancelAsync(Dictionary<string, string>? userProperties = null, CancellationToken cancellationToken = default);

    // Fires when the exchange ends other than gracefully, so a producer can stop its work; IsCanceled / HasTimedOut
    // tell cancellation and timeout apart, and Completion carries the error.
    CancellationToken CancellationToken { get; }

    bool IsCanceled { get; }

    bool HasTimedOut { get; }

    // The reason the peer gave when it canceled the exchange; null if it gave none or did not cancel.
    Dictionary<string, string>? GetCancellationRequestUserProperties();

    // Executor only: the liveness mode for this exchange's response stream; overrides the executor's default.
    LivenessMode LivenessMode { get; set; }

    // Reported-progress mode: records progress. The SDK sends at most one `alive` per L for it — at once if L
    // has already passed since the last response-stream message. Cheap to call often; call at least once per L.
    void ReportProgress();
}

public enum LivenessMode
{
    Automatic,          // the SDK sends `alive` on its timer
    ReportedProgress,   // the SDK sends `alive` only after the application reported progress
}
```

The invoker supplies the request stream and returns the response stream plus the exchange handle:

```csharp
public abstract class StreamingCommandInvoker<TReq, TResp>
    where TReq : class
    where TResp : class
{
    // Returns after the first request is accepted, without waiting for the rest.
    // Faults with NoAvailableStreamingExecutor if no executor is subscribed for the first request;
    // a later request-direction message without a subscriber ends the exchange with the same error.
    // exchangeTimeout: total budget for the whole exchange (a configurable default applies if unset).
    // livenessInterval: enables liveness; the exchange ends if the executor is silent for 3x this interval.
    public async Task<(IResponseStream<StreamingExtendedResponse<TResp>> Responses, IExchangeHandle Exchange)> InvokeStreamingCommandAsync(
      IAsyncEnumerable<StreamingExtendedRequest<TReq>> requests,
      Dictionary<string, string>? additionalTopicTokenMap = null,
      TimeSpan? exchangeTimeout = default,
      TimeSpan? livenessInterval = default,
      CancellationToken cancellationToken = default) {...}

    // Maximum received responses held until the caller takes them; exceeding it ends the exchange with Overflow.
    public int StreamBufferLimit { get; set; } = 1000;

    // Strict completeness for the response stream: a lost response, a missing tail before `last`, or a changed
    // producer ends the exchange with Incomplete instead of completing normally. Always true, and cannot be set
    // to false, for a command marked [CompleteDelivery]; other commands may opt in. Applies to the shortcut too.
    public bool RequireCompleteStream { get; init; }
}
```

A command that requires complete delivery declares it once, on the classes both sides are built from — the same way `[CommandTopic]` declares the topic:

```csharp
[CommandTopic("historian/{assetId}/backfill")]
[CompleteDelivery]
public sealed class BackfillInvoker : StreamingCommandInvoker<BackfillRequest, HistoryRecord> { ... }

[CommandTopic("historian/{assetId}/backfill")]
[CompleteDelivery]
public sealed class BackfillExecutor : StreamingCommandExecutor<BackfillRequest, HistoryRecord> { ... }
```

The executor's callback receives the request stream, its stream metadata, and the exchange handle, and returns the response stream. It is invoked once per exchange, when the message that begins it passes validation (see [unknown correlation](#exchange-lifetime)):

```csharp
public abstract class StreamingCommandExecutor<TReq, TResp> : IAsyncDisposable
    where TReq : class
    where TResp : class
{
    public required Func<
        IAsyncEnumerable<ReceivedStreamingExtendedRequest<TReq>>,
        RequestStreamMetadata,
        IExchangeHandle,
        IAsyncEnumerable<StreamingExtendedResponse<TResp>>> OnStreamingCommandReceived { get; set; }

    // false -> the callback must ack each request entry manually, as soon as it has processed it;
    // the SDK acks any left unacknowledged when the exchange ends.
    public bool AutomaticallyAcknowledgeRequests { get; set; } = true;

    // Liveness mode for response streams when the invoker enables liveness; a handler may override it per exchange.
    public LivenessMode DefaultLivenessMode { get; set; } = LivenessMode.Automatic;

    // Maximum received requests held until the handler takes them; exceeding it ends the exchange with Overflow.
    public int StreamBufferLimit { get; set; } = 1000;

    // Most exchanges run at once; a request stream that would begin another is answered with Busy (503). Null: unlimited.
    public int? MaxConcurrentExchanges { get; set; }

    // Strict completeness for the request stream: a lost request, a missing tail before `last`, or a takeover
    // ends the exchange with Incomplete instead of completing normally. Always true, and cannot be set to false,
    // for a command marked [CompleteDelivery]; other commands may opt in.
    public bool RequireCompleteStream { get; init; }
}
```

### Last message being its own message

Three approaches to marking the final message in a stream were considered, and this is why the other two approaches don't work:

- Carry the final-message marker on a message that also carries a fully-fledged stream entry (a user payload and/or user properties).
  - We must support ending a stream at an arbitrary time even when a fully-fledged message can't be sent, and this approach doesn't allow that.
- Allow the final-message marker on either a fully-fledged message or a standalone message with no user payload or application-provided user properties.
  - This doesn't let the receiving end distinguish "the stream is over" from "this is the final message in the stream" when the user provides no payload or user properties on streamed messages.

Because both either fail our requirements or are ambiguous in corner cases, the final-message marker is its own **standalone** `last` control message (`c:…:last`) with no user payload or application-provided user properties.

### No matching subscribers broker assumption

When the invoker or the executor receives a `no matching subscribers` PUBACK, the streaming layer assumes the broker has **dropped** the message and will **not** deliver it later even if a matching subscriber subscribes shortly afterward. At an MQTT level this reason code is only a success — the PUBLISH reached the broker — and the spec leaves whether the message is then discarded or eventually delivered unspecified, so this is an **MQ-broker-specific** assumption rather than a protocol guarantee. It is guarded by end-to-end tests so that a change in broker behavior is caught rather than silently breaking the protocol.

### Partition affinity broker assumption

Routing every command-topic message of an exchange to one executor relies on the MQ broker's handling of the `$partition` user property, which MQTT 5 does not define (see [topics and routing](#topics-and-routing)). The broker assigns each PUBLISH on its own, by consistent (Maglev) hashing of its `$partition` value over the shared-subscription group's **current** members, and keeps no record of earlier assignments. Membership changes only when an executor subscribes or unsubscribes, or its session ends; an executor that disconnects with its session intact keeps its place, and its messages queue for it. While membership is stable, all of an exchange's messages therefore reach the same executor. When an executor joins or leaves, some `$partition` values move to another executor — including values that were on executors that remain — and because `$partition` is the invoker's client id, all of an affected invoker's in-flight exchanges move together (see [changing the number of executors](#disconnection-and-recovery)). MQ accepts this by design for groups whose membership is fixed in the steady state, so this is an **MQ-broker-specific** assumption and should be guarded by end-to-end tests like the one above.
