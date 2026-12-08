------------------------ MODULE Adr25Completeness ------------------------
EXTENDS Naturals, Sequences, FiniteSets

\* =========================================================================
\* TLA+ Formal Specification of ADR 25:
\*   - HLC Timestamp De-duplication (per-nodeId latest data timestamp)
\*   - Strict Completeness (d, c:last, c:alive checks + producer nodeId lock)
\*   - Persistent-Session QoS 1 Windowed Redelivery (ReceiveMax >= 2)
\*   - Shared-Subscription Multi-Executor Crash, Unacked Redelivery & Rebalance
\* =========================================================================

CONSTANTS
    MaxReq,             \* Number of request entries Invoker intends to send (>= 1)
    MaxRespPerReq,      \* Responses an executor produces per received request
    InvStrict,          \* BOOLEAN: Invoker RequireCompleteStream
    ExecStrict,         \* BOOLEAN: Executor RequireCompleteStream
    EnableLiveness,     \* BOOLEAN: Liveness heartbeats (alive / post-last repeat)
    AllowReconnectDup,  \* BOOLEAN: Persistent-session TCP reconnect (QoS 1 redelivery)
    AllowMsgLoss,       \* BOOLEAN: Broker message expiry/loss
    AllowExecCrash,     \* BOOLEAN: Executor 1 crash + failover to Executor 2
    AllowGroupRebalance,\* BOOLEAN: Shared-sub membership change moving $partition to E2
    FixAliveCheck,      \* BOOLEAN: Fix 1 - ignore stale QoS 1 redelivered alive heartbeats via HLC ts
    FixOrphanedLast,    \* BOOLEAN: Fix 2 - reject unknown-correlation c:N:last (N>0) with Incomplete
    FixTakeoverDedup    \* BOOLEAN: Fix 4 - separate pre-takeover reclaimed watermark (< firstDataTs)

ExecIds == {"E1", "E2"}
NoNode  == "NONE"

VARIABLES
    \* Invoker state
    invState,           \* "Init", "Active", "Completed", "Failed", "TimedOut"
    invProdIdx,         \* Next request index to send (0..MaxReq)
    invProdClosed,      \* Sent c:MaxReq:last?
    invConsClosed,      \* Received response last?
    invLatestDataTs,    \* [ExecIds -> Nat] latest DATA ts seen per producer nodeId
    invExpIdx,          \* Strict completeness: expected next response index
    invExpNode,         \* Strict completeness: locked producer nodeId ("NONE" or in ExecIds)
    invDelivered,       \* Seq of <<nodeId, idx, ts>> delivered to Invoker app
    invHbCount,         \* Bounded heartbeats sent by Invoker

    \* Broker -> Invoker QoS 1 channel with unacknowledged prefix for persistent reconnect
    respWire,           \* Seq of messages sent by executors
    respNextDeliver,    \* Index in respWire of next message to deliver to Invoker (1..Len+1)
    respAckedUpTo,      \* Index in respWire acknowledged (PUBACKed) by Invoker (0..respNextDeliver-1)
    invReconnected,     \* Bound persistent reconnects to 1 for small finite model

    \* Broker routing & Request queue
    routedExec,         \* Current executor assigned by Maglev hash ("E1" or "E2")
    e1Crashed,          \* BOOLEAN: has E1 crashed?
    reqQueue,           \* Seq of request-direction messages at broker waiting for delivery
    e1UnackedReq,       \* Seq of requests delivered to E1 but NOT PUBACKed before E1 crash

    \* Executor states (indexed by e \in ExecIds)
    execState,          \* [ExecIds -> {"None", "Active", "Completed", "Failed"}]
    execReqsSeen,       \* [ExecIds -> Nat] count of accepted request data entries
    execConsClosed,     \* [ExecIds -> BOOLEAN]
    execProdIdx,        \* [ExecIds -> Nat] next response index to send
    execTargetResp,     \* [ExecIds -> Nat] responses queued to emit from received requests
    execProdClosed,     \* [ExecIds -> BOOLEAN]
    execClock,          \* [ExecIds -> Nat] strictly monotonic HLC counter per executor
    execFirstDataTs,    \* [ExecIds -> Nat] first request DATA ts seen by e (0 = none yet)
    execLatestDataTs,   \* [ExecIds -> Nat] latest request DATA ts >= firstDataTs seen by e
    execReclaimedTs,    \* [ExecIds -> Nat] latest reclaimed pre-takeover DATA ts < firstDataTs
    execExpIdx,         \* [ExecIds -> Nat] strict completeness expected request index
    execDeliveredReqs,  \* [ExecIds -> Set of Nat] request indexes actually processed by e
    execHbCount         \* [ExecIds -> Nat] heartbeats sent by e

