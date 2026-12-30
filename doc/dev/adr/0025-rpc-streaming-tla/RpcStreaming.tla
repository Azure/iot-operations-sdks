---------------------------- MODULE RpcStreaming ----------------------------
\* One exchange of ADR 25 (RPC streaming): an invoker, one or more executors that
\* share a subscription, and an MQTT broker that can delay, repeat, or lose messages.
\*
\* Rules are named after the ADR section they come from. What the model leaves out
\* is listed in ../0025-rpc-streaming-tla-validation.md.
EXTENDS Naturals, Sequences, FiniteSets

CONSTANTS
    Execs,                      \* executors that share the subscription, e.g. {"e1", "e2"}
    MaxReq, MaxResp,            \* most entries in the request and the response stream
    StrictInv, StrictExec,      \* completeness check, per consumer
    Liveness, MaxBeats,         \* liveness on, and most heartbeats per side
    MaxReconnect,               \* most reconnects with a surviving session
    MaxLoss,                    \* most messages the broker loses (expiry, full queue)
    MaxCrash,                   \* most crashes, of either side
    MaxRebalance,               \* most reassignments between healthy executors
    ExecutorEndsLast,           \* the executor sends `last` only after the invoker's
    AllowCancel, AllowFail, AllowOverflow, AllowBusy, AllowTimeout

Inv      == "inv"
None     == "none"
Sides    == {Inv} \cup Execs
InvId    == 100                 \* the invoker's producer ID; executors use 1, 2, ...

Running  == {"active", "canceling"}
\* "answered" is canceled after answering the peer; "canceled" is every other canceled state.
Ended    == {"completed", "answered", "canceled", "failed", "timedout"}

VARIABLES
    n,          \* per side: protocol state (see Blank)
    sess,       \* per side: MQTT session: live, kept (its owner crashed), or ended
    q,          \* per side: messages the broker still has to deliver to it
    fl,         \* per side: delivered, but the broker has not seen the acknowledgement
    out,        \* per side: published, but the side has not seen the PUBACK
    route,      \* executor that receives the exchange's requests ($partition affinity)
    runs,       \* how many times an executor began the exchange
    left,       \* how many faults of each kind may still happen
    faulty,     \* whether a message was lost, a side crashed, or the route changed
    errs        \* status codes sent so far

vars == <<n, sess, q, fl, out, route, runs, left, faulty, errs>>

Blank == [st     |-> None,      \* state of the exchange on this side
          id     |-> 0,         \* its producer ID
          sent   |-> 0,         \* entries it has sent
          last   |-> FALSE,     \* whether it has sent `last`
          seen   |-> 0,         \* highest index received, plus one
          closed |-> FALSE,     \* whether it has received the peer's `last`
          prod   |-> 0,         \* producer ID of the stream it consumes
          got    |-> <<>>,      \* indexes delivered to the application
          beats  |-> 0,         \* heartbeats sent
          asked  |-> FALSE]     \* whether its application canceled

Msg(kind, num, producer) == [k |-> kind, n |-> num, p |-> producer, c |-> ""]
Status(code)             == [k |-> "status", n |-> 0, p |-> 0, c |-> code]
Nothing                  == <<>>

Max(s)    == IF s = Inv THEN MaxReq ELSE MaxResp
Strict(s) == IF s = Inv THEN StrictInv ELSE StrictExec

\* Acknowledgements matter only while a reconnect or a crash can still cause a
\* redelivery. After that, they count as immediate, which keeps the model small.
TrackOut(l)       == l.reconnect > 0
TrackFl(l)        == l.reconnect > 0 \/ l.crash > 0
KeepIf(needed, f) == IF needed THEN f ELSE [s \in Sides |-> <<>>]

-----------------------------------------------------------------------------
\* Topics and routing; No matching subscribers

Dest(s)      == IF s = Inv THEN route ELSE Inv
Reachable(s) == IF s = Inv THEN route # None ELSE sess[Inv] # "ended"

