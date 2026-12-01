------------------------- MODULE Adr25Lifecycle -------------------------
EXTENDS Naturals, Sequences, FiniteSets

\* =========================================================================
\* TLA+ Formal Specification of ADR 25: RPC Streaming (Core Lifecycle)
\*
\* Models:
\*   - Invoker & Executor bidirectional streams (d, c:last, c:alive, s:stat)
\*   - Graceful completion (requires BOTH streams closed)
\*   - Cancellation handshake (499), Canceling state, re-issue, tombstones
\*   - Stream failure (500), Buffer overflow (429), Protocol error (400),
\*     Incomplete (412) on orphaned unknown-correlation last
\*   - Liveness heartbeats & Unresponsive (408) + Exchange timeouts
\*   - MQTT per-topic FIFO ordering, message expiry (loss), QoS 1 redelivery
\* =========================================================================

CONSTANTS
    MaxReqData,                     \* Max request data entries invoker may send (>= 1)
    MaxRespData,                    \* Max response data entries executor may send (>= 0)
    MaxReissues,                    \* Bound on heartbeat / cancel re-issues for finite state space
    MaxDups,                        \* Bound on QoS 1 duplicate deliveries
    AllowMsgLoss,                   \* BOOLEAN: can queued messages be dropped at broker?
    AllowTimeouts,                  \* BOOLEAN: can local exchange/liveness timeouts fire?
    BufferLimit,                    \* Consumer buffer capacity (>= 1)
    CancelingCompletesOnBothClosed, \* BOOLEAN (Fix 5a): Canceling -> Completed when both streams closed
    ControlUsesExchangeExpiry,      \* BOOLEAN (Fix 5a): last & status use remaining exchange timeout
    FixOrphanedLast                 \* BOOLEAN (Fix 2): reject unknown-correlation c:N:last (N>0) with 412

VARIABLES
    invState,       \* "Init", "Active", "Canceling", "Completed", "CanceledByPeer", "CanceledOwn", "Failed", "TimedOut"
    invProdClosed,  \* BOOLEAN: invoker sent c:N:last
    invConsClosed,  \* BOOLEAN: invoker received c:M:last
    invProdIdx,     \* Next request data index to send
    invSeenMaxTs,   \* Highest data ts received from executor (0 = none)
    invBufCount,    \* Unconsumed entries in invoker's buffer
    invReissues,    \* Count of heartbeats / cancel re-issues sent by invoker

    execState,      \* "None", "Active", "Canceling", "Completed", "CanceledByPeer", "CanceledOwn", "Failed", "TimedOut"
    execProdClosed, \* BOOLEAN: executor sent c:M:last
    execConsClosed, \* BOOLEAN: executor received c:N:last
    execProdIdx,    \* Next response data index to send
    execSeenMaxTs,  \* Highest data ts received from invoker (0 = none)
    execBufCount,   \* Unconsumed entries in executor's buffer
    execReissues,   \* Count of heartbeats / cancel re-issues sent by executor

    reqChan,        \* Seq of messages in flight Invoker -> Executor
    respChan,       \* Seq of messages in flight Executor -> Invoker
    dupCount        \* Total QoS 1 redeliveries injected so far

vars == <<
    invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
    execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
    reqChan, respChan, dupCount
>>

TerminalStates == {"Completed", "CanceledByPeer", "CanceledOwn", "Failed", "TimedOut"}
IsTerminal(s) == s \in TerminalStates

\* Message constructors matching ADR 25 __stream forms
DataMsg(idx, ts)    == [kind |-> "d", idx |-> idx, ts |-> ts, cmd |-> "none", stat |-> "none"]
ControlMsg(idx, w)  == [kind |-> "c", idx |-> idx, ts |-> 0,  cmd |-> w,      stat |-> "none"]
StatusMsg(idx, st)  == [kind |-> "s", idx |-> idx, ts |-> 0,  cmd |-> "none", stat |-> st]