vars == <<
    invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs,
    invExpIdx, invExpNode, invDelivered, invHbCount,
    respWire, respNextDeliver, respAckedUpTo, invReconnected,
    routedExec, e1Crashed, reqQueue, e1UnackedReq,
    execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
    execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs,
    execExpIdx, execDeliveredReqs, execHbCount
>>

TerminalStates == {"Completed", "Failed", "TimedOut"}

Msg(kind, cmd, stat, idx, node, ts) ==
    [kind |-> kind, cmd |-> cmd, stat |-> stat, idx |-> idx, node |-> node, ts |-> ts]

Init ==
    /\ invState = "Init"
    /\ invProdIdx = 0
    /\ invProdClosed = FALSE
    /\ invConsClosed = FALSE
    /\ invLatestDataTs = [e \in ExecIds |-> 0]
    /\ invExpIdx = 0
    /\ invExpNode = NoNode
    /\ invDelivered = <<>>
    /\ invHbCount = 0
    /\ respWire = <<>>
    /\ respNextDeliver = 1
    /\ respAckedUpTo = 0
    /\ invReconnected = FALSE
    /\ routedExec = "E1"
    /\ e1Crashed = FALSE
    /\ reqQueue = <<>>
    /\ e1UnackedReq = <<>>
    /\ execState = [e \in ExecIds |-> "None"]
    /\ execReqsSeen = [e \in ExecIds |-> 0]
    /\ execConsClosed = [e \in ExecIds |-> FALSE]
    /\ execProdIdx = [e \in ExecIds |-> 0]
    /\ execTargetResp = [e \in ExecIds |-> 0]
    /\ execProdClosed = [e \in ExecIds |-> FALSE]
    /\ execClock = [e \in ExecIds |-> 0]
    /\ execFirstDataTs = [e \in ExecIds |-> 0]
    /\ execLatestDataTs = [e \in ExecIds |-> 0]
    /\ execReclaimedTs = [e \in ExecIds |-> 0]
    /\ execExpIdx = [e \in ExecIds |-> 0]
    /\ execDeliveredReqs = [e \in ExecIds |-> {}]
    /\ execHbCount = [e \in ExecIds |-> 0]

\* -------------------------------------------------------------------------
\* Invoker Outbound Actions
\* -------------------------------------------------------------------------

InvokerStart ==
    /\ invState = "Init"
    /\ invState' = "Active"
    /\ invProdIdx' = 1
    /\ reqQueue' = Append(reqQueue, Msg("d", "none", "none", 0, "INV", 1))
    /\ UNCHANGED <<invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

InvokerSendData ==
    /\ invState = "Active"
    /\ ~invProdClosed
    /\ invProdIdx < MaxReq
    /\ invProdIdx' = invProdIdx + 1
    /\ reqQueue' = Append(reqQueue, Msg("d", "none", "none", invProdIdx, "INV", invProdIdx + invHbCount + 1))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

InvokerSendLast ==
    /\ invState = "Active"
    /\ ~invProdClosed
    /\ invProdIdx = MaxReq
    /\ invProdClosed' = TRUE
    /\ invState' = IF invConsClosed THEN "Completed" ELSE "Active"
    /\ reqQueue' = Append(reqQueue, Msg("c", "last", "none", invProdIdx, "INV", invProdIdx + invHbCount + 1))
    /\ UNCHANGED <<invProdIdx, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* ADR 25 Liveness: While open -> c:N:alive; after own last -> repeat c:N:last!