\* The broker answered `no matching subscribers`: a running exchange ends at once.
Unreachable(r) ==
    [r EXCEPT !.st = CASE @ = "active"    -> "failed"
                       [] @ = "canceling" -> "canceled"
                       [] OTHER           -> @]

\* Side s changes to r and publishes ms (at most one message); base is q before that.
Commit(s, r, ms, base) ==
    LET ok == ms # Nothing /\ Reachable(s) IN
    /\ n'    = [n EXCEPT ![s] = IF ms # Nothing /\ ~ok THEN Unreachable(r) ELSE r]
    /\ q'    = IF ok THEN [base EXCEPT ![Dest(s)] = @ \o ms] ELSE base
    /\ out'  = IF ok /\ TrackOut(left) THEN [out EXCEPT ![s] = @ \o ms] ELSE out
    /\ errs' = errs \cup {ms[i].c : i \in {j \in DOMAIN ms : ms[j].k = "status"}}

-----------------------------------------------------------------------------
\* Receiving. Each operator returns the possible <<new state, messages to send>>.

End(r, state)    == [r EXCEPT !.st = state]
Ignore(r)        == {<<r, Nothing>>}
Reject(r, code)  == {<<End(r, "failed"), <<Status(code)>>>>}

\* Producing and consuming: the order of checks for data and control messages.
OnStream(s, r0, m) ==
    LET r == [r0 EXCEPT !.prod = IF @ = 0 THEN m.p ELSE @] IN
    IF r.prod # m.p THEN Reject(r, "Conflict")
    ELSE CASE m.k = "first" -> Ignore(r)
           [] m.k = "data" ->
                IF m.n < r.seen THEN Ignore(r)
                ELSE IF r.closed THEN Reject(r, "Violation")
                ELSE IF Strict(s) /\ m.n # r.seen THEN Reject(r, "Incomplete")
                ELSE {<<[r EXCEPT !.seen = m.n + 1, !.got = Append(@, m.n)], Nothing>>}
                     \cup (IF AllowOverflow THEN Reject(r, "Overflow") ELSE {})
           [] m.k = "last" ->
                IF r.closed THEN Ignore(r)
                ELSE IF Strict(s) /\ m.n # r.seen THEN Reject(r, "Incomplete")
                ELSE {<<[r EXCEPT !.closed = TRUE,
                                  !.st = IF r.last THEN "completed" ELSE @], Nothing>>}
           [] m.k = "alive" ->
                IF Strict(s) /\ m.n > r.seen THEN Reject(r, "Incomplete") ELSE Ignore(r)

IsCanceled(m) == m.k = "status" /\ m.c = "Canceled"
Answer(r)     == {<<End(r, "answered"), <<Status("Canceled")>>>>}

\* Unknown correlation: an executor without state for the exchange.
OnUnknown(r, m) ==
    CASE m.k = "first" ->
            {<<[r EXCEPT !.st = "active", !.id = runs + 1, !.prod = m.p], Nothing>>}
            \cup (IF AllowBusy THEN Reject(r, "Busy") ELSE {})
      [] m.k \in {"data", "last"} -> Reject(r, "Incomplete")
      [] IsCanceled(m)            -> Answer(r)
      [] OTHER                    -> Ignore(r)

\* Status codes; Receiving a cancellation; what ends the wait of a canceling side.
React(s, r, m) ==
    CASE r.st = "active" ->
            IF IsCanceled(m) THEN Answer(r)
            ELSE IF m.k = "status" THEN {<<End(r, "failed"), Nothing>>}
            ELSE OnStream(s, r, m)
      [] r.st = "canceling" ->
            IF m.k = "status" \/ (m.k = "last" /\ r.last)
            THEN {<<End(r, "canceled"), Nothing>>} ELSE Ignore(r)
      [] r.st = "answered" -> IF IsCanceled(m) THEN Answer(r) ELSE Ignore(r)
      [] r.st = None       -> OnUnknown(r, m)
      [] OTHER             -> Ignore(r)