Init ==
    /\ invState = "Init"
    /\ invProdClosed = FALSE
    /\ invConsClosed = FALSE
    /\ invProdIdx = 0
    /\ invSeenMaxTs = 0
    /\ invBufCount = 0
    /\ invReissues = 0
    /\ execState = "None"
    /\ execProdClosed = FALSE
    /\ execConsClosed = FALSE
    /\ execProdIdx = 0
    /\ execSeenMaxTs = 0
    /\ execBufCount = 0
    /\ execReissues = 0
    /\ reqChan = <<>>
    /\ respChan = <<>>
    /\ dupCount = 0

\* -------------------------------------------------------------------------
\* Invoker Establishment & Outbound Actions
\* -------------------------------------------------------------------------

InvokerStart ==
    /\ invState = "Init"
    /\ MaxReqData >= 1
    /\ invState' = "Active"
    /\ invProdIdx' = 1
    /\ reqChan' = Append(reqChan, DataMsg(0, 1))
    /\ UNCHANGED <<invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

InvokerSendData ==
    /\ invState = "Active"
    /\ ~invProdClosed
    /\ invProdIdx < MaxReqData
    /\ invProdIdx' = invProdIdx + 1
    /\ reqChan' = Append(reqChan, DataMsg(invProdIdx, invProdIdx + 1))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

InvokerSendLast ==
    /\ invState = "Active"
    /\ ~invProdClosed
    /\ invProdIdx >= 1
    /\ invProdClosed' = TRUE
    /\ invState' = IF invConsClosed THEN "Completed" ELSE "Active"
    /\ reqChan' = Append(reqChan, ControlMsg(invProdIdx, "last"))
    /\ UNCHANGED <<invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

InvokerSendFailed ==
    /\ invState = "Active"
    /\ ~invProdClosed
    /\ invState' = "Failed"
    /\ reqChan' = Append(reqChan, StatusMsg(0, "Failed"))
    /\ UNCHANGED <<invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

InvokerInitiateCancel ==
    /\ invState = "Active"
    /\ invState' = "Canceling"
    /\ reqChan' = Append(reqChan, StatusMsg(0, "Canceled"))
    /\ UNCHANGED <<invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

InvokerHeartbeatOrReissue ==
    /\ invState \in {"Active", "Canceling"}
    /\ invReissues < MaxReissues
    /\ invReissues' = invReissues + 1
    /\ LET hb == IF invState = "Canceling" THEN StatusMsg(0, "Canceled")
                 ELSE IF invProdClosed THEN ControlMsg(invProdIdx, "last")
                 ELSE ControlMsg(invProdIdx, "alive")
       IN reqChan' = Append(reqChan, hb)
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

InvokerAppConsume ==
    /\ invBufCount > 0
    /\ invBufCount' = invBufCount - 1
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, respChan, dupCount>>

InvokerExchangeTimeout ==
    /\ AllowTimeouts
    /\ invState \in {"Active", "Canceling"}
    /\ invState' = IF invState = "Canceling" THEN "CanceledOwn" ELSE "TimedOut"
    /\ UNCHANGED <<invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, respChan, dupCount>>

InvokerLivenessTimeout ==
    /\ AllowTimeouts
    /\ invState \in {"Active", "Canceling"}
    /\ reqChan' = IF invState = "Active"
                  THEN Append(reqChan, StatusMsg(0, "Unresponsive"))
                  ELSE reqChan
    /\ invState' = IF invState = "Canceling" THEN "CanceledOwn" ELSE "TimedOut"
    /\ UNCHANGED <<invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

\* -------------------------------------------------------------------------
\* Executor Outbound & Timeout Actions
\* -------------------------------------------------------------------------

ExecutorSendData ==
    /\ execState = "Active"
    /\ ~execProdClosed
    /\ execProdIdx < MaxRespData
    /\ execProdIdx' = execProdIdx + 1
    /\ respChan' = Append(respChan, DataMsg(execProdIdx, execProdIdx + 1))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, dupCount>>