InvokerSendHeartbeat ==
    /\ EnableLiveness
    /\ invState = "Active"
    /\ invHbCount < 1
    /\ invHbCount' = invHbCount + 1
    /\ LET ts == invProdIdx + invHbCount + (IF invProdClosed THEN 2 ELSE 1)
           hb == IF invProdClosed
                 THEN Msg("c", "last", "none", invProdIdx, "INV", ts)
                 ELSE Msg("c", "alive", "none", invProdIdx, "INV", ts)
       IN reqQueue' = Append(reqQueue, hb)
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* -------------------------------------------------------------------------
\* Shared Subscription Routing, Crash, Unacked Redelivery, Rebalance
\* -------------------------------------------------------------------------

\* E1 crashes: routing moves to E2; E1 stops forever
CrashE1 ==
    /\ AllowExecCrash
    /\ ~e1Crashed
    /\ execState["E1"] /= "None"
    /\ e1Crashed' = TRUE
    /\ routedExec' = "E2"
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* When E1's session ends after crash, Broker may redeliver E1's unacknowledged QoS 1 request to E2
\* (ADR 25 line 388: "An entry it received but never acknowledged may reach the replacement once the crashed session ends")
RedeliverE1UnackedToQueue ==
    /\ e1Crashed
    /\ Len(e1UnackedReq) > 0
    /\ reqQueue' = Append(reqQueue, Head(e1UnackedReq))
    /\ e1UnackedReq' = Tail(e1UnackedReq)
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* Group membership change (e.g. autoscaling): $partition moves to E2 while E1 is STILL alive!
RebalanceToE2 ==
    /\ AllowGroupRebalance
    /\ ~e1Crashed
    /\ routedExec = "E1"
    /\ execState["E1"] = "Active"
    /\ routedExec' = "E2"
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   e1Crashed, reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* Executor e receives head of reqQueue (holdAck = TRUE simulates manual/unflushed ack on E1 before crash)
ExecutorRecvReq(holdAck) ==
    /\ Len(reqQueue) > 0
    /\ LET e   == routedExec
           msg == Head(reqQueue)
       IN
       /\ (e = "E1" => ~e1Crashed)
       /\ (holdAck => (AllowExecCrash /\ e = "E1" /\ msg.kind = "d" /\ Len(e1UnackedReq) = 0))
       /\ reqQueue' = Tail(reqQueue)
       /\ e1UnackedReq' = IF holdAck THEN Append(e1UnackedReq, msg) ELSE e1UnackedReq
       /\ CASE execState[e] \in TerminalStates ->
               UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>

            [] execState[e] = "None" ->
               CASE msg.kind = "d" ->
                    IF ExecStrict /\ msg.idx /= 0 THEN
                        \* ADR 25 line 356: strict completeness rejects takeover (index > 0)
                        /\ execState' = [execState EXCEPT ![e] = "Failed"]
                        /\ respWire' = Append(respWire, Msg("s", "none", "Incomplete", msg.idx, e, 0))
                        /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs>>
                    ELSE
                        /\ execState' = [execState EXCEPT ![e] = "Active"]
                        /\ execFirstDataTs' = [execFirstDataTs EXCEPT ![e] = msg.ts]
                        /\ execLatestDataTs' = [execLatestDataTs EXCEPT ![e] = msg.ts]
                        /\ execExpIdx' = [execExpIdx EXCEPT ![e] = msg.idx + 1]
                        /\ execReqsSeen' = [execReqsSeen EXCEPT ![e] = IF holdAck THEN 0 ELSE 1]
                        /\ execTargetResp' = [execTargetResp EXCEPT ![e] = IF holdAck THEN 0 ELSE MaxRespPerReq]
                        /\ execDeliveredReqs' = [execDeliveredReqs EXCEPT ![e] = IF holdAck THEN {} ELSE {msg.idx}]
                        /\ UNCHANGED <<execConsClosed, execReclaimedTs, respWire>>

                 [] msg.kind = "c" /\ msg.cmd = "last" ->
                    IF msg.idx = 0 THEN
                        /\ execState' = [execState EXCEPT ![e] = "Failed"]
                        /\ respWire' = Append(respWire, Msg("s", "none", "ProtoErr", 0, e, 0))
                        /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs>>
                    ELSE IF ExecStrict \/ FixOrphanedLast THEN
                        \* Fix 2: An unknown-correlation last (idx > 0) means 0 of N requests reached this executor;
                        \* reject with Incomplete (412) + tombstone rather than invoking handler on 0 entries!
                        /\ execState' = [execState EXCEPT ![e] = "Failed"]
                        /\ respWire' = Append(respWire, Msg("s", "none", "Incomplete", msg.idx, e, 0))
                        /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs>>
                    ELSE
                        \* Old ADR 25 lines 161, 202-204: permissive takeover on last (index > 0) begins exchange
                        \* with request stream ALREADY closed (0 entries delivered to handler!)
                        /\ execState' = [execState EXCEPT ![e] = "Active"]
                        /\ execConsClosed' = [execConsClosed EXCEPT ![e] = TRUE]
                        /\ UNCHANGED <<execReqsSeen, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>

                 [] OTHER ->
                    \* alive or status for unknown correlation: ack and discard
                    UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>

            [] execState[e] = "Active" ->
               CASE msg.kind = "d" ->
                    LET isDup == IF FixTakeoverDedup /\ execFirstDataTs[e] > 0 /\ msg.ts < execFirstDataTs[e]
                                 THEN msg.ts <= execReclaimedTs[e]
                                 ELSE msg.ts <= execLatestDataTs[e]
                        nextFirst  == IF execFirstDataTs[e] = 0 THEN msg.ts ELSE execFirstDataTs[e]
                        nextLatest == IF msg.ts > execLatestDataTs[e] THEN msg.ts ELSE execLatestDataTs[e]
                        nextRecl   == IF FixTakeoverDedup /\ execFirstDataTs[e] > 0 /\ msg.ts < execFirstDataTs[e] /\ msg.ts > execReclaimedTs[e]
                                      THEN msg.ts ELSE execReclaimedTs[e]
                    IN
                    IF isDup THEN
                        UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>
                    ELSE IF execConsClosed[e] THEN
                        IF FixTakeoverDedup /\ execFirstDataTs[e] > 0 /\ msg.ts < execFirstDataTs[e] THEN
                            \* Late pre-takeover request reclaimed after last closed the stream: ignore, not a 400 violation
                            /\ execReclaimedTs' = [execReclaimedTs EXCEPT ![e] = nextRecl]
                            /\ UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execExpIdx, execDeliveredReqs, respWire>>
                        ELSE
                            /\ execState' = [execState EXCEPT ![e] = "Failed"]
                            /\ execFirstDataTs' = [execFirstDataTs EXCEPT ![e] = nextFirst]
                            /\ execLatestDataTs' = [execLatestDataTs EXCEPT ![e] = nextLatest]
                            /\ execReclaimedTs' = [execReclaimedTs EXCEPT ![e] = nextRecl]
                            /\ respWire' = Append(respWire, Msg("s", "none", "ProtoErr", msg.idx, e, 0))
                            /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execExpIdx, execDeliveredReqs>>
                    ELSE IF ExecStrict /\ msg.idx /= execExpIdx[e] THEN
                        /\ execState' = [execState EXCEPT ![e] = "Failed"]
                        /\ execFirstDataTs' = [execFirstDataTs EXCEPT ![e] = nextFirst]
                        /\ execLatestDataTs' = [execLatestDataTs EXCEPT ![e] = nextLatest]
                        /\ execReclaimedTs' = [execReclaimedTs EXCEPT ![e] = nextRecl]
                        /\ respWire' = Append(respWire, Msg("s", "none", "Incomplete", msg.idx, e, 0))
                        /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execExpIdx, execDeliveredReqs>>
                    ELSE
                        /\ execFirstDataTs' = [execFirstDataTs EXCEPT ![e] = nextFirst]
                        /\ execLatestDataTs' = [execLatestDataTs EXCEPT ![e] = nextLatest]
                        /\ execReclaimedTs' = [execReclaimedTs EXCEPT ![e] = nextRecl]
                        /\ execExpIdx' = [execExpIdx EXCEPT ![e] = msg.idx + 1]
                        /\ execReqsSeen' = [execReqsSeen EXCEPT ![e] = IF holdAck THEN @ ELSE @ + 1]
                        /\ execTargetResp' = [execTargetResp EXCEPT ![e] = IF holdAck THEN @ ELSE @ + MaxRespPerReq]
                        /\ execDeliveredReqs' = [execDeliveredReqs EXCEPT ![e] = IF holdAck THEN @ ELSE @ \cup {msg.idx}]
                        /\ UNCHANGED <<execState, execConsClosed, respWire>>

                 [] msg.kind = "c" /\ msg.cmd = "alive" ->
                    IF FixAliveCheck /\ msg.ts <= execLatestDataTs[e] THEN
                        UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>
                    ELSE IF ExecStrict /\ msg.idx /= execExpIdx[e] THEN
                        /\ execState' = [execState EXCEPT ![e] = "Failed"]
                        /\ respWire' = Append(respWire, Msg("s", "none", "Incomplete", msg.idx, e, 0))
                        /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs>>
                    ELSE
                        UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>

                 [] msg.kind = "c" /\ msg.cmd = "last" ->
                    IF ExecStrict /\ msg.idx /= execExpIdx[e] THEN
                        /\ execState' = [execState EXCEPT ![e] = "Failed"]
                        /\ respWire' = Append(respWire, Msg("s", "none", "Incomplete", msg.idx, e, 0))
                        /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs>>
                    ELSE IF execConsClosed[e] THEN
                        UNCHANGED <<execState, execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>
                    ELSE
                        /\ execConsClosed' = [execConsClosed EXCEPT ![e] = TRUE]
                        /\ execState' = [execState EXCEPT ![e] = IF execProdClosed[e] THEN "Completed" ELSE "Active"]
                        /\ UNCHANGED <<execReqsSeen, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>

                 [] msg.kind = "s" ->
                    /\ execState' = [execState EXCEPT ![e] = "Failed"]
                    /\ UNCHANGED <<execReqsSeen, execConsClosed, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, respWire>>
       /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                      respNextDeliver, respAckedUpTo, invReconnected,
                      routedExec, e1Crashed,
                      execProdIdx, execProdClosed, execClock, execHbCount>>

