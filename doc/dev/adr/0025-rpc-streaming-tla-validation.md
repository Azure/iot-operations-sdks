# ADR 25: TLA+ model

A formal model of the protocol in [ADR 25: RPC streaming](./0025-rpc-streaming.md). The TLC model checker tries every possible order of events for a small exchange, including lost and repeated messages, crashes, and cancellations, and reports any order that breaks a rule.

- **Model:** [RpcStreaming.tla](./0025-rpc-streaming-tla/RpcStreaming.tla), one module, with operators named after the ADR sections they come from.
- **Scenarios:** one `.cfg` file each, in the [same folder](./0025-rpc-streaming-tla/).

It replaces an earlier model of an older design (timestamps, manual acknowledgement, executor takeover), which is still in the Git history.

## Findings

| # | Finding | Status |
| ---- | ---- | ---- |
| 1 | With complete delivery on both sides, the invoker can report success although a request was lost | Resolved: the ADR claimed that this cannot happen; the [completeness check](./0025-rpc-streaming.md#completeness-check) now promises only that every response has arrived |
| 2 | After a change in the shared subscription, two healthy executors can run the same exchange | Accepted limitation, now described in the [partition affinity assumption](./0025-rpc-streaming.md#partition-affinity-broker-assumption) |
| 3 | De-duplication does not need data messages to be sent one at a time | Resolved: the rule was right, but the ADR gave pacing as its reason; [de-duplication](./0025-rpc-streaming.md#producing-and-consuming) now refers to the publishing order |

**1. Success although a request is missing** (`CompleteDelivery.cfg`)

1. The executor ends its response stream with `last`, before it has read all requests.
2. The invoker sends a request and then its own `last`. Both streams are closed, so it reports success.
3. The request was lost. The executor notices and answers with `Incomplete`, which the invoker ignores, because its exchange has ended.

The protocol stays as it is: an executor that sends `last` says that its result is complete, so it did not need the missing request. What the ADR now promises holds in the model (`Loss.cfg`): when the invoker reports success, it has received every response.

The alternative also works: the executor sends its `last` only after it has received the invoker's (`CompleteDeliveryExecutorLast.cfg`). It was not chosen, because each side must be able to end its stream at any time.

**2. Two executors run the same exchange**

The invoker sends `first`, and its connection drops before the PUBACK arrives. Meanwhile, the broker assigns the exchange to another executor. The invoker sends `first` again, and the second executor begins the exchange as well. If both respond, the invoker ends the exchange with `Conflict`, but both executors have already started the command.

**3. Why redeliveries are recognized**

Without producer pacing, the model still finds no wrongly accepted or rejected entry. What de-duplication needs is that messages are sent, and sent again, in order. Pacing only keeps the producer from running ahead of the broker.

## Scenarios

| Scenario | What can happen | States | Result |
| ---- | ---- | ---- | ---- |
| `Healthy` | One reconnect | 0.2 million | Both sides complete |
| `Redelivery` | Two reconnects, longer streams | 8.8 million | No false error, no duplicate entry |
| `CancelWithoutTimeouts` | One reconnect; either side cancels at any moment | 2.9 million | Always ends, without help from a timeout |
| `Loss` | Two lost messages, completeness check on | 3.2 million | No gap goes unnoticed in a stream that is checked, and success means that every entry of that stream has arrived |
| `LossPermissive` | Two lost messages, completeness check off | 3.4 million | No duplicate entry, none out of order |
| `LossTerminates` | Two lost messages | 0.4 million | Every exchange ends |
| `Crash` | One crash of either side, with or without its session; restart; two executors | 17.2 million | All rules hold |
| `Rebalance` | The exchange moves to another healthy executor | 0.6 million | All rules hold |
| `CompleteDelivery` | One lost message | under 1,000 | **Fails**, as expected: finding 1 |
| `CompleteDeliveryExecutorLast` | Two lost messages; the executor ends last | under 2,000 | Success means that no request is missing either |

`Loss`, `LossPermissive`, `LossTerminates`, and `Crash` also allow cancellation, failures, overflow, `Busy`, and timeouts at any moment. `Rebalance` allows cancellation and timeouts.

The rules that hold in every scenario:

- No entry reaches the application twice or out of order.
- With the completeness check on, the delivered entries have no gaps.
- Redeliveries alone never cause `Incomplete`, `Conflict`, or a protocol violation.
- A side that cancels ends as canceled.
- An exchange that has ended never changes again.
- Without a fault, an exchange begins only once.

## Can the model find mistakes?

To check that the passing results mean something, one rule at a time was broken in a copy of the model:

| Broken rule | Detected |
| ---- | ---- |
| Repeated entries are not recognized | Yes |
| The highest index is forgotten when the stream closes | Yes |
| A repeated `last` is an error | Yes |
| `last` does not reveal that the end of the stream is missing | Yes |
| The count in `alive` must match exactly, instead of not being higher | Yes |
| An ended exchange leaves no tombstone | Yes |
| A canceling side ignores the peer's `last` | Yes: it waits forever |
| Every canceled side answers `Canceled` | Yes: the answers never stop |
| A canceling side still accepts data | Yes: the cancellation can end as an overflow |
| A repeated `Canceled` is not answered again | No: it only makes the other side wait for its timeout |
| Data does not wait for the previous PUBACK | No: finding 3 |

The situations the rules are for do occur in the model, for example a second run after a crash, `Conflict`, `Incomplete`, and `Unresponsive`.

## What the model leaves out

- **Time.** A timeout can fire at any moment. That covers every real timing, but the model cannot show that a tombstone is kept long enough.
- **Malformed messages** and version differences. Such a message always ends the exchange.
- **More than one exchange,** and what the application does with its entries.
- **Size.** Streams have at most two entries, and each fault happens at most once or twice. Mistakes in protocols usually show up at this size, but it is not a proof for longer streams.

## Running it

Get `tla2tools.jar` from the [TLA+ releases](https://github.com/tlaplus/tlaplus/releases), then run in the model's folder:

```bash
java -XX:+UseParallelGC -cp tla2tools.jar tlc2.TLC -workers auto -config Healthy.cfg RpcStreaming.tla
```

On a machine with 16 threads, `CancelWithoutTimeouts` takes about three minutes, and every other scenario less than two.