ExecutorSendLast ==
    /\ execState = "Active"
    /\ ~execProdClosed
    /\ execProdClosed' = TRUE
    /\ execState' = IF execConsClosed THEN "Completed" ELSE "Active"
    /\ respChan' = Append(respChan, ControlMsg(execProdIdx, "last"))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, dupCount>>

ExecutorSendFailed ==
    /\ execState = "Active"
    /\ ~execProdClosed
    /\ execState' = "Failed"
    /\ respChan' = Append(respChan, StatusMsg(0, "Failed"))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, dupCount>>

ExecutorInitiateCancel ==
    /\ execState = "Active"
    /\ execState' = "Canceling"
    /\ respChan' = Append(respChan, StatusMsg(0, "Canceled"))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, dupCount>>

ExecutorHeartbeatOrReissue ==
    /\ execState \in {"Active", "Canceling"}
    /\ execReissues < MaxReissues
    /\ execReissues' = execReissues + 1
    /\ LET hb == IF execState = "Canceling" THEN StatusMsg(0, "Canceled")
                 ELSE IF execProdClosed THEN ControlMsg(execProdIdx, "last")
                 ELSE ControlMsg(execProdIdx, "alive")
       IN respChan' = Append(respChan, hb)
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount,
                   reqChan, dupCount>>

ExecutorAppConsume ==
    /\ execBufCount > 0
    /\ execBufCount' = execBufCount - 1
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execReissues,
                   reqChan, respChan, dupCount>>

ExecutorExchangeTimeout ==
    /\ AllowTimeouts
    /\ execState \in {"Active", "Canceling"}
    /\ execState' = IF execState = "Canceling" THEN "CanceledOwn" ELSE "TimedOut"
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, respChan, dupCount>>

ExecutorLivenessTimeout ==
    /\ AllowTimeouts
    /\ execState \in {"Active", "Canceling"}
    /\ respChan' = IF execState = "Active"
                   THEN Append(respChan, StatusMsg(0, "Unresponsive"))
                   ELSE respChan
    /\ execState' = IF execState = "Canceling" THEN "CanceledOwn" ELSE "TimedOut"
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, dupCount>>

\* -------------------------------------------------------------------------
\* Message Reception Logic (ADR 25 + Diagram 9)
\* -------------------------------------------------------------------------