\* -------------------------------------------------------------------------
\* Executor Outbound Actions (Response Data, Heartbeat, Last)
\* -------------------------------------------------------------------------

ExecutorSendData(e) ==
    /\ (e = "E1" => ~e1Crashed)
    /\ execState[e] = "Active"
    /\ ~execProdClosed[e]
    /\ execProdIdx[e] < execTargetResp[e]
    /\ LET ts == execClock[e] + 1
           idx == execProdIdx[e]
       IN
       /\ execClock' = [execClock EXCEPT ![e] = ts]
       /\ execProdIdx' = [execProdIdx EXCEPT ![e] = idx + 1]
       /\ respWire' = Append(respWire, Msg("d", "none", "none", idx, e, ts))
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execTargetResp, execProdClosed, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

ExecutorSendHeartbeat(e) ==
    /\ EnableLiveness
    /\ (e = "E1" => ~e1Crashed)
    /\ execState[e] = "Active"
    /\ execHbCount[e] < 1
    /\ LET ts == execClock[e] + 1
           hb == IF execProdClosed[e]
                 THEN Msg("c", "last", "none", execProdIdx[e], e, ts)
                 ELSE Msg("c", "alive", "none", execProdIdx[e], e, ts)
       IN
       /\ execClock' = [execClock EXCEPT ![e] = ts]
       /\ execHbCount' = [execHbCount EXCEPT ![e] = @ + 1]
       /\ respWire' = Append(respWire, hb)
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp, execProdClosed, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs>>

