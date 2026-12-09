# ADR 25 .NET implementation: progress

## Design note

Implements [ADR 25](./adr/0025-rpc-streaming.md) in `Azure.Iot.Operations.Protocol`, namespace `Azure.Iot.Operations.Protocol.Streaming`, folder `Streaming/`.

### Types and the state each owns

| Type | Owns |
| --- | --- |
| `StreamHeaderCodec` (static) | The `__stream` grammar, canonical `<uint>` parsing, the status-code constants, protocol version `1.0`. `Decode<T>` validates a received message in one pass (correlation, QoS, `__protVer`, `__stream`, direction fields, `__ts`, `__stat`, response topic, payload) into a packet, a violation (400/415/505) or a discard. Builds data, control and status messages. |
| `StreamingErrors` (static) | One factory per row of the ADR error table, and the received-status → error mapping. |
| `HlcDeduplicator` (no lock) | Per node ID: `latest`; on an executor takeover also `first` and `reclaimed` (TLA+ fixes 1, 4). |
| `ManualAckTracker` (own lock) | Executor manual ack: entry key → pending receive args (original + redeliveries); a closed flag set by the end-of-exchange ack-all. |
| `ExchangeStateMachine` (one lock) | State (`Active`, `Canceling`, `Completed`, `Canceled` answered/own, `Failed`, `TimedOut`), produced/consumed closed, expected index and producer, the deduplicator, the peer's cancellation properties, the terminal error, `Completion`. Pure decisions returning an effect (`Deliver`, `CloseConsumed`, none) and an optional status reply; the executor's first-message classification (start, reply + tombstone, discard, Busy); the heartbeat kind. One terminated callback, invoked after the lock is released. |
| `ExchangeHandle<TIn, TOut, TEntry>` | One per correlation per side; `IExchangeHandle`, `IResponseStream<TEntry>`, and the tombstone. Owns the state machine, a bounded `Channel<TEntry>`, the produce loop, the publish gate (`SemaphoreSlim(1, 1)`) and `c:N`, one-shot timers T, 3×L, L, 2×T, the public CTS, the deadline CTS (cancels in-flight publishes at T), the reply topic, liveness mode and progress, the invoker's `StreamMetadata`. The endpoint passes a factory for the consumed entry `TEntry`; produced entries are read through an internal interface on the two public produced types. |
| `StreamingCommandInvoker<TReq, TResp>` | Configuration mirroring unary, subscribed response filters, `Dictionary<Guid, handle>`, all under one lock; the two shortcuts. |
| `StreamingCommandExecutor<TReq, TResp>` | Configuration mirroring unary, `Dictionary<Guid, handle>` and the set of running exchanges (Busy), under one lock. |
| Public data types | As in the ADR appendix and §2: entries, metadata, `IResponseStream<T>`, `IExchangeHandle`, `LivenessMode`, `CompleteDeliveryAttribute`, five exceptions. |

### Threading