ExecutorRecv(consume) ==
    /\ Len(reqChan) > 0
    /\ (~consume => dupCount < MaxDups)
    /\ LET msg == Head(reqChan)
           nextReq == IF consume THEN Tail(reqChan) ELSE reqChan
       IN
       /\ reqChan' = nextReq
       /\ dupCount' = IF consume THEN dupCount ELSE dupCount + 1
       /\ CASE execState = "None" ->
               CASE msg.kind = "d" ->
                    IF BufferLimit < 1 THEN
                        /\ execState' = "Failed"
                        /\ execProdClosed' = FALSE
                        /\ execConsClosed' = FALSE
                        /\ execSeenMaxTs' = msg.ts
                        /\ execBufCount' = 0
                        /\ respChan' = Append(respChan, StatusMsg(msg.idx, "Overflow"))
                    ELSE
                        /\ execState' = "Active"
                        /\ execProdClosed' = FALSE
                        /\ execConsClosed' = FALSE
                        /\ execSeenMaxTs' = msg.ts
                        /\ execBufCount' = 1
                        /\ UNCHANGED respChan
                 [] msg.kind = "c" /\ msg.cmd = "last" ->
                    IF msg.idx = 0 THEN
                        /\ execState' = "Failed"
                        /\ respChan' = Append(respChan, StatusMsg(0, "ProtoErr"))
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount>>
                    ELSE IF FixOrphanedLast THEN
                        \* Fix 2: unknown-correlation last (idx > 0) carries 0 entries;
                        \* reject with Incomplete (412) + tombstone and never invoke handler
                        /\ execState' = "Failed"
                        /\ respChan' = Append(respChan, StatusMsg(msg.idx, "Incomplete"))
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount>>
                    ELSE
                        \* Pre-fix behavior: begins exchange with request stream already closed
                        /\ execState' = "Active"
                        /\ execProdClosed' = FALSE
                        /\ execConsClosed' = TRUE
                        /\ UNCHANGED <<execSeenMaxTs, execBufCount, respChan>>
                 [] msg.kind = "s" /\ msg.stat = "Canceled" ->
                    /\ execState' = "CanceledByPeer"
                    /\ respChan' = Append(respChan, StatusMsg(0, "Canceled"))
                    /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount>>
                 [] OTHER ->
                    UNCHANGED <<execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>

            [] IsTerminal(execState) ->
               IF execState = "CanceledByPeer" /\ msg.kind = "s" /\ msg.stat = "Canceled" THEN
                   /\ respChan' = Append(respChan, StatusMsg(0, "Canceled"))
                   /\ UNCHANGED <<execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount>>
               ELSE
                   UNCHANGED <<execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>

            [] execState \in {"Active", "Canceling"} ->
               CASE msg.kind = "c" /\ msg.cmd = "alive" ->
                    UNCHANGED <<execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>

                 [] msg.kind = "c" /\ msg.cmd = "last" ->
                    IF msg.idx = 0 THEN
                        /\ execState' = "Failed"
                        /\ respChan' = Append(respChan, StatusMsg(0, "ProtoErr"))
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount>>
                    ELSE IF execConsClosed THEN
                        UNCHANGED <<execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>
                    ELSE
                        /\ execConsClosed' = TRUE
                        /\ execState' = IF execProdClosed /\ (execState = "Active" \/ CancelingCompletesOnBothClosed)
                                        THEN "Completed"
                                        ELSE execState
                        /\ UNCHANGED <<execProdClosed, execSeenMaxTs, execBufCount, respChan>>

                 [] msg.kind = "d" ->
                    IF msg.ts <= execSeenMaxTs THEN
                        UNCHANGED <<execState, execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>
                    ELSE IF execConsClosed THEN
                        /\ execState' = "Failed"
                        /\ execSeenMaxTs' = msg.ts
                        /\ respChan' = Append(respChan, StatusMsg(msg.idx, "ProtoErr"))
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execBufCount>>
                    ELSE IF execBufCount >= BufferLimit THEN
                        /\ execState' = "Failed"
                        /\ execSeenMaxTs' = msg.ts
                        /\ respChan' = Append(respChan, StatusMsg(msg.idx, "Overflow"))
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execBufCount>>
                    ELSE
                        /\ execSeenMaxTs' = msg.ts
                        /\ execBufCount' = execBufCount + 1
                        /\ UNCHANGED <<execState, execProdClosed, execConsClosed, respChan>>

                 [] msg.kind = "s" /\ msg.stat = "Canceled" ->
                    IF execState = "Canceling" THEN
                        /\ execState' = "CanceledOwn"
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>
                    ELSE
                        /\ execState' = "CanceledByPeer"
                        /\ respChan' = Append(respChan, StatusMsg(0, "Canceled"))
                        /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount>>

                 [] msg.kind = "s" /\ msg.stat = "Unresponsive" ->
                    /\ execState' = "TimedOut"
                    /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>

                 [] msg.kind = "s" ->
                    /\ execState' = "Failed"
                    /\ UNCHANGED <<execProdClosed, execConsClosed, execSeenMaxTs, execBufCount, respChan>>
       /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                      execProdIdx, execReissues>>