\* E1 finishes processing & acknowledges held manual-ack request (if it didn't crash first)
AckE1Unacked ==
    /\ ~e1Crashed
    /\ execState["E1"] = "Active"
    /\ Len(e1UnackedReq) > 0
    /\ LET msg == Head(e1UnackedReq)
       IN
       /\ e1UnackedReq' = Tail(e1UnackedReq)
       /\ execReqsSeen' = [execReqsSeen EXCEPT !["E1"] = @ + 1]
       /\ execTargetResp' = [execTargetResp EXCEPT !["E1"] = @ + MaxRespPerReq]
       /\ execDeliveredReqs' = [execDeliveredReqs EXCEPT !["E1"] = @ \cup {msg.idx}]
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, reqQueue,
                   execState, execConsClosed, execProdIdx, execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execHbCount>>

\* Standard handler (`await foreach (var req in requests)`): once request stream closes
\* and all responses for received requests are emitted, handler finishes normally -> SDK sends c:N:last
ExecutorSendLast(e) ==
    /\ (e = "E1" => (~e1Crashed /\ e1UnackedReq = <<>>))
    /\ execState[e] = "Active"
    /\ ~execProdClosed[e]
    /\ execConsClosed[e]
    /\ execProdIdx[e] = execTargetResp[e]
    /\ LET ts == execClock[e] + 1
       IN
       /\ execClock' = [execClock EXCEPT ![e] = ts]
       /\ execProdClosed' = [execProdClosed EXCEPT ![e] = TRUE]
       /\ execState' = [execState EXCEPT ![e] = "Completed"]
       /\ respWire' = Append(respWire, Msg("c", "last", "none", execProdIdx[e], e, ts))
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, reqQueue, e1UnackedReq,
                   execReqsSeen, execConsClosed, execProdIdx, execTargetResp, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* -------------------------------------------------------------------------
\* Invoker Reception, QoS 1 Windowed Ack, & Persistent Session Reconnect
\* -------------------------------------------------------------------------

\* Invoker receives next response-topic packet from Broker (before PUBACK reaches Broker)
InvokerRecvResp ==
    /\ respNextDeliver <= Len(respWire)
    \* MQTT Receive Maximum window of at most 2 unacked messages
    /\ (respNextDeliver - respAckedUpTo) <= 2
    /\ LET msg == respWire[respNextDeliver]
           lockNode == IF invExpNode = NoNode THEN msg.node ELSE invExpNode
       IN
       /\ respNextDeliver' = respNextDeliver + 1
       /\ CASE invState \in TerminalStates \/ invState = "Init" ->
               UNCHANGED <<invState, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, reqQueue>>

            [] invState = "Active" ->
               CASE msg.kind = "d" ->
                    \* 1. De-dup FIRST (ADR 25 lines 170-175): ts <= latestDataTs[msg.node]
                    IF msg.ts <= invLatestDataTs[msg.node] THEN
                        UNCHANGED <<invState, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, reqQueue>>
                    \* 2. Sequencing check: new data after last
                    ELSE IF invConsClosed THEN
                        /\ invState' = "Failed"
                        /\ invLatestDataTs' = [invLatestDataTs EXCEPT ![msg.node] = msg.ts]
                        /\ reqQueue' = Append(reqQueue, Msg("s", "none", "ProtoErr", msg.idx, "INV", 0))
                        /\ UNCHANGED <<invConsClosed, invExpIdx, invExpNode, invDelivered>>
                    \* 3. Strict completeness check (ADR 25 lines 340-349)
                    ELSE IF InvStrict /\ (msg.idx /= invExpIdx \/ msg.node /= lockNode) THEN
                        /\ invState' = "Failed"
                        /\ invLatestDataTs' = [invLatestDataTs EXCEPT ![msg.node] = msg.ts]
                        /\ invExpNode' = lockNode
                        /\ reqQueue' = Append(reqQueue, Msg("s", "none", "Incomplete", msg.idx, "INV", 0))
                        /\ UNCHANGED <<invConsClosed, invExpIdx, invDelivered>>
                    ELSE
                        /\ invLatestDataTs' = [invLatestDataTs EXCEPT ![msg.node] = msg.ts]
                        /\ invExpNode' = lockNode
                        /\ invExpIdx' = msg.idx + 1
                        /\ invDelivered' = Append(invDelivered, <<msg.node, msg.idx, msg.ts>>)
                        /\ UNCHANGED <<invState, invConsClosed, reqQueue>>

                 [] msg.kind = "c" /\ msg.cmd = "alive" ->
                    \* ADR 25 lines 248 & 348: alive is NEVER de-duplicated, and under Strict Completeness
                    \* is "checked like last" (its index must equal expectedIdx and producer must match)!
                    IF FixAliveCheck /\ msg.node = lockNode /\ msg.ts <= invLatestDataTs[msg.node] THEN
                        /\ invExpNode' = IF InvStrict THEN lockNode ELSE invExpNode
                        /\ UNCHANGED <<invState, invConsClosed, invLatestDataTs, invExpIdx, invDelivered, reqQueue>>
                    ELSE IF InvStrict /\ (msg.idx /= invExpIdx \/ msg.node /= lockNode) THEN
                        /\ invState' = "Failed"
                        /\ invExpNode' = lockNode
                        /\ reqQueue' = Append(reqQueue, Msg("s", "none", "Incomplete", msg.idx, "INV", 0))
                        /\ UNCHANGED <<invConsClosed, invLatestDataTs, invExpIdx, invDelivered>>
                    ELSE
                        /\ invExpNode' = IF InvStrict THEN lockNode ELSE invExpNode
                        /\ UNCHANGED <<invState, invConsClosed, invLatestDataTs, invExpIdx, invDelivered, reqQueue>>

                 [] msg.kind = "c" /\ msg.cmd = "last" ->
                    IF InvStrict /\ (msg.idx /= invExpIdx \/ msg.node /= lockNode) THEN
                        /\ invState' = "Failed"
                        /\ invExpNode' = lockNode
                        /\ reqQueue' = Append(reqQueue, Msg("s", "none", "Incomplete", msg.idx, "INV", 0))
                        /\ UNCHANGED <<invConsClosed, invLatestDataTs, invExpIdx, invDelivered>>
                    ELSE IF invConsClosed THEN
                        UNCHANGED <<invState, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, reqQueue>>
                    ELSE
                        /\ invExpNode' = IF InvStrict THEN lockNode ELSE invExpNode
                        /\ invConsClosed' = TRUE
                        /\ invState' = IF invProdClosed THEN "Completed" ELSE "Active"
                        /\ UNCHANGED <<invLatestDataTs, invExpIdx, invDelivered, reqQueue>>

                 [] msg.kind = "s" ->
                    /\ invState' = "Failed"
                    /\ UNCHANGED <<invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, reqQueue>>
       /\ UNCHANGED <<invProdIdx, invProdClosed, invHbCount,
                      respWire, respAckedUpTo, invReconnected,
                      routedExec, e1Crashed, e1UnackedReq,
                      execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                      execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* Broker receives PUBACK for oldest unacknowledged message from Invoker
BrokerReceiveInvokerPubAck ==
    /\ respAckedUpTo < respNextDeliver - 1
    /\ respAckedUpTo' = respAckedUpTo + 1
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, invReconnected,
                   routedExec, e1Crashed, reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* Invoker TCP blip + Persistent Session Reconnect (CleanStart = false):
\* Broker rewinds delivery to first unacknowledged packet (QoS 1 ordered redelivery!)
InvokerPersistentReconnect ==
    /\ AllowReconnectDup
    /\ ~invReconnected
    /\ respAckedUpTo < respNextDeliver - 1
    /\ invReconnected' = TRUE
    /\ respNextDeliver' = respAckedUpTo + 1
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respAckedUpTo,
                   routedExec, e1Crashed, reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

\* Message expiry at Broker on reqQueue or respWire (unreceived message expires)
DropReqMsg(i) ==
    /\ AllowMsgLoss
    /\ i \in 1..Len(reqQueue)
    /\ reqQueue' = SubSeq(reqQueue, 1, i - 1) \o SubSeq(reqQueue, i + 1, Len(reqQueue))
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, respNextDeliver, respAckedUpTo, invReconnected,
                   routedExec, e1Crashed, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

DropRespMsg ==
    /\ AllowMsgLoss
    /\ respNextDeliver <= Len(respWire)
    /\ respAckedUpTo = respNextDeliver - 1
    \* Message expires at broker before first delivery: advance both pointers past it
    /\ respNextDeliver' = respNextDeliver + 1
    /\ respAckedUpTo' = respAckedUpTo + 1
    /\ UNCHANGED <<invState, invProdIdx, invProdClosed, invConsClosed, invLatestDataTs, invExpIdx, invExpNode, invDelivered, invHbCount,
                   respWire, invReconnected,
                   routedExec, e1Crashed, reqQueue, e1UnackedReq,
                   execState, execReqsSeen, execConsClosed, execProdIdx, execTargetResp,
                   execProdClosed, execClock, execFirstDataTs, execLatestDataTs, execReclaimedTs, execExpIdx, execDeliveredReqs, execHbCount>>

Next ==
    \/ InvokerStart
    \/ InvokerSendData
    \/ InvokerSendLast
    \/ InvokerSendHeartbeat
    \/ CrashE1
    \/ RedeliverE1UnackedToQueue
    \/ RebalanceToE2
    \/ ExecutorRecvReq(FALSE)
    \/ ExecutorRecvReq(TRUE)
    \/ AckE1Unacked
    \/ \E e \in ExecIds : ExecutorSendData(e)
    \/ \E e \in ExecIds : ExecutorSendHeartbeat(e)
    \/ \E e \in ExecIds : ExecutorSendLast(e)
    \/ InvokerRecvResp
    \/ BrokerReceiveInvokerPubAck
    \/ InvokerPersistentReconnect
    \/ \E i \in 1..Len(reqQueue) : DropReqMsg(i)
    \/ DropRespMsg

Spec == Init /\ [][Next]_vars

\* =========================================================================
\* Safety Invariants to Check Against ADR 25
\* =========================================================================

\* Invariant 1: De-duplication guarantees NO exact entry <<node, idx, ts>> is ever
\* surfaced twice to the Invoker application!
NoDuplicateAppDelivery ==
    \A i, j \in 1..Len(invDelivered) :
        (i /= j) => (invDelivered[i] /= invDelivered[j])

\* Invariant 1b: Conforming peers NEVER trigger a spurious 400 ProtoErr!
NoSpuriousProtoErr ==
    /\ \A i \in 1..Len(reqQueue) : reqQueue[i].stat /= "ProtoErr"
    /\ \A i \in 1..Len(respWire) : respWire[i].stat /= "ProtoErr"

\* Invariant 2 (Healthy Persistent Reconnect under [CompleteDelivery] + Liveness):
\* When there is NO message loss, NO executor crash, and NO rebalance (only a normal
\* persistent-session TCP reconnect redelivering QoS 1 packets), the exchange MUST NOT fail!
HealthyPersistentReconnectNeverFails ==
    (~AllowMsgLoss /\ ~AllowExecCrash /\ ~AllowGroupRebalance) =>
        (invState /= "Failed" /\ execState["E1"] /= "Failed")

\* Invariant 3 (Strict Completeness End-to-End Guarantee):
\* Whenever Invoker has InvStrict = TRUE and reaches "Completed", Invoker MUST have
\* received all MaxReq * MaxRespPerReq expected responses from a SINGLE executor!
StrictInvokerCompletionIsComplete ==
    (InvStrict /\ invState = "Completed") =>
        /\ Len(invDelivered) = MaxReq * MaxRespPerReq
        /\ \A i \in 1..Len(invDelivered) :
               /\ invDelivered[i][1] = invDelivered[1][1]
               /\ invDelivered[i][2] = i - 1

\* Invariant 4 (Permissive Mode Silent Truncation Check):
\* When No message expires at the broker (~AllowMsgLoss), if Invoker reaches "Completed"
\* gracefully, could Invoker have received FEWER than MaxReq * MaxRespPerReq responses
\* (e.g. silent premature completion caused by post-last heartbeat triggering E2)?
NoSilentTruncationWithoutMsgLoss ==
    (~AllowMsgLoss /\ invState = "Completed") =>
        Len(invDelivered) >= MaxReq * MaxRespPerReq

\* Invariant 5 (Shared-Sub Unacked Redelivery Check):
\* While the request stream is still open (~invProdClosed), if no message expired at the broker
\* and E1's unacked request was redelivered to E2, EVERY sent request 0..(invProdIdx-1) is
\* delivered (never silently dropped by latestDataTs)!
NoUnackedRequestSilentlyDropped ==
    (~AllowMsgLoss /\ ~ExecStrict /\ ~invProdClosed /\ reqQueue = <<>> /\ e1UnackedReq = <<>>
     /\ execState["E1"] /= "Failed" /\ execState["E2"] /= "Failed") =>
        \A r \in 0..(invProdIdx - 1) :
            r \in (execDeliveredReqs["E1"] \cup execDeliveredReqs["E2"])

=============================================================================