Receive(s) ==
    /\ sess[s] = "live" /\ q[s] # <<>>
    /\ LET m == Head(q[s]) IN
       \E x \in React(s, n[s], m) :
          /\ Commit(s, x[1], x[2], [q EXCEPT ![s] = Tail(@)])
          /\ fl'   = IF TrackFl(left) THEN [fl EXCEPT ![s] = Append(@, m)] ELSE fl
          /\ runs' = IF n[s].st = None /\ x[1].st = "active" THEN runs + 1 ELSE runs
    /\ UNCHANGED <<sess, route, left, faulty>>

-----------------------------------------------------------------------------
\* Sending

Send(s, r, m) ==
    /\ Commit(s, r, <<m>>, q)
    /\ UNCHANGED <<sess, fl, route, runs, left, faulty>>

InvokerStart ==
    /\ n[Inv].st = None
    /\ Send(Inv, [n[Inv] EXCEPT !.st = "active", !.id = InvId], Msg("first", 0, InvId))

\* Producer pacing: data waits until the broker has accepted the previous message.
SendData(s) ==
    /\ n[s].st = "active" /\ ~n[s].last /\ n[s].sent < Max(s) /\ out[s] = <<>>
    /\ Send(s, [n[s] EXCEPT !.sent = @ + 1], Msg("data", n[s].sent, n[s].id))

SendLast(s) ==
    /\ n[s].st = "active" /\ ~n[s].last
    /\ ExecutorEndsLast /\ s # Inv => n[s].closed
    /\ Send(s, [n[s] EXCEPT !.last = TRUE,
                            !.st = IF n[s].closed THEN "completed" ELSE @],
            Msg("last", n[s].sent, n[s].id))

SendFailed(s) ==
    /\ AllowFail /\ n[s].st = "active" /\ ~n[s].last
    /\ Send(s, End(n[s], "failed"), Status("Failed"))

Cancel(s) ==
    /\ AllowCancel /\ n[s].st = "active"
    /\ Send(s, [n[s] EXCEPT !.st = "canceling", !.asked = TRUE], Status("Canceled"))

\* Liveness: which heartbeat a side sends depends on its state.
Heartbeat(s) ==
    /\ Liveness /\ n[s].st \in Running /\ n[s].beats < MaxBeats
    /\ Send(s, [n[s] EXCEPT !.beats = @ + 1],
            IF n[s].st = "canceling" THEN Status("Canceled")
            ELSE Msg(IF n[s].last THEN "last" ELSE "alive", n[s].sent, n[s].id))

\* A timer may fire at any moment. That allows more than real clocks do, so what
\* holds here also holds with them.
ExchangeTimeout(s) ==
    /\ AllowTimeout /\ n[s].st \in Running
    /\ n' = [n EXCEPT ![s] = End(@, IF @.st = "canceling" THEN "canceled" ELSE "timedout")]
    /\ UNCHANGED <<sess, q, fl, out, route, runs, left, faulty, errs>>

LivenessTimeout(s) ==
    /\ AllowTimeout /\ Liveness /\ n[s].st = "active"
    /\ Send(s, End(n[s], "timedout"), Status("Unresponsive"))

-----------------------------------------------------------------------------
\* The broker and the network

AckReachesBroker(s) ==
    /\ fl[s] # <<>>
    /\ fl' = [fl EXCEPT ![s] = Tail(@)]
    /\ UNCHANGED <<n, sess, q, out, route, runs, left, faulty, errs>>

PubAckArrives(s) ==
    /\ out[s] # <<>>
    /\ out' = [out EXCEPT ![s] = Tail(@)]
    /\ UNCHANGED <<n, sess, q, fl, route, runs, left, faulty, errs>>