- **Receive callback** is synchronous and returns a completed task: the client awaits only the last handler's task, then reads `AutoAcknowledge` (proved). Steps: topic match, lookup under the endpoint lock, `handle.OnMessage`: decode, decide, then with no lock: restart 3×L, `TryWrite` (full → overflow), set `AutoAcknowledge`, start any status publish without awaiting it. No application code runs there: `CancelAsync()` runs callbacks off the caller (proved), every TCS uses `RunContinuationsAsynchronously` (proved), channel readers resume off the writer's thread (proved), the handler starts with the only `Task.Run`.
- **Publishing**: every message passes the gate: acquire, ask the state machine, build, stamp `__ts` (data, `alive`, `last`) from `ApplicationHlc.UpdateNowAsync(maxClockDrift: TimeSpan.MaxValue)`, call `PublishAsync` (hand-over), count data into `c:N`, restart L, release, then await the PUBACK outside the gate. The produce loop pulls the next entry only after the data PUBACK. Publishes use the deadline token. The gate releases waiters FIFO (proved).
- **Ending order**: (1) state machine terminal; its callback, after the lock: (2) production refused by the gate check, (3) public CTS `CancelAsync()` (also the produced enumerator's token), (4) channel `TryComplete(error)`, or no error when the peer's `last` already closed it (proved: buffered items are delivered first, then the same exception instance), (5) stop 3×L and L, ack-all, free the Busy slot, start 2×T, (6) resolve `Completion`.
- **Locks** nest endpoint → handle → state machine; none is held across an await or a callback.
- **Lifetimes**: handlers attached once under the endpoint lock (invoker: first invocation; executor: `StartAsync`), detached on dispose; registration checks `_disposed` under that lock; session loss snapshots handles under it and fails them outside. The only long-running work is the produce loop (invoker: after the first PUBACK, forced to yield so the call returns; executor: inside the handler's `Task.Run`).

### Touch points in existing code

1. New public `IMqttSessionMonitor` (`Azure.Iot.Operations.Protocol`); `MqttSessionClient` implements it, and `FinalizeSessionAsync` (MqttSessionClient.cs:864) invokes each `SessionLostAsync` handler in isolation (proved: a throwing handler stops the rest of a multicast).
2. `AkriSystemProperties.Stream` (public, the integration tests use it), added to `IsReservedUserProperty`.
3. Unary `CommandInvoker` (sets `AutoAcknowledge` at :235) and `CommandExecutor` (:124) return first when `__stream` is present.
4. Reused, not copied: `ExtendedResponse<T>.ApplicationError*UserDataKey`, `ProtocolVersion`, `GuidExtensions`, `MqttTopicProcessor`, `AttributeRetriever`, `CommandTopicAttribute`, `ServiceGroupIdAttribute`. The unary topic helpers are private, so their ~80 lines are mirrored.

### Spec gaps: decided 2026-12-08 (all as proposed in bold, except 3)

1. Tests need to inject `ManualTimeProvider`: **public `TimeProvider TimeProvider { get; init; } = TimeProvider.System` on both endpoints** (new public API). An internal setter would be a test-only member.
2. Error kinds: **Overflow, Incomplete → `StateInvalid`; NoAvailableStreaming{Executor,Invoker} (Busy included), session lost, publish rejected or thrown → `MqttError`; unknown status → `UnknownError`; application and execution failure → `ExecutionException`; 400/415/505 as vanilla**, so our 400/415 replies carry `__propName`/`__propVal` like vanilla.
3. Unary features with no ADR counterpart, **not carried**: `ExecutionTimeout`, the dispatcher (so `StartAsync(CancellationToken)`, without `preferredDispatchConcurrency`), HLC `UpdateWithOtherAsync` on receive, `__invId`, cloud events, re-subscribing after a session loss. `ExecutorId` only feeds unary's cache (CommandExecutor.cs:151): decided to **keep it for parity**, unused by streaming.
4. A request-direction message without a usable `timeout_length` (malformed first message) still gets a reply and a tombstone: **use the default exchange timeout (10 s)**. A received `timeout_length` or `liveness_interval` of `0` is an invalid value: **400**.
5. `DisposeAsync` with live exchanges: **end each locally with `Cancellation`, sending nothing**, as unary cancels pending calls.
6. `InvokeStreamingCommandAsync`'s token: **covers the call until it returns**; afterwards `IExchangeHandle.CancelAsync`. A shortcut's token cancels its exchange.
7. `CancelAsync`: **completes when the exchange has ended, whatever the outcome; the outcome is on `Completion`**.
8. A non-positive manual `MessageExpiry`: **fails the producing stream (`ConfigurationInvalid`, `Failed` sent)**.
9. Batched shortcut: **factory arguments `(batchIndex, batchSize)`; requires `1 ≤ batchSize ≤ StreamBufferLimit`**. Setting `LivenessMode` on an invoker's handle throws.

### Size estimate

About 4,200 lines under `Streaming/` with docs (public types 550, codec 450, errors 200, deduplicator 90, ack tracker 110, state machine 550, handle 750, invoker 650, executor 600); shared edits ~60.

## Traceability

Code: `SM` ExchangeStateMachine, `Codec` StreamHeaderCodec, `Dedup` HlcDeduplicator, `Errors` StreamingErrors, `H` ExchangeHandle, `Inv` StreamingCommandInvoker, `Exe` StreamingCommandExecutor. Tests: `SMT` ExchangeStateMachineTests.Decides (section named), `CT` StreamHeaderCodecTests, `DT` HlcDeduplicatorTests, `ET` StreamingErrorsTests, `AT` ManualAckTrackerTests, `E` StreamingExchangeTests, `P` StreamingProtocolTests, `C` StreamingCancellationTests, `L` StreamingLivenessTests, `A` StreamingAcknowledgementTests, `S` StreamingShortcutTests.

| ADR rule | Code | Test |
| --- | --- | --- |
| Requirements: ≥1 request (empty fails locally), empty response stream, index exposed, concurrent exchanges | `Inv.InvokeStreamingCommandAsync`, `H.ProduceAsync`, `StreamMessageMetadata.Index` | E.EmptyRequestStreamFailsTheInvocationLocally, EmptyResponseStreamCompletes, RequestsAndResponsesFlowWithIndexTimestampsAndMetadata, ConcurrentExchangesStayIndependent |
| Exchange completion: graceful only when both streams closed | `SM` | SMT "Exchange completion"; SM GracefulCompletionReportsNoError, CompletionResolvesByOutcome |
| Invoker: subscribe first, return after first PUBACK, later send errors → `Failed` | `Inv.InvokeStreamingCommandAsync`, `H.SendAsync` | E.RequestsCanReactToResponses, InvocationDoesNotWaitForTheNextRequest, RequestStreamFailureReachesTheExecutor, RejectedPublishFailsTheExchange; P.NoExecutorFailsTheFirstRequest, CallerTokenCancelsTheCall (Q6: before, subscribe, first request), CallerTokenDuringTheFirstPubackCancelsTheExecutor, CanceledCallLeavesNothingBehind, CallTopicTokensOverrideTheDefaults |
| Executor: handler once per exchange; `MaxConcurrentExchanges` → 503 + tombstone; invoker reports `NoAvailableStreamingExecutor` (remote) | `Exe.OnMessageReceivedAsync`, `H.Run`, `H.HoldSlot` | P.ExecutorAnswersUnknownCorrelations (handler count); SMT "busy:" rows; E.BusyExecutorAnswersWithBusyAndFreesTheSlotWhenAnExchangeEnds |
| `__stream` grammar, canonical `<uint>`, direction fields; 32-bit index limit → `Failed` | `Codec.Decode`; `H.Build` (index limit) | CT.DecodesEachForm, MalformedStreamIsBadRequestAboutIndexZero, DirectionFieldsMustMatchTheDirection, FormatsStreamValues; index limit: by inspection, decided (4,294,967,295 entries need a test-only seam) |
| Message properties: `__protVer` (missing → 505), expiry, `__ts`, response topic + `$partition`, payload only on data, no `__apErr`/`$high_priority` | `Codec`, `H.Build` | CT.UnsupportedOrMissingVersionIs505, DataAndControlNeedAValidTimestamp, StatusNeedsNoTimestamp, ControlAndStatusCarryNoPayload, RequestDirectionNeedsAValidResponseTopic, ApplicationErrorFlagIsIgnored; P.MessagesCarryTheRequiredProperties, ExecutorAnswersUnknownCorrelations (statuses carry no `__ts`) |
| Exchange lifetime: terminal ignores all but `Canceled` re-answer; tombstone 2×T | `SM`, `H.OnEnded` | SMT "Statuses from the peer…"; P.ExecutorAnswersUnknownCorrelations, TombstoneIsForgottenAfterTwiceTheExchangeTimeout |
| Unknown correlation (invoker discards; executor data/takeover, `last` 0 → 400, `last` > 0 → 412, `Canceled`, others) | `SM.Begin`, `Exe.OnMessageReceivedAsync`, `Inv.OnMessageReceivedAsync` | SMT "Executor: the message that may begin an exchange"; P.ExecutorAnswersUnknownCorrelations, ExecutorDiscardsAMessageWithoutResponseTopicOrCorrelation, InvokerDiscardsUnknownCorrelations |
| De-duplication, takeover reclaimed watermark (TLA+ fix 4) | `Dedup`, `SM.OnPacket` | DT.ClassifiesEntries, IsNewerThanDataComparesWithTheProducersLatestEntry; SMT "De-duplication", "TLA+ repro 4" |
| Acknowledgement: auto on buffer entry, manual executor-only, ack-all at end, redeliveries | `ManualAckTracker`, `H.Apply`, `H.OnEnded`, `Exe.AutomaticallyAcknowledgeRequests` | AT.Acknowledges; A.ManualAcknowledgementWaitsForTheHandler, RedeliveryOfAHeldEntryIsAcknowledgedWithIt |
| `last` receipt: not surfaced, new data after `last` → 400, repeated `last` ignored | `SM.OnPacket` | SMT "De-duplication" |
| Publishing order, `c:N`, only data waits for PUBACK; executor replies to the latest response topic | `H.SendAsync` (gate), `H.OnMessage` | P.MessagesCarryTheRequiredProperties, ExecutorRepliesToTheLatestResponseTopic; E.ProducerTakesTheNextEntryOnlyAfterThePuback |
| Flow control: pacing, rejected PUBACK → `Failed`, buffer limit, overflow 429, batch pull | `H.ProduceAsync`, `H.Apply`, `SM.Overflow`, `Inv.ExecuteStreamingBatchedAsync` | E.ProducerTakesTheNextEntryOnlyAfterThePuback, RejectedPublishFailsTheExchange, InvokerBufferOverflowEndsTheExchange, ExecutorBufferOverflowEndsTheExchange; S.BatchPullAsksForEachBatchOnceTheCallerTookThePrevious |
| Strict completeness, `[CompleteDelivery]`, `alive` gated by timestamp (TLA+ fix 1), takeover rejected | `SM`, `CompleteDeliveryAttribute` | SMT "Strict completeness", "TLA+ repro 1", "TLA+ repro 3"; P.ReplacementExecutorTakesOverOrRejects; L.RedeliveredAliveDoesNotFailAStrictStream; S.ShortcutAppliesStrictCompleteness |
| Exchange timeout: default, rounding, 4,294,967 s limit, start points, `timeout_length` | `Inv.Durations`, `Exe.Received`, `Codec.Limit`, `H.Start`, `H.Build` | CT.WholeSecondsRoundsUpAndIsNeverZero; P.TimeoutAndExpiryCountDown, TimeoutsAreLimitedToWhatTimersSupport, ExchangeTimeoutEndsBothSidesSilently, TimeoutBeforeTheFirstPubackFailsTheCallWithTheTimeout, WallClockStepDoesNotShortenTheExchange, ExecutorAnswersUnknownCorrelations ("d:0:0", Q4) |
| Message expiry: data default and cap, `last`/status remaining T, `alive` L, never 0, nothing after T | `H.Build` | P.TimeoutAndExpiryCountDown, NonPositiveMessageExpiryFailsTheStream, ExchangeTimeoutEndsBothSidesSilently; L.HeartbeatsKeepAQuietExchangeAlive (`alive` expiry L) |
| Liveness: heartbeats by state, 3×L → 408, reported-progress mode | `SM.NextHeartbeat`, `SM.LivenessTimedOut`, `H.Start`, `H.OnHeartbeatDue`, `H.RestartHeartbeat`, `H.ReportProgress`, `H.LivenessMode` | SMT "Timeouts and liveness"; L.HeartbeatsKeepAQuietExchangeAlive, SilentExecutorEndsTheExchangeWithUnresponsive, SilentInvokerEndsTheExchangeWithUnresponsive, ReportedProgressHoldsHeartbeatsUntilProgress, HeartbeatAfterOwnLastRepeatsItInEitherMode, CancelingReissuesCanceledAndEndsWithoutUnresponsive, LivenessSettingsAreValidated, ExecutorLimitsALongLivenessInterval |
| Cancellation: sending, canceling, receiving (all states), user properties (TLA+ fix 5) | `SM.Cancel`, `SM.OnPacket`, `H.CancelAsync` | SMT "Receiving a cancellation", "Sending a cancellation", "TLA+ repro 5a/5b"; SM CancellationErrorAndReason, OwnCancellationReasonTravelsOnEveryReissue; C.EitherSideCancelsWithAReason, LostAnswerIsRecoveredByReissuing, CancellationTokenStopsOnlyTheWait, CancelingAnEndedExchangeSendsNothing, ReservedReasonIsRejected, NoSubscriberForCanceledEndsTheExchangeAtOnce |
| Error handling: violations, `Failed` (application/execution), status table, unknown code | `Codec.Decode`, `Codec.FailedReply`, `Errors.FromStatus` | CT (violation tests), FailedReplyCarriesTheApplicationErrorHeaders; ET.ReceivedStatusMapsToTheErrorTable; E.ResponseStreamFailureReachesTheInvoker |
| Reporting errors: every row of the table | `Errors` | ET.ReceivedStatusMapsToTheErrorTable, LocalViolationKindMatchesTheRemoteOne, OwnStreamFailureWrapsOnlyNonAkriErrors, PublishFailureNamesTheReasonCodeOrTheException |
| Disconnection: takeover, `no matching subscribers` both directions, session loss | `H.SendAsync`, `Inv`/`Exe.OnSessionLostAsync` | P.ReplacementExecutorTakesOverOrRejects, NoExecutorFailsTheFirstRequest, NoExecutorForALaterRequestEndsTheExchange, NoInvokerEndsTheExecutorsExchange, SessionLossEndsTheExchanges |
| TLA+ repro traces 1, 2, 3, 4, 5a, 5b | `SM`, `Dedup` | SMT "TLA+ repro 1"–"5b"; end to end: L.RedeliveredAliveDoesNotFailAStrictStream (1), P.OrphanedLastIsAnsweredWithIncomplete (2), P.ReplacementExecutorTakesOverOrRejects (3), A.ReclaimedEntryReachesTheTakeoverExecutorOnce (4), C.PeerLastAfterOwnLastCompletesACancelingExchange (5a), C.SimultaneousCancellationIsNotAnswered and UnansweredCancellationEndsCanceledAtTheExchangeTimeout (5b) |
| §2: `IMqttSessionMonitor`, unary `__stream` guards, `__ts` under the gate, shortcuts end early → cancel | `MqttSessionClient`, `CommandInvoker`/`CommandExecutor`, `H.SendAsync`, `Inv.ExecuteStreamingAsync`/`ExecuteStreamingBatchedAsync` | MqttSessionClient_SessionLostNotifiesEveryHandlerOnceWhenOthersFail, StreamPropertyIsNotUserData, StreamingMessageIsIgnoredWithoutTouchingAutoAcknowledge, StreamingMessageWithMatchingCorrelationIsIgnored; P.UnaryAndStreamingEndpointsShareAClientAndTopic, InvokerAndExecutorShareAClient; S.SingleRequestReturnsThePayloads, EndingEarlyCancelsTheExchange, CallerCancellationEndsWithACancellationError, ArgumentsAreCheckedWhenCalled |
| Q5 dispose; receive callback never runs application code | `Inv`/`Exe.DisposeAsyncCore`, `H.OnEnded` (`CancelAsync`) | P.DisposeEndsExchangesLocally, DisposeDuringAnInvocationFailsIt, SlowCancellationCallbackDoesNotBlockTheReceiveLoop, ExecutorHoldsNoLockWhileAnExchangeEnds |
| Live broker: the whole public API against Mosquitto | — | Protocol.IntegrationTests Streaming*.cs (45), three runs in a row |
| Decision 6: a tombstone keeps only its deadline and 2×T timers | `H.Start`, `H.OnEnded` | L.EndedExchangesKeepNoLivenessTimers; P.TombstoneIsForgottenAfterTwiceTheExchangeTimeout |

## Open items

- Unary `CommandInvoker.InvokeCommandAsync` documents that `additionalTopicTokenMap` takes precedence over `TopicTokenMap`, but merges with `TryAdd`, so the default wins (`CommandInvoker.cs:518-524`). Fix and failing tests in #1563 (draft), whose response subscription keeps a token with a default concrete, using the call's value (generated clients pass `invokerClientId` on every call), and wildcards a token only the call supplies, one `+` per level (`west/building22` becomes `+/+`). The streaming invoker does not depend on it. Pre-existing and out of scope: every endpoint wildcards an unresolved token as one `+`, and `MqttTopicProcessor.GetReplacementMap` reads tokens back by position, so a multi-level value only works where it is substituted (Go rejects `/` in token values).
- ADR 25: "a producer whose stream would need a larger index ends it with a `Failed` status". Landed in `ExchangeHandle.Build` without a test, by decision: reaching 4,294,967,295 entries needs a test-only seam or reflection.
- Step 5 simplicity review proposed attaching event handlers in the constructors, as unary does; rejected because §4 forbids it (a throwing `init` setter would leak them).
- Final bugs review proposed a shared endpoint base class (about 110 lines); rejected because a public class cannot derive from an internal one, so it would add public API outside §2.
- `HybridLogicalClock.DecodeFromString` let `ArgumentOutOfRangeException` escape for an out-of-range timestamp segment (for example `__ts = 1e300:0:node`), so `StreamHeaderCodec.Decode` could throw from the receive callback instead of answering 400. Resolved: fixed on `main` in #1564 (4233b71f3); this branch is rebased onto it, and `DataAndControlNeedAValidTimestamp` has out-of-range rows, which throw `ArgumentOutOfRangeException` with the `HybridLogicalClock.cs` from before #1564.

## Closing checks (step 7)

At f80e83d30: the build, Protocol.UnitTests, the three streaming integration runs and the source checks. At e1f5cbdad, which differs only in the shortcut's enumerator-disposal await: Mqtt.UnitTests, Protocol.MetlTests and the full Protocol and Mqtt integration runs. (Hashes after the rebase onto `main`; the commits are unchanged.)

- `dotnet build dotnet/Azure.Iot.Operations.sln`: 0 warnings, 0 errors.
- Protocol.UnitTests 586 passed (2 skipped), Mqtt.UnitTests 172 (1 skipped), Protocol.MetlTests 346 (1 skipped); skips are existing `Skip` attributes.
- Live brokers (Mosquitto on 1883, faultable broker on 1884): Protocol.IntegrationTests 72 passed (2 skipped), both `RPCFaultInjectionTests` passed; Mqtt.IntegrationTests 10 passed; the 44 streaming integration tests passed three runs in a row.
- After the rebase onto `main` (4233b71f3) and the out-of-range `__ts` rows: build 0 warnings; Protocol.UnitTests 597 (2 skipped), Mqtt.UnitTests 172 (1 skipped), Protocol.MetlTests 346 (1 skipped); on Mosquitto, the non-streaming Protocol integration tests 26 (2 skipped; fault injection not run) and the 45 streaming integration tests three runs in a row. `CounterEnvoyTests.StopRpcClientsWithCancellationTokenThrows` failed once in the first non-streaming run (39 s, message not captured) and passed in three runs alone and three full-suite runs after.
- Under `Streaming/`: no `DateTime.UtcNow` or `DateTimeOffset.UtcNow` (and no `GetUtcNow`; time is `TimeProvider` timers and timestamps, stamps the application HLC); no `.Cancel()`; one `Task.Run` (`ExchangeHandle.Run`, the executor's handler); status codes defined once (`StreamHeaderCodec.cs:55-63`); both `TaskCompletionSource`s use `RunContinuationsAsynchronously`; every `await` has `ConfigureAwait(false)`; no internal member is referenced only by tests (86 names scanned).
- Size: 3,321 lines under `Streaming/` with docs (budget about 4,500; no file over 1,000):

| File | Lines |
| --- | ---: |
| StreamingCommandInvoker.cs | 673 |
| ExchangeHandle.cs | 540 |
| ExchangeStateMachine.cs | 457 |
| StreamingCommandExecutor.cs | 419 |
| StreamHeaderCodec.cs | 378 |
| StreamingErrors.cs | 215 |
| StreamEntries.cs | 115 |
| IExchangeHandle.cs | 101 |
| ManualAckTracker.cs | 97 |
| StreamMetadata.cs | 77 |
| HlcDeduplicator.cs | 70 |
| StreamingApplicationException.cs | 46 |
| StreamIncompleteException.cs | 40 |
| StreamOverflowException.cs | 28 |
| NoAvailableStreamingExecutorException.cs | 27 |
| NoAvailableStreamingInvokerException.cs | 22 |
| CompleteDeliveryAttribute.cs | 16 |

## Commits

Subjects, in order (hashes change on rebase).

| Commit | Summary |
| --- | --- |
| ADR 25: RPC streaming spec and TLA+ validation | Spec copied from `maxim/dotnet-rpc-streaming`. |
| Docs: ADR 25 .NET design note | Step 0: design note and traceability skeleton. |
| Docs: record ADR 25 .NET design decisions | Answers to the nine open questions. |
| Add IMqttSessionMonitor and notify each SessionLostAsync handler in isolation | Step 1: shared session-loss event; one failing handler no longer stops the rest. |
| Add the reserved __stream user property | Step 1: `AkriSystemProperties.Stream`, reserved. |
| Make unary command endpoints ignore RPC streaming messages | Step 1: unary guards before `AutoAcknowledge`. |
| Add the RPC streaming header codec, errors and exception types | Step 2: wire format, error table, public exceptions. |
| Reply about index 0 when __stream is unreadable | Step 2 review fix. |
| Docs: record step 1-2 commits and the open HLC decode item | Progress doc. |
| Add the RPC streaming exchange state machine and HLC deduplicator | Step 3: all protocol decisions, TLA+ traces as rows; each fix reverted and its row failed. |
| Address the step 3 reviews of the exchange state machine | Step 3 review: no reply after own `last`; removed `New`, a helper and a dead branch. |
| Add an in-memory MQTT broker and manual time provider for streaming tests | Step 4: copied test infrastructure, unchanged. |
| Add the streaming command invoker and executor | Step 4: handle, endpoints, public entry types; flow control core; 23 behaviors reverted and caught. |
| Docs: record step 3-4 commits and fill the ADR 25 traceability table | Progress doc. |
| Add CancelAsync to the streaming exchange handle | Step 5: cancellation handshake, lost-answer re-issue; TLA+ 5a/5b end to end. |
| Add liveness: heartbeats, the silence timeout and reported progress | Step 5: L and 3×L timers, heartbeats decided under the gate; TLA+ 1 end to end. |
| Add manual acknowledgement of request entries | Step 5: `ManualAckTracker`; TLA+ 4 end to end. |
| Add the single-request and batch-pull invoker shortcuts | Step 5: eager argument checks, early end cancels, consumer-set pace. |
| Add MaxConcurrentExchanges: answer Busy beyond the executor's limit | Step 5: slot freed synchronously by the terminated callback. |
| Docs: record step 5 commits and complete the traceability table | Progress doc. |
| Let the caller's token cancel the wait for the first request | Step 5 review (both): Q6. |
| Remove a status send that never sends | Step 5 review (simplicity): dead `Send` around `PeerUnreachable`. |
| Time out the exchange where a send gives up past the exchange timeout | Step 5 review (bugs): NRE when T passed before the first PUBACK. |
| Answer a zero timeout_length with 400 and keep its tombstone | Step 5 review (bugs): Q4, decision 6. |
| Let a call's topic tokens take precedence over the invoker's defaults | Step 5 review (bugs): documented precedence. |
| Docs: record the step 5 review fixes and open items | Progress doc. |
| End a stream that would need a 32-bit count with Failed | Step 5 review (bugs): ADR index limit; no test, by decision. |
| Fail a call canceled while it subscribes with Cancellation | Step 6: found by the first live run; Q6, decision 2. |
| Add the RPC streaming live-broker integration tests | Step 6: 44 tests, unchanged but one (Q6); three clean runs on Mosquitto. |
| Docs: record step 6 | Progress doc. |
| Subscribe to responses for a call that overrides a default topic token | Final review (both): regression from the token-precedence fix. |
| Measure the remaining exchange time on the monotonic clock | Final review (bugs): wall-clock step stopped sending. |
| Send Canceled when the call is canceled after its first request went out | Final review (bugs): executor ran on until T. |
| Keep a canceled or out-of-range invocation an AkriMqttException | Final review (bugs): decision 2. |
| Run the executor's Begin and Start outside its endpoint lock | Final review (bugs): no callback under a lock. |
| Let the state machine name the heartbeat as the message to send | Final review (simplicity): one enum. |
| Read [CompleteDelivery] where it is needed instead of copying it | Final review (simplicity): one fact, one place. |
| Configure the await of the shortcut's enumerator disposal | Step 7 check: ConfigureAwait on every await. |
| Docs: record step 7 | Progress doc: closing checks and size report. |
| Keep multi-level token values concrete in the response filter | Review of #1563: `+` matches one level; same fix as unary. |
| Wildcard each level of a call's token value in the response filter | #1563: one subscription per depth instead of per value. |
| Keep tokens with a default concrete in the response filter | #1563: never wider than the invoker's defaults (generated clients subscribed to `clients/+`). |
| Add a live-broker test for exchanges sharing a multi-level wildcard | `+/+` on Mosquitto; times out with a single `+`. |
| Test that an out-of-range __ts is a bad request | After the rebase onto #1564: closes the HLC open item. |