InvokerRecv(consume) ==
    /\ Len(respChan) > 0
    /\ (~consume => dupCount < MaxDups)
    /\ LET msg == Head(respChan)
           nextResp == IF consume THEN Tail(respChan) ELSE respChan
       IN
       /\ respChan' = nextResp
       /\ dupCount' = IF consume THEN dupCount ELSE dupCount + 1
       /\ CASE invState = "Init" ->
               UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>

            [] IsTerminal(invState) ->
               IF invState = "CanceledByPeer" /\ msg.kind = "s" /\ msg.stat = "Canceled" THEN
                   /\ reqChan' = Append(reqChan, StatusMsg(0, "Canceled"))
                   /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount>>
               ELSE
                   UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>

            [] invState \in {"Active", "Canceling"} ->
               CASE msg.kind = "c" /\ msg.cmd = "alive" ->
                    UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>

                 [] msg.kind = "c" /\ msg.cmd = "last" ->
                    IF invConsClosed THEN
                        UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>
                    ELSE
                        /\ invConsClosed' = TRUE
                        /\ invState' = IF invProdClosed /\ (invState = "Active" \/ CancelingCompletesOnBothClosed)
                                       THEN "Completed"
                                       ELSE invState
                        /\ UNCHANGED <<invProdClosed, invSeenMaxTs, invBufCount, reqChan>>

                 [] msg.kind = "d" ->
                    IF msg.ts <= invSeenMaxTs THEN
                        UNCHANGED <<invState, invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>
                    ELSE IF invConsClosed THEN
                        /\ invState' = "Failed"
                        /\ invSeenMaxTs' = msg.ts
                        /\ reqChan' = Append(reqChan, StatusMsg(msg.idx, "ProtoErr"))
                        /\ UNCHANGED <<invProdClosed, invConsClosed, invBufCount>>
                    ELSE IF invBufCount >= BufferLimit THEN
                        /\ invState' = "Failed"
                        /\ invSeenMaxTs' = msg.ts
                        /\ reqChan' = Append(reqChan, StatusMsg(msg.idx, "Overflow"))
                        /\ UNCHANGED <<invProdClosed, invConsClosed, invBufCount>>
                    ELSE
                        /\ invSeenMaxTs' = msg.ts
                        /\ invBufCount' = invBufCount + 1
                        /\ UNCHANGED <<invState, invProdClosed, invConsClosed, reqChan>>

                 [] msg.kind = "s" /\ msg.stat = "Canceled" ->
                    IF invState = "Canceling" THEN
                        /\ invState' = "CanceledOwn"
                        /\ UNCHANGED <<invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>
                    ELSE
                        /\ invState' = "CanceledByPeer"
                        /\ reqChan' = Append(reqChan, StatusMsg(0, "Canceled"))
                        /\ UNCHANGED <<invProdClosed, invConsClosed, invSeenMaxTs, invBufCount>>

                 [] msg.kind = "s" /\ msg.stat = "Unresponsive" ->
                    /\ invState' = "TimedOut"
                    /\ UNCHANGED <<invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>

                 [] msg.kind = "s" ->
                    /\ invState' = "Failed"
                    /\ UNCHANGED <<invProdClosed, invConsClosed, invSeenMaxTs, invBufCount, reqChan>>
       /\ UNCHANGED <<invProdIdx, invReissues,
                      execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues>>

\* -------------------------------------------------------------------------
\* Broker Message Expiry / Drop
\* -------------------------------------------------------------------------

CanDropMidExchange(msg) ==
    \/ ~ControlUsesExchangeExpiry
    \/ AllowTimeouts
    \/ msg.kind = "d"
    \/ (msg.kind = "c" /\ msg.cmd = "alive")

DropExpiredReq(i) ==
    /\ AllowMsgLoss
    /\ i \in 1..Len(reqChan)
    /\ CanDropMidExchange(reqChan[i])
    /\ reqChan' = SubSeq(reqChan, 1, i - 1) \o SubSeq(reqChan, i + 1, Len(reqChan))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   respChan, dupCount>>