\* The session survived: the broker delivers unacknowledged messages again, and the
\* side publishes again what it has no PUBACK for, both in their original order.
Reconnect(s) ==
    /\ left.reconnect > 0 /\ sess[s] = "live"
    /\ fl[s] # <<>> \/ out[s] # <<>>
    /\ left' = [left EXCEPT !.reconnect = @ - 1]
    /\ LET q1 == [q EXCEPT ![s] = fl[s] \o @] IN
       q' = IF Reachable(s) THEN [q1 EXCEPT ![Dest(s)] = @ \o out[s]] ELSE q1
    /\ fl'  = KeepIf(TrackFl(left'), [fl EXCEPT ![s] = <<>>])
    /\ out' = KeepIf(TrackOut(left'), out)
    /\ UNCHANGED <<n, sess, route, runs, faulty, errs>>

Lose(s) ==
    /\ left.loss > 0
    /\ \E i \in DOMAIN q[s] :
          q' = [q EXCEPT ![s] = SubSeq(@, 1, i - 1) \o SubSeq(@, i + 1, Len(@))]
    /\ left' = [left EXCEPT !.loss = @ - 1]
    /\ faulty' = TRUE
    /\ UNCHANGED <<n, sess, fl, out, route, runs, errs>>

\* The session of s ends. Another executor may get what s had not acknowledged.
SessionEnds(s) ==
    LET others == {e \in Execs \ {s} : sess[e] # "ended"}
        rest   == fl[s] \o q[s]
        empty  == [q EXCEPT ![s] = <<>>]
    IN
    /\ sess' = [sess EXCEPT ![s] = "ended"]
    /\ fl'   = KeepIf(TrackFl(left'), [fl EXCEPT ![s] = <<>>])
    /\ IF s = Inv \/ route # s THEN route' = route /\ q' = empty
       ELSE IF others = {} THEN route' = None /\ q' = empty
       ELSE \E e \in others :
              /\ route' = e
              /\ q' \in {empty, [empty EXCEPT ![e] = @ \o rest]}

Crash(s) ==
    /\ left.crash > 0 /\ n[s].st \in Running
    /\ left'   = [left EXCEPT !.crash = @ - 1]
    /\ faulty' = TRUE
    /\ n'      = [n EXCEPT ![s] = [Blank EXCEPT !.st = "crashed"]]
    /\ out'    = [out EXCEPT ![s] = <<>>]
    /\ \/ SessionEnds(s)
       \/ /\ sess' = [sess EXCEPT ![s] = "kept"]
          /\ q'    = [q EXCEPT ![s] = fl[s] \o @]
          /\ fl'   = KeepIf(TrackFl(left'), [fl EXCEPT ![s] = <<>>])
          /\ UNCHANGED route
    /\ UNCHANGED <<runs, errs>>

KeptSessionEnds(s) ==
    /\ sess[s] = "kept"
    /\ UNCHANGED <<n, out, runs, left, faulty, errs>>
    /\ SessionEnds(s)

\* A restarted executor has no state for the exchange. If it needs a new session, it
\* joins the shared subscription again, which may change the route.
Restart(e) ==
    /\ n[e].st = "crashed"
    /\ n'     = [n EXCEPT ![e] = Blank]
    /\ sess'  = [sess EXCEPT ![e] = "live"]
    /\ route' \in IF sess[e] = "kept" THEN {route}
                  ELSE IF route = None THEN {e} ELSE {route, e}
    /\ UNCHANGED <<q, fl, out, runs, left, faulty, errs>>

Rebalance ==
    /\ left.rebalance > 0 /\ route # None
    /\ \E e \in {x \in Execs \ {route} : sess[x] = "live"} : route' = e
    /\ left'   = [left EXCEPT !.rebalance = @ - 1]
    /\ faulty' = TRUE
    /\ UNCHANGED <<n, sess, q, fl, out, runs, errs>>

-----------------------------------------------------------------------------
Init ==
    /\ n      = [s \in Sides |-> Blank]
    /\ sess   = [s \in Sides |-> "live"]
    /\ q      = [s \in Sides |-> <<>>]
    /\ fl     = [s \in Sides |-> <<>>]
    /\ out    = [s \in Sides |-> <<>>]
    /\ route  = CHOOSE e \in Execs : TRUE
    /\ runs   = 0
    /\ left   = [reconnect |-> MaxReconnect, loss |-> MaxLoss,
                 crash |-> MaxCrash, rebalance |-> MaxRebalance]
    /\ faulty = FALSE
    /\ errs   = {}

