# RPC streaming: overview diagrams

A short introduction to [ADR 25: RPC streaming](./0025-rpc-streaming.md): one normal exchange from start to end, and the states an exchange goes through. The ADR is the source of truth, and has a diagram for each of its other topics (see [more diagrams](#more-diagrams)).

## A normal exchange

The invoker sends two requests, and the executor answers with three responses. All messages go through the broker, which is not shown. `P` and `E` are the producer IDs of the invoker and the executor.

```mermaid
sequenceDiagram
    participant I as Invoker
    participant X as Executor

    Note over I: Subscribes to its<br/>response topic
    I->>X: first (c:0:first:P:60)
    Note over I: The invocation returns once<br/>the broker accepts first
    Note over X: The exchange begins,<br/>with a timeout of 60 s

    I->>X: request 0 (d:0:P)
    X->>I: response 0 (d:0:E)
    I->>X: request 1 (d:1:P)
    X->>I: response 1 (d:1:E)

    I->>X: last (c:2:last:P)
    Note over I,X: The request stream is closed,<br/>the response stream is still open
    X->>I: response 2 (d:2:E)
    X->>I: last (c:3:last:E)
    Note over I,X: Both streams are closed:<br/>the exchange is completed
```

- The two streams are independent. Requests and responses can be sent in any order, either stream can close first, and either can be empty.
- The number in `last` is the number of entries in the stream, so the consumer can tell whether any are missing.

## The states of an exchange

Each side keeps its own state, and both follow the same rules.

```mermaid
stateDiagram-v2
    state "timed out" as timedout
    state "ended by an error" as failed

    [*] --> active: first is sent or accepted
    active --> completed: own last sent and<br/>peer's last received
    active --> canceling: sends Canceled
    active --> canceled: receives Canceled<br/>and answers it
    canceling --> canceled: the peer answers,<br/>or the wait ends
    active --> timedout: exchange timeout,<br/>liveness timeout, or<br/>Unresponsive received
    active --> failed: another error status<br/>sent or received, or the<br/>peer or the session is gone
```

- **One closed stream does not end the exchange.** A side that has sent its `last` stays active until it has received its peer's.
- **Only canceling waits.** Every other end is immediate.
- **An ended exchange is remembered for a while,** about twice its timeout, so that a late message is not taken for a new exchange.

## More diagrams

| Topic | In the ADR |
| ---- | ---- |
| Roles, streams, entries, and metadata | [Conceptual model](./0025-rpc-streaming.md#conceptual-model) |
| Exchange timeout, message expiry, and liveness | [Timeout support](./0025-rpc-streaming.md#timeout-support) |
| What each side does when one cancels, or both do | [Cancellation support](./0025-rpc-streaming.md#cancellation-support) |
| From a received message to a status | [Error handling](./0025-rpc-streaming.md#error-handling) |
| Lost connections and crashes | [Disconnection and recovery](./0025-rpc-streaming.md#disconnection-and-recovery) |

See also the [scenarios](./0025-rpc-streaming-scenarios.md) that the design covers, and the [TLA+ model](./0025-rpc-streaming-tla-validation.md) that checks its rules.