DropExpiredResp(i) ==
    /\ AllowMsgLoss
    /\ i \in 1..Len(respChan)
    /\ CanDropMidExchange(respChan[i])
    /\ respChan' = SubSeq(respChan, 1, i - 1) \o SubSeq(respChan, i + 1, Len(respChan))
    /\ UNCHANGED <<invState, invProdClosed, invConsClosed, invProdIdx, invSeenMaxTs, invBufCount, invReissues,
                   execState, execProdClosed, execConsClosed, execProdIdx, execSeenMaxTs, execBufCount, execReissues,
                   reqChan, dupCount>>

Terminated ==
    /\ IsTerminal(invState)
    /\ (IsTerminal(execState) \/ execState = "None")
    /\ reqChan = <<>>
    /\ respChan = <<>>
    /\ UNCHANGED vars

Next ==
    \/ InvokerStart
    \/ InvokerSendData
    \/ InvokerSendLast
    \/ InvokerSendFailed
    \/ InvokerInitiateCancel
    \/ InvokerHeartbeatOrReissue
    \/ InvokerAppConsume
    \/ InvokerExchangeTimeout
    \/ InvokerLivenessTimeout
    \/ ExecutorSendData
    \/ ExecutorSendLast
    \/ ExecutorSendFailed
    \/ ExecutorInitiateCancel
    \/ ExecutorHeartbeatOrReissue
    \/ ExecutorAppConsume
    \/ ExecutorExchangeTimeout
    \/ ExecutorLivenessTimeout
    \/ ExecutorRecv(TRUE)
    \/ ExecutorRecv(FALSE)
    \/ InvokerRecv(TRUE)
    \/ InvokerRecv(FALSE)
    \/ \E i \in 1..Len(reqChan) : DropExpiredReq(i)
    \/ \E i \in 1..Len(respChan) : DropExpiredResp(i)
    \/ Terminated

Fairness ==
    /\ WF_vars(InvokerStart)
    /\ WF_vars(ExecutorRecv(TRUE))
    /\ WF_vars(InvokerRecv(TRUE))
    /\ WF_vars(InvokerExchangeTimeout)
    /\ WF_vars(ExecutorExchangeTimeout)

Spec == Init /\ [][Next]_vars /\ Fairness

\* =========================================================================
\* Safety Invariants & Liveness Properties
\* =========================================================================

TypeOK ==
    /\ invState \in {"Init", "Active", "Canceling"} \cup TerminalStates
    /\ execState \in {"None", "Active", "Canceling"} \cup TerminalStates
    /\ invBufCount \in 0..BufferLimit
    /\ execBufCount \in 0..BufferLimit

CompletedMeansBothClosed ==
    /\ (invState = "Completed" => (invProdClosed /\ invConsClosed))
    /\ (execState = "Completed" => (execProdClosed /\ execConsClosed))

NoSpuriousProtocolViolation ==
    /\ \A i \in 1..Len(reqChan) : reqChan[i].stat /= "ProtoErr"
    /\ \A i \in 1..Len(respChan) : respChan[i].stat /= "ProtoErr"

BoundedWireTraffic ==
    /\ Len(reqChan) <= MaxReqData + MaxReissues + 5
    /\ Len(respChan) <= MaxRespData + MaxReissues + 5

NoCompletedVsCanceledSplit ==
    /\ ~(invState = "Completed" /\ execState \in {"CanceledByPeer", "CanceledOwn"})
    /\ ~(execState = "Completed" /\ invState \in {"CanceledByPeer", "CanceledOwn"})

SimultaneousCancelNeverStranded ==
    /\ ~(invState = "Canceling" /\ execState = "CanceledOwn" /\ reqChan = <<>> /\ respChan = <<>>)
    /\ ~(execState = "Canceling" /\ invState = "CanceledOwn" /\ reqChan = <<>> /\ respChan = <<>>)

NoStrandedCancelingWhenSettled ==
    (reqChan = <<>> /\ respChan = <<>>) =>
        (invState /= "Canceling" /\ execState /= "Canceling")

EventuallyTerminates ==
    <>[] (IsTerminal(invState) /\ (IsTerminal(execState) \/ execState = "None") /\ reqChan = <<>> /\ respChan = <<>>)

=============================================================================
