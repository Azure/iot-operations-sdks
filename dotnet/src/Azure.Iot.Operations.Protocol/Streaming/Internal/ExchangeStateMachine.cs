// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// The lifecycle state of one side of a streaming exchange (ADR 25, <c>Adr25Lifecycle.tla</c>).
    /// </summary>
    internal enum ExchangeState
    {
        /// <summary>The exchange is running; either stream may still be open.</summary>
        Active,

        /// <summary>This side sent <c>Canceled</c> and waits for the peer's answer; it still consumes, but no longer produces.</summary>
        Canceling,

        /// <summary>Terminal: both streams closed with <c>last</c>.</summary>
        Completed,

        /// <summary>Terminal: this side answered the peer's <c>Canceled</c>; a re-issued <c>Canceled</c> is answered again.</summary>
        CanceledByPeer,

        /// <summary>
        /// Terminal: this side's own cancellation ended, answered by the peer or ended by the exchange timeout, the liveness timeout,
        /// or <c>no matching subscribers</c>. A further <c>Canceled</c> is never answered.
        /// </summary>
        CanceledOwn,

        /// <summary>Terminal: a stream failure, protocol violation, overflow, incomplete stream, unknown status, or lost peer or session.</summary>
        Failed,

        /// <summary>Terminal: the exchange timeout or the liveness timeout fired, or the peer reported <c>Unresponsive</c>.</summary>
        TimedOut,
    }

    /// <summary>
    /// What the caller does with a received message after <see cref="ExchangeStateMachine"/> processed it. Every received message is
    /// acknowledged unless the caller holds it for the executor's manual acknowledgement.
    /// </summary>
    internal enum InboundAction
    {
        /// <summary>A new data entry: put it in the consumer's buffer (and, if the buffer is full, call <see cref="ExchangeStateMachine.OnBufferOverflow"/>).</summary>
        AcceptData,

        /// <summary>A QoS 1 redelivery of an entry already received: acknowledge it with its original and do not surface it.</summary>
        AckDuplicate,

        /// <summary>A reclaimed pre-takeover entry that arrived after the stream's <c>last</c> (TLA+ Fix 4): acknowledge and ignore it.</summary>
        IgnoreAndAck,

        /// <summary>Nothing to do: an accepted <c>alive</c>, a repeated <c>last</c>, or any message for a terminal exchange.</summary>
        Ignore,

        /// <summary>The consumed stream's <c>last</c>: end the consumed stream gracefully (the exchange may have completed too).</summary>
        ConsumedStreamClosed,

        /// <summary>A protocol violation: send a <c>400</c> status referencing <see cref="InboundDecision.ReplyReferenceIndex"/>.</summary>
        SendBadRequest,

        /// <summary>A strict completeness failure: send a <c>412</c> status referencing <see cref="InboundDecision.ReplyReferenceIndex"/>.</summary>
        SendIncomplete,

        /// <summary>The consumer's buffer was full: send a <c>429</c> status referencing <see cref="InboundDecision.ReplyReferenceIndex"/>.</summary>
        SendOverflow,

        /// <summary>The peer canceled (or re-issued its cancellation): answer with a <c>499</c> status, without user properties.</summary>
        ReplyCanceled,

        /// <summary>A status from the peer ended the exchange; nothing is sent in reply.</summary>
        NoReply,
    }

    /// <summary>
    /// What happens to the stream this side consumes.
    /// </summary>
    internal enum ConsumedStreamSignal
    {
        /// <summary>The consumed stream is unaffected.</summary>
        None,

        /// <summary>End the consumed stream normally, after its buffered entries.</summary>
        CloseGracefully,

        /// <summary>End the consumed stream with <see cref="InboundDecision.Error"/>, after its buffered entries.</summary>
        Fault,
    }

    /// <summary>
    /// The heartbeat a side sends when it has sent nothing on its topic for the liveness interval (ADR 25 "Liveness").
    /// </summary>
    internal enum HeartbeatKind
    {
        /// <summary>The exchange is terminal; no heartbeat.</summary>
        None,

        /// <summary>The produced stream is open: <c>c:&lt;next index&gt;:alive</c>.</summary>
        Alive,

        /// <summary>The produced stream has closed: repeat <c>c:N:last</c>.</summary>
        RepeatLast,

        /// <summary>This side is canceling: re-issue <c>Canceled</c>.</summary>
        ReissueCanceled,
    }

    /// <summary>
    /// The outcome of <see cref="ExchangeStateMachine.TryInitiateCancel"/>.
    /// </summary>
    internal enum CancelInitiation
    {
        /// <summary>The exchange entered <see cref="ExchangeState.Canceling"/>: send the initiating <c>Canceled</c>.</summary>
        Initiated,

        /// <summary>A cancellation is already under way: nothing to send; wait on <see cref="ExchangeStateMachine.Completion"/>.</summary>
        AlreadyCanceling,

        /// <summary>The exchange is already terminal: nothing to send.</summary>
        AlreadyTerminal,
    }

    /// <summary>
    /// The outcome of <see cref="ExchangeStateMachine.OnLivenessTimeout"/>.
    /// </summary>
    internal enum LivenessTimeoutOutcome
    {
        /// <summary>The exchange was already terminal.</summary>
        AlreadyTerminal,

        /// <summary>An active exchange timed out: send a best-effort <c>Unresponsive</c> (<c>408</c>).</summary>
        TimedOutSendUnresponsive,

        /// <summary>A canceling exchange became canceled without confirmation; no <c>Unresponsive</c> is sent.</summary>
        CanceledOwn,
    }

    /// <summary>
    /// The result of processing one received message.
    /// </summary>
    /// <param name="Action">What the caller does with the message.</param>
    /// <param name="State">The exchange's state after the message.</param>
    /// <param name="BecameTerminal">True if this message ended the exchange; the caller stops producing.</param>
    /// <param name="ConsumedStream">What happens to the consumed stream.</param>
    /// <param name="Error">The exchange's terminal error, if this message ended it other than gracefully.</param>
    /// <param name="ReplyStatusCode">The <c>__stat</c> of the status to send in reply, or null to send none.</param>
    /// <param name="ReplyReferenceIndex">The reply's <c>s:&lt;index&gt;</c>.</param>
    /// <param name="ReplyStatusMessage">The reply's <c>__stMsg</c>.</param>
    internal readonly record struct InboundDecision(
        InboundAction Action,
        ExchangeState State,
        bool BecameTerminal = false,
        ConsumedStreamSignal ConsumedStream = ConsumedStreamSignal.None,
        Exception? Error = null,
        uint? ReplyStatusCode = null,
        uint ReplyReferenceIndex = 0,
        string? ReplyStatusMessage = null);

    /// <summary>
    /// The thread-safe state machine of one side of a streaming exchange, symmetric across the invoker and executor roles
    /// (ADR 25; <c>Adr25Lifecycle.tla</c> and <c>Adr25Completeness.tla</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The machine decides; it never sends or buffers anything itself. Each received message is classified into an
    /// <see cref="InboundDecision"/> telling the caller what to send, how to treat the consumed stream, and whether the exchange ended.
    /// Local events (producing <c>last</c>, cancellation, timeouts, failures, session loss) are applied with the <c>Try…</c>/<c>On…</c>
    /// methods.
    /// </para>
    /// <para>
    /// Received data entries are de-duplicated by HLC timestamp first (<see cref="HlcDeduplicator"/>), then checked for stream
    /// sequencing and, with <c>requireCompleteStream</c>, for strict completeness. Once terminal, the machine is the exchange's
    /// tombstone: every further message is ignored, except a re-issued <c>Canceled</c> after <see cref="ExchangeState.CanceledByPeer"/>,
    /// which is answered again.
    /// </para>
    /// <para>
    /// <see cref="Completion"/> completes on <see cref="ExchangeState.Completed"/>, is canceled on a cancellation, and faults with
    /// <see cref="TerminalError"/> on any other terminal state.
    /// </para>
    /// </remarks>
    internal sealed class ExchangeStateMachine
    {
        private readonly object _lock = new();
        private readonly HlcDeduplicator _deduplicator = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private List<Action<ExchangeStateMachine>>? _terminatedCallbacks = [];

        private ExchangeState _state = ExchangeState.Active;
        private bool _producedClosed;
        private bool _consumedClosed;
        private bool _receivedData;
        private bool _isTakeoverStream;
        private string? _expectedNodeId;
        private uint _expectedIndex;
        private Exception? _terminalError;
        private Dictionary<string, string>? _peerCancellationUserProperties;
        private Dictionary<string, string>? _ownCancellationUserProperties;

        /// <summary>
        /// Creates the state machine of a new, active exchange.
        /// </summary>
        /// <param name="isExecutor">True on the executor (consuming requests), false on the invoker (consuming responses).</param>
        /// <param name="requireCompleteStream">True to apply strict completeness to the consumed stream.</param>
        /// <param name="correlationId">The exchange's correlation ID.</param>
        /// <param name="commandName">The command name, for error reporting.</param>
        /// <param name="livenessInterval">The exchange's liveness interval, if liveness is enabled, for error reporting.</param>
        public ExchangeStateMachine(bool isExecutor, bool requireCompleteStream, Guid correlationId, string commandName, TimeSpan? livenessInterval = null)
        {
            ArgumentNullException.ThrowIfNull(commandName);

            IsExecutor = isExecutor;
            RequireCompleteStream = requireCompleteStream;
            CorrelationId = correlationId;
            CommandName = commandName;
            LivenessInterval = livenessInterval;
        }

        public bool IsExecutor { get; }

        public bool RequireCompleteStream { get; }

        public Guid CorrelationId { get; }

        public string CommandName { get; }

        public TimeSpan? LivenessInterval { get; }

        /// <summary>
        /// Completes on graceful completion, is canceled on a cancellation, and faults with <see cref="TerminalError"/> otherwise.
        /// </summary>
        public Task Completion => _completion.Task;

        public ExchangeState State
        {
            get
            {
                lock (_lock)
                {
                    return _state;
                }
            }
        }

        public bool IsTerminal => IsTerminalState(State);

        /// <summary>True once this side has handed over its own <c>last</c>.</summary>
        public bool ProducedClosed
        {
            get
            {
                lock (_lock)
                {
                    return _producedClosed;
                }
            }
        }

        /// <summary>True once the consumed stream has closed with the peer's <c>last</c>.</summary>
        public bool ConsumedClosed
        {
            get
            {
                lock (_lock)
                {
                    return _consumedClosed;
                }
            }
        }

        /// <summary>True while this side may still produce data entries or its <c>last</c>.</summary>
        public bool CanProduce
        {
            get
            {
                lock (_lock)
                {
                    return _state == ExchangeState.Active && !_producedClosed;
                }
            }
        }

        /// <summary>True if the exchange ended by a cancellation from either side.</summary>
        public bool IsCanceled
        {
            get
            {
                ExchangeState state = State;
                return state is ExchangeState.CanceledByPeer or ExchangeState.CanceledOwn;
            }
        }

        /// <summary>True if the exchange ended by a timeout (exchange, liveness, or the peer's <c>Unresponsive</c>).</summary>
        public bool HasTimedOut => State == ExchangeState.TimedOut;

        /// <summary>The error of a terminal exchange that did not complete gracefully; null otherwise.</summary>
        public Exception? TerminalError
        {
            get
            {
                lock (_lock)
                {
                    return _terminalError;
                }
            }
        }

        /// <summary>
        /// The error to end the consumed stream with: the terminal error, unless the exchange completed or the consumed stream had
        /// already closed gracefully (a closed stream keeps its entries and its normal end).
        /// </summary>
        public Exception? ConsumedStreamError
        {
            get
            {
                lock (_lock)
                {
                    return _consumedClosed ? null : _terminalError;
                }
            }
        }

        /// <summary>The strict completeness producer node ID, once locked by the first message received on the consumed stream.</summary>
        public string? ExpectedNodeId
        {
            get
            {
                lock (_lock)
                {
                    return _expectedNodeId;
                }
            }
        }

        /// <summary>The next index strict completeness expects on the consumed stream.</summary>
        public uint ExpectedIndex
        {
            get
            {
                lock (_lock)
                {
                    return _expectedIndex;
                }
            }
        }

        /// <summary>The user properties of this side's own cancellation, for its initiating <c>Canceled</c> and the re-issues.</summary>
        public IReadOnlyDictionary<string, string>? OutgoingCancellationUserProperties
        {
            get
            {
                lock (_lock)
                {
                    return _ownCancellationUserProperties;
                }
            }
        }

        /// <summary>
        /// The reason the peer gave when it canceled the exchange; null if it gave none or did not cancel.
        /// </summary>
        public Dictionary<string, string>? GetCancellationRequestUserProperties()
        {
            lock (_lock)
            {
                return _peerCancellationUserProperties == null ? null : new Dictionary<string, string>(_peerCancellationUserProperties);
            }
        }

        /// <summary>
        /// Registers a callback invoked once when the exchange becomes terminal, or at once if it already is. Callbacks run outside the
        /// machine's lock.
        /// </summary>
        public void RegisterTerminatedCallback(Action<ExchangeStateMachine> callback)
        {
            ArgumentNullException.ThrowIfNull(callback);

            lock (_lock)
            {
                if (_terminatedCallbacks != null)
                {
                    _terminatedCallbacks.Add(callback);
                    return;
                }
            }

            InvokeTerminatedCallback(callback);
        }

        /// <summary>
        /// The heartbeat this side sends after the liveness interval without sending anything.
        /// </summary>
        public HeartbeatKind GetHeartbeatKind()
        {
            lock (_lock)
            {
                return _state switch
                {
                    ExchangeState.Canceling => HeartbeatKind.ReissueCanceled,
                    ExchangeState.Active => _producedClosed ? HeartbeatKind.RepeatLast : HeartbeatKind.Alive,
                    _ => HeartbeatKind.None,
                };
            }
        }

        /// <summary>
        /// Processes a received, wire-valid message for this exchange.
        /// </summary>
        public InboundDecision OnPacket(StreamIncomingPacket packet)
        {
            ArgumentNullException.ThrowIfNull(packet);

            return packet.Header.Kind switch
            {
                StreamPacketKind.Data => OnData(packet.Header.Index, RequireTimestamp(packet)),
                StreamPacketKind.Control when packet.Header.ControlWord == StreamControlWord.Last => OnLast(packet.Header.Index, RequireTimestamp(packet)),
                StreamPacketKind.Control => OnAlive(packet.Header.Index, RequireTimestamp(packet)),
                _ => OnStatus(
                    packet.StatusCode ?? throw new ArgumentException("A status message must carry a status code.", nameof(packet)),
                    packet.Header.Index,
                    packet.StatusMessage,
                    packet.ApplicationUserProperties,
                    packet.ApplicationErrorCode,
                    packet.ApplicationErrorPayload),
            };
        }

        /// <summary>
        /// Processes a received data entry <c>d:&lt;index&gt;</c>.
        /// </summary>
        public InboundDecision OnData(uint index, HybridLogicalClock timestamp)
        {
            ArgumentNullException.ThrowIfNull(timestamp);

            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }

                if (!_receivedData)
                {
                    _receivedData = true;
                    _isTakeoverStream = IsExecutor && index > 0;
                }

                // De-duplication comes before every other rule.
                switch (_deduplicator.ClassifyAndRecordData(timestamp, _isTakeoverStream, _consumedClosed))
                {
                    case DataClassification.Duplicate:
                        return new InboundDecision(InboundAction.AckDuplicate, _state);
                    case DataClassification.LatePreTakeoverAfterClose:
                        return new InboundDecision(InboundAction.IgnoreAndAck, _state);
                }

                if (_consumedClosed)
                {
                    decision = FailWithStatus_NoLock(
                        InboundAction.SendBadRequest,
                        StreamStatusCode.BadRequest,
                        index,
                        SequencingViolation(StreamHeader.ForData(index), $"new data entry {index.ToString(CultureInfo.InvariantCulture)} arrived after the stream's last."));
                }
                else if (RequireCompleteStream && !PassesStrictCheck_NoLock(index, timestamp.NodeId, checkIndex: true, out Exception? incomplete))
                {
                    decision = FailWithStatus_NoLock(InboundAction.SendIncomplete, StreamStatusCode.Incomplete, index, incomplete);
                }
                else
                {
                    if (RequireCompleteStream)
                    {
                        _expectedIndex = unchecked(index + 1);
                    }

                    return new InboundDecision(InboundAction.AcceptData, _state);
                }
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>
        /// Processes a received <c>c:&lt;index&gt;:alive</c> heartbeat.
        /// </summary>
        public InboundDecision OnAlive(uint index, HybridLogicalClock timestamp)
        {
            ArgumentNullException.ThrowIfNull(timestamp);

            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state) || !RequireCompleteStream)
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }

                // TLA+ Fix 1: an alive no later than an accepted data entry from its producer is a QoS 1 redelivery from before that
                // entry, so its stale count is not checked (its producer still is).
                bool checkIndex = !_deduplicator.IsStaleRedeliveredAlive(timestamp);
                if (PassesStrictCheck_NoLock(index, timestamp.NodeId, checkIndex, out Exception? incomplete))
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }

                decision = FailWithStatus_NoLock(InboundAction.SendIncomplete, StreamStatusCode.Incomplete, index, incomplete);
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>
        /// Processes a received <c>c:&lt;index&gt;:last</c>.
        /// </summary>
        public InboundDecision OnLast(uint index, HybridLogicalClock timestamp)
        {
            ArgumentNullException.ThrowIfNull(timestamp);

            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }

                if (IsExecutor && index == 0)
                {
                    decision = FailWithStatus_NoLock(
                        InboundAction.SendBadRequest,
                        StreamStatusCode.BadRequest,
                        0,
                        SequencingViolation(StreamHeader.ForControl(0, StreamControlWord.Last), "the request stream's last is at index 0, but a request stream must have at least one entry."));
                }
                else if (RequireCompleteStream && !PassesStrictCheck_NoLock(index, timestamp.NodeId, checkIndex: true, out Exception? incomplete))
                {
                    decision = FailWithStatus_NoLock(InboundAction.SendIncomplete, StreamStatusCode.Incomplete, index, incomplete);
                }
                else if (_consumedClosed)
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }
                else
                {
                    _consumedClosed = true;

                    // TLA+ Fix 5a: a canceling side whose own last went out before it canceled completes too once both streams closed.
                    if (!_producedClosed)
                    {
                        return new InboundDecision(InboundAction.ConsumedStreamClosed, _state, ConsumedStream: ConsumedStreamSignal.CloseGracefully);
                    }

                    EnterTerminal_NoLock(ExchangeState.Completed, null);
                    decision = new InboundDecision(InboundAction.ConsumedStreamClosed, _state, BecameTerminal: true, ConsumedStream: ConsumedStreamSignal.CloseGracefully);
                }
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>
        /// Processes a received status message.
        /// </summary>
        /// <param name="statusCode">The received <c>__stat</c>.</param>
        /// <param name="referenceIndex">The received <c>s:&lt;index&gt;</c>: this side's message the status is about, where it applies.</param>
        /// <param name="statusMessage">The received <c>__stMsg</c>.</param>
        /// <param name="userProperties">The application user properties of a <c>Canceled</c>: the reason for the cancellation.</param>
        /// <param name="applicationErrorCode">The <c>AppErrCode</c> of a <c>Failed</c>.</param>
        /// <param name="applicationErrorPayload">The <c>AppErrPayload</c> of a <c>Failed</c>.</param>
        public InboundDecision OnStatus(
            uint statusCode,
            uint referenceIndex = 0,
            string? statusMessage = null,
            IReadOnlyDictionary<string, string>? userProperties = null,
            string? applicationErrorCode = null,
            string? applicationErrorPayload = null)
        {
            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    // Only a side that answered the peer's cancellation answers a re-issue; any other tombstone stays silent, or the
                    // two sides would answer each other indefinitely.
                    return statusCode == StreamStatusCode.Canceled && _state == ExchangeState.CanceledByPeer
                        ? new InboundDecision(InboundAction.ReplyCanceled, _state, ReplyStatusCode: StreamStatusCode.Canceled)
                        : new InboundDecision(InboundAction.Ignore, _state);
                }

                if (statusCode == StreamStatusCode.Canceled)
                {
                    if (userProperties is { Count: > 0 })
                    {
                        _peerCancellationUserProperties = new Dictionary<string, string>(userProperties);
                    }

                    if (_state == ExchangeState.Canceling)
                    {
                        EnterTerminal_NoLock(ExchangeState.CanceledOwn, StreamingErrors.CanceledLocally(CorrelationId, CommandName));
                        decision = TerminalDecision_NoLock(InboundAction.NoReply, null);
                    }
                    else
                    {
                        EnterTerminal_NoLock(ExchangeState.CanceledByPeer, StreamingErrors.CanceledByPeer(CorrelationId, statusMessage, CommandName));
                        decision = TerminalDecision_NoLock(InboundAction.ReplyCanceled, StreamStatusCode.Canceled);
                    }
                }
                else if (statusCode == StreamStatusCode.Unresponsive)
                {
                    EnterTerminal_NoLock(ExchangeState.TimedOut, StreamingErrors.UnresponsiveReceived(LivenessInterval, statusMessage, CorrelationId, CommandName));
                    decision = TerminalDecision_NoLock(InboundAction.NoReply, null);
                }
                else
                {
                    // Every other status, recognized or not, ends the exchange and is not answered. A Failed after this side's consumed
                    // stream already closed (from a replacement executor) faults only the completion signal.
                    EnterTerminal_NoLock(ExchangeState.Failed, ReceivedStatusError(statusCode, referenceIndex, statusMessage, applicationErrorCode, applicationErrorPayload));
                    decision = TerminalDecision_NoLock(InboundAction.NoReply, null);
                }
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>
        /// Ends the exchange because a new entry did not fit in the consumer's full buffer (<c>Overflow</c>, <c>429</c>).
        /// </summary>
        /// <param name="index">The index of the entry that did not fit.</param>
        public InboundDecision OnBufferOverflow(uint index)
        {
            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }

                decision = FailWithStatus_NoLock(InboundAction.SendOverflow, StreamStatusCode.Overflow, index, StreamingErrors.OverflowLocal(index, CorrelationId, CommandName));
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>
        /// Ends a new exchange before its handler is invoked (executor, unknown correlation), sending the given status.
        /// </summary>
        internal InboundDecision RejectBeforeHandler(uint statusCode, uint referenceIndex, Exception error)
        {
            ArgumentNullException.ThrowIfNull(error);

            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return new InboundDecision(InboundAction.Ignore, _state);
                }

                InboundAction action = statusCode switch
                {
                    StreamStatusCode.Incomplete => InboundAction.SendIncomplete,
                    StreamStatusCode.Overflow => InboundAction.SendOverflow,
                    _ => InboundAction.SendBadRequest,
                };

                decision = FailWithStatus_NoLock(action, statusCode, referenceIndex, error);
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>
        /// Records that this side handed over its own <c>last</c>.
        /// </summary>
        /// <returns>True if <c>last</c> is to be sent; false if this side may no longer produce (canceling, terminal, or already closed).</returns>
        public bool MarkProducedLast()
        {
            lock (_lock)
            {
                if (_state != ExchangeState.Active || _producedClosed)
                {
                    return false;
                }

                _producedClosed = true;
                if (!_consumedClosed)
                {
                    return true;
                }

                EnterTerminal_NoLock(ExchangeState.Completed, null);
            }

            SignalTerminated();
            return true;
        }

        /// <summary>
        /// Begins this side's cancellation.
        /// </summary>
        /// <param name="userProperties">The reason for the cancellation, sent on the initiating <c>Canceled</c> and its re-issues.</param>
        public CancelInitiation TryInitiateCancel(IReadOnlyDictionary<string, string>? userProperties = null)
        {
            lock (_lock)
            {
                switch (_state)
                {
                    case ExchangeState.Active:
                        _state = ExchangeState.Canceling;
                        _ownCancellationUserProperties = userProperties is { Count: > 0 } ? new Dictionary<string, string>(userProperties) : null;
                        return CancelInitiation.Initiated;
                    case ExchangeState.Canceling:
                        return CancelInitiation.AlreadyCanceling;
                    default:
                        return CancelInitiation.AlreadyTerminal;
                }
            }
        }

        /// <summary>
        /// Ends the exchange because this side's own stream failed: the application's stream or handler threw.
        /// </summary>
        /// <param name="cause">The error the application raised.</param>
        /// <param name="sendFailedStatus">True if a best-effort <c>Failed</c> is to be sent: never after this side's own <c>last</c> or <c>Canceled</c>.</param>
        /// <returns>True if this ended the exchange; false if it was already terminal or canceling.</returns>
        /// <remarks>
        /// A canceling side has already stopped producing, so it stays canceling until its cancellation handshake ends.
        /// </remarks>
        public bool TryFailLocalStream(Exception cause, out bool sendFailedStatus)
        {
            ArgumentNullException.ThrowIfNull(cause);

            sendFailedStatus = false;
            lock (_lock)
            {
                if (_state != ExchangeState.Active)
                {
                    return false;
                }

                sendFailedStatus = !_producedClosed;
                EnterTerminal_NoLock(ExchangeState.Failed, StreamingErrors.LocalStreamFailure(cause, CorrelationId, CommandName));
            }

            SignalTerminated();
            return true;
        }

        /// <summary>
        /// Ends the exchange as <see cref="ExchangeState.Failed"/> with an error the caller built (for example a broker rejection).
        /// </summary>
        /// <returns>True if this ended the exchange.</returns>
        public bool TryFail(Exception error) => TryEnterTerminal(ExchangeState.Failed, error ?? throw new ArgumentNullException(nameof(error)));

        /// <summary>
        /// Ends the exchange because this side's MQTT session was lost; nothing is sent to the peer.
        /// </summary>
        /// <returns>True if this ended the exchange.</returns>
        public bool OnSessionLost(Exception error) => TryEnterTerminal(ExchangeState.Failed, error ?? throw new ArgumentNullException(nameof(error)));

        /// <summary>
        /// Ends the exchange because the broker answered one of this side's messages with <c>no matching subscribers</c>.
        /// </summary>
        /// <returns>True if this ended the exchange.</returns>
        public bool OnNoMatchingSubscribers()
        {
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return false;
                }

                if (_state == ExchangeState.Canceling)
                {
                    // No peer is left to answer the cancellation.
                    EnterTerminal_NoLock(ExchangeState.CanceledOwn, StreamingErrors.CanceledLocally(CorrelationId, CommandName));
                }
                else
                {
                    EnterTerminal_NoLock(
                        ExchangeState.Failed,
                        IsExecutor
                            ? StreamingErrors.NoAvailableStreamingInvoker(CorrelationId, CommandName)
                            : StreamingErrors.NoAvailableStreamingExecutor(CorrelationId, CommandName));
                }
            }

            SignalTerminated();
            return true;
        }

        /// <summary>
        /// Ends the exchange because its exchange timeout fired: a canceling side becomes canceled, an active one times out.
        /// </summary>
        /// <returns>True if this ended the exchange.</returns>
        public bool OnExchangeTimeout(TimeSpan timeout)
        {
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return false;
                }

                if (_state == ExchangeState.Canceling)
                {
                    EnterTerminal_NoLock(ExchangeState.CanceledOwn, StreamingErrors.CanceledLocally(CorrelationId, CommandName));
                }
                else
                {
                    EnterTerminal_NoLock(ExchangeState.TimedOut, StreamingErrors.ExchangeTimeout(timeout, CorrelationId, CommandName));
                }
            }

            SignalTerminated();
            return true;
        }

        /// <summary>
        /// Ends the exchange because nothing was heard from the peer for 3x the liveness interval.
        /// </summary>
        public LivenessTimeoutOutcome OnLivenessTimeout(TimeSpan livenessInterval)
        {
            LivenessTimeoutOutcome outcome;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return LivenessTimeoutOutcome.AlreadyTerminal;
                }

                if (_state == ExchangeState.Canceling)
                {
                    // The cancellation was already announced, so no Unresponsive is sent.
                    EnterTerminal_NoLock(ExchangeState.CanceledOwn, StreamingErrors.CanceledLocally(CorrelationId, CommandName));
                    outcome = LivenessTimeoutOutcome.CanceledOwn;
                }
                else
                {
                    EnterTerminal_NoLock(ExchangeState.TimedOut, StreamingErrors.LivenessTimeout(livenessInterval, CorrelationId, CommandName));
                    outcome = LivenessTimeoutOutcome.TimedOutSendUnresponsive;
                }
            }

            SignalTerminated();
            return outcome;
        }

        internal static bool IsTerminalState(ExchangeState state) => state is not (ExchangeState.Active or ExchangeState.Canceling);

        private static HybridLogicalClock RequireTimestamp(StreamIncomingPacket packet) =>
            packet.Timestamp ?? throw new ArgumentException("A data or control message must carry an HLC timestamp.", nameof(packet));

        private bool TryEnterTerminal(ExchangeState target, Exception error)
        {
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return false;
                }

                EnterTerminal_NoLock(target, error);
            }

            SignalTerminated();
            return true;
        }

        // Strict completeness: the first message on the consumed stream locks its producer; every later message must come from it,
        // and (when checkIndex) carry the expected index.
        private bool PassesStrictCheck_NoLock(uint index, string nodeId, bool checkIndex, out Exception? incomplete)
        {
            _expectedNodeId ??= nodeId;

            if (!string.Equals(nodeId, _expectedNodeId, StringComparison.Ordinal))
            {
                incomplete = StreamingErrors.IncompleteSent(_expectedIndex, index, producerChanged: true, CorrelationId, CommandName);
                return false;
            }

            if (checkIndex && index != _expectedIndex)
            {
                incomplete = StreamingErrors.IncompleteSent(_expectedIndex, index, producerChanged: false, CorrelationId, CommandName);
                return false;
            }

            incomplete = null;
            return true;
        }

        private AkriMqttException SequencingViolation(StreamHeader header, string detail) =>
            StreamingErrors.BadRequest(
                isRemote: false,
                CorrelationId,
                message: $"Protocol violation: {detail}",
                headerName: StreamHeaderCodec.StreamPropertyName,
                headerValue: StreamHeaderCodec.FormatStreamHeader(header),
                commandName: CommandName);

        private AkriMqttException ReceivedStatusError(uint statusCode, uint referenceIndex, string? statusMessage, string? applicationErrorCode, string? applicationErrorPayload)
        {
            string? remoteViolation = statusMessage == null ? null : $"The peer reported a protocol violation: {statusMessage}";

            return statusCode switch
            {
                StreamStatusCode.Failed => applicationErrorCode != null
                    ? StreamingErrors.ApplicationErrorReceived(applicationErrorCode, applicationErrorPayload, statusMessage, CorrelationId, CommandName)
                    : StreamingErrors.ExecutionErrorReceived(statusMessage, CorrelationId, CommandName),
                StreamStatusCode.Overflow => StreamingErrors.OverflowReceived(referenceIndex, statusMessage, CorrelationId, CommandName),
                StreamStatusCode.Incomplete => StreamingErrors.IncompleteReceived(referenceIndex, statusMessage, CorrelationId, CommandName),
                StreamStatusCode.BadRequest => StreamingErrors.BadRequest(isRemote: true, CorrelationId, remoteViolation, commandName: CommandName),
                StreamStatusCode.UnsupportedMediaType => StreamingErrors.UnsupportedMediaType(isRemote: true, CorrelationId, message: remoteViolation, commandName: CommandName),
                StreamStatusCode.VersionNotSupported => StreamingErrors.UnsupportedVersion(isRemote: true, CorrelationId, null, null, remoteViolation, CommandName),
                _ => StreamingErrors.UnknownStatusReceived(statusCode.ToString(CultureInfo.InvariantCulture), statusMessage, CorrelationId, CommandName),
            };
        }

        private InboundDecision FailWithStatus_NoLock(InboundAction action, uint statusCode, uint referenceIndex, Exception? error)
        {
            EnterTerminal_NoLock(ExchangeState.Failed, error!);
            return TerminalDecision_NoLock(action, statusCode, referenceIndex, error!.Message);
        }

        private InboundDecision TerminalDecision_NoLock(InboundAction action, uint? replyStatusCode, uint referenceIndex = 0, string? replyStatusMessage = null) =>
            new(
                action,
                _state,
                BecameTerminal: true,
                ConsumedStream: _consumedClosed ? ConsumedStreamSignal.None : ConsumedStreamSignal.Fault,
                Error: _terminalError,
                ReplyStatusCode: replyStatusCode,
                ReplyReferenceIndex: referenceIndex,
                ReplyStatusMessage: replyStatusMessage);

        private void EnterTerminal_NoLock(ExchangeState target, Exception? error)
        {
            _state = target;
            _terminalError = error;
        }

        // Completes the signals of an exchange that just became terminal; called outside the lock, by the transitioning thread only.
        private void SignalTerminated()
        {
            List<Action<ExchangeStateMachine>>? callbacks;
            ExchangeState state;
            Exception? error;
            lock (_lock)
            {
                callbacks = _terminatedCallbacks;
                _terminatedCallbacks = null;
                state = _state;
                error = _terminalError;
            }

            if (callbacks == null)
            {
                return;
            }

            switch (state)
            {
                case ExchangeState.Completed:
                    _completion.TrySetResult();
                    break;
                case ExchangeState.CanceledByPeer:
                case ExchangeState.CanceledOwn:
                    _completion.TrySetCanceled();
                    break;
                default:
                    _completion.TrySetException(error!);
                    break;
            }

            foreach (Action<ExchangeStateMachine> callback in callbacks)
            {
                InvokeTerminatedCallback(callback);
            }
        }

        // Each callback is isolated, so one that throws never keeps the others from releasing the exchange's resources.
        private void InvokeTerminatedCallback(Action<ExchangeStateMachine> callback)
        {
            try
            {
                callback(this);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"A terminated callback of streaming exchange {CorrelationId} threw: {ex}");
            }
        }
    }
}