Next ==
    \/ InvokerStart
    \/ Rebalance
    \/ \E e \in Execs : Restart(e)
    \/ \E s \in Sides :
          \/ Receive(s) \/ SendData(s) \/ SendLast(s) \/ SendFailed(s) \/ Cancel(s)
          \/ Heartbeat(s) \/ ExchangeTimeout(s) \/ LivenessTimeout(s)
          \/ AckReachesBroker(s) \/ PubAckArrives(s) \/ Reconnect(s) \/ Lose(s)
          \/ Crash(s) \/ KeptSessionEnds(s)

\* What must happen eventually: messages are delivered and acknowledged, applications
\* finish their streams, and exchange timeouts fire. Faults never have to happen.
Fairness ==
    /\ WF_vars(InvokerStart)
    /\ \A s \in Sides :
          /\ WF_vars(Receive(s)) /\ WF_vars(SendLast(s)) /\ WF_vars(ExchangeTimeout(s))
          /\ WF_vars(AckReachesBroker(s)) /\ WF_vars(PubAckArrives(s))

Spec     == Init /\ [][Next]_vars
FairSpec == Spec /\ Fairness

-----------------------------------------------------------------------------
\* Properties

TypeOK ==
    /\ \A s \in Sides :
          /\ n[s].st \in {None, "crashed"} \cup Running \cup Ended
          /\ n[s].sent \in 0..Max(s)
          /\ sess[s] \in {"live", "kept", "ended"}
    /\ route \in Execs \cup {None}
    /\ route # None => sess[route] # "ended"

\* No entry reaches the application twice or out of order.
InOrderWithoutDuplicates ==
    \A s \in Sides : \A i, j \in DOMAIN n[s].got : i < j => n[s].got[i] < n[s].got[j]

\* With the completeness check on, the delivered entries have no gaps.
StrictStreamHasNoGaps ==
    \A s \in Sides : Strict(s) =>
        \A i \in DOMAIN n[s].got : n[s].got[i] = i - 1

\* Redeliveries alone never end an exchange with an error.
NoFalseAlarm == ~faulty => errs \cap {"Incomplete", "Conflict", "Violation"} = {}

\* A side whose application canceled ends as canceled, whatever the peer does.
CancelEndsCanceled ==
    \A s \in Sides : n[s].asked => n[s].st \in {"canceling", "canceled"}

\* The exchange runs twice only after a crash or a changed route.
BeginsOnceWithoutFaults == ~faulty => runs <= 1

\* With the completeness check on, a side that reports success has received every entry
\* its peer sent. Not for scenarios with crashes, which erase what the peer sent.
SuccessMeansAllReceived ==
    \A s \in Sides : (Strict(s) /\ n[s].st = "completed") =>
        \E p \in (IF s = Inv THEN Execs ELSE {Inv}) : Len(n[s].got) = n[p].sent

\* Stronger, and not promised by the ADR: when the invoker reports success, every
\* request has arrived as well.
SuccessMeansNothingMissing ==
    (StrictInv /\ StrictExec /\ n[Inv].st = "completed") =>
        \E e \in Execs : Len(n[e].got) = n[Inv].sent

\* An ended side never changes again.
EndedIsFinal ==
    [][\A s \in Sides : n[s].st \in Ended => n'[s].st = n[s].st]_vars

Done == n[Inv].st # None /\ \A s \in Sides : n[s].st \notin Running

EventuallyDone == <>[]Done

\* No endless exchange of `Canceled` answers.
EventuallyQuiet == <>[](\A s \in Sides : sess[s] = "live" => q[s] = <<>>)

\* Without faults, timeouts, cancellation, or failures, both sides complete.
EventuallyCompleted ==
    <>(n[Inv].st = "completed" /\ \E e \in Execs : n[e].st = "completed")
=============================================================================
