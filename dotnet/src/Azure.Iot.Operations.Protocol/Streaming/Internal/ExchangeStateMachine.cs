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

        /// <summary>Terminal: this side's own cancellation ended; a further <c>Canceled</c> is never answered.</summary>
        CanceledOwn,

        /// <summary>Terminal: a stream failure, protocol violation, overflow, incomplete stream, unknown status, or lost peer or session.</summary>
        Failed,

        /// <summary>Terminal: the exchange timeout or the liveness timeout fired, or the peer reported <c>Unresponsive</c>.</summary>
        TimedOut,
    }

    /// <summary>
    /// What the caller does with a received message. Every received message is acknowledged unless the executor holds it for
    /// manual acknowledgement.
    /// </summary>
    internal enum InboundAction
    {
        /// <summary>Nothing to surface: an <c>alive</c>, a repeated <c>last</c>, a status, or any message for a terminal exchange.</summary>
        Ignore,

        /// <summary>A new data entry for the consumer's buffer.</summary>
        AcceptData,

        /// <summary>A QoS 1 redelivery of an entry already received: acknowledged with its original, not surfaced.</summary>
        AckDuplicate,

        /// <summary>The consumed stream's <c>last</c>: end the consumed stream normally.</summary>
        ConsumedStreamClosed,
    }

    /// <summary>
    /// The result of processing one received message: what to do with it, and the status to send in reply, if any.
    /// </summary>
    internal readonly record struct InboundDecision(InboundAction Action, OutboundStatus? Reply = null);

    /// <summary>
    /// The heartbeat a side sends when it has sent nothing on its topic for the liveness interval (ADR 25 "Liveness").
    /// </summary>
    internal enum HeartbeatKind
    {
        None,

        /// <summary>The produced stream is open: <c>c:&lt;next index&gt;:alive</c>.</summary>
        Alive,

        /// <summary>The produced stream has closed: repeat <c>c:N:last</c>.</summary>
        RepeatLast,

        /// <summary>This side is canceling: re-issue <c>Canceled</c>.</summary>
        ReissueCanceled,
    }

    /// <summary>
    /// The thread-safe state machine of one side of a streaming exchange, symmetric across the invoker and executor roles
    /// (ADR 25; <c>Adr25Lifecycle.tla</c> and <c>Adr25Completeness.tla</c>). It decides and never sends anything itself. Once
    /// terminal, it is the exchange's tombstone: every further message is ignored, except that a re-issued <c>Canceled</c> after
    /// <see cref="ExchangeState.CanceledByPeer"/> is answered again.
    /// </summary>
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

        /// <param name="isExecutor">True on the executor (consuming requests), false on the invoker (consuming responses).</param>
        /// <param name="requireCompleteStream">True to apply strict completeness to the consumed stream.</param>
        /// <param name="correlationId">The exchange's correlation ID.</param>
        /// <param name="commandName">The command name, for error reporting.</param>
        /// <param name="livenessInterval">The exchange's liveness interval, if liveness is enabled, for error reporting.</param>
        public ExchangeStateMachine(bool isExecutor, bool requireCompleteStream, Guid correlationId, string commandName, TimeSpan? livenessInterval = null)
        {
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
        /// It resolves only after every terminated callback has run.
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

        public bool IsCanceled => State is ExchangeState.CanceledByPeer or ExchangeState.CanceledOwn;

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
        /// The error to end the consumed stream with: the terminal error, unless the consumed stream had already closed with the
        /// peer's <c>last</c> (a closed stream keeps its entries and its normal end).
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

        /// <summary>The reason this side gave for its own cancellation, sent on the initiating <c>Canceled</c> and its re-issues.</summary>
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

        /// <summary>The reason the peer gave when it canceled the exchange; null if it gave none or did not cancel.</summary>
        public Dictionary<string, string>? GetCancellationRequestUserProperties()
        {
            lock (_lock)
            {
                return _peerCancellationUserProperties == null ? null : new Dictionary<string, string>(_peerCancellationUserProperties);
            }
        }

        /// <summary>
        /// Registers a callback invoked once when the exchange becomes terminal, or at once if it already is. Callbacks run outside
        /// the machine's lock.
        /// </summary>
        public void RegisterTerminatedCallback(Action<ExchangeStateMachine> callback)
        {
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

        /// <summary>The heartbeat this side sends after the liveness interval without sending anything.</summary>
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

        /// <summary>Processes a received, wire-valid message for this exchange.</summary>
        public InboundDecision OnPacket(StreamIncomingPacket packet) => packet.Header.Kind switch
        {
            StreamPacketKind.Data => OnData(packet.Header.Index, packet.Timestamp!),
            StreamPacketKind.Control when packet.Header.ControlWord == StreamControlWord.Last => OnLast(packet.Header.Index, packet.Timestamp!),
            StreamPacketKind.Control => OnAlive(packet.Header.Index, packet.Timestamp!),
            _ => OnStatus(
                packet.StatusCode!.Value,
                packet.Header.Index,
                packet.StatusMessage,
                packet.ApplicationUserProperties,
                packet.ApplicationErrorCode,
                packet.ApplicationErrorPayload),
        };

        /// <summary>Processes a received data entry <c>d:&lt;index&gt;</c>.</summary>
        public InboundDecision OnData(uint index, HybridLogicalClock timestamp)
        {
            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return default;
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
                        return new InboundDecision(InboundAction.AckDuplicate);
                    case DataClassification.LatePreTakeoverAfterClose:
                        return default;
                }

                if (_consumedClosed)
                {
                    decision = Fail_NoLock(StreamStatusCode.BadRequest, index, SequencingViolation(StreamHeader.ForData(index), $"new data entry {index.ToString(CultureInfo.InvariantCulture)} arrived after the stream's last."));
                }
                else if (RequireCompleteStream && !PassesStrictCheck_NoLock(index, timestamp.NodeId, checkIndex: true, out Exception? incomplete))
                {
                    decision = Fail_NoLock(StreamStatusCode.Incomplete, index, incomplete);
                }
                else
                {
                    _expectedIndex = unchecked(index + 1);
                    return new InboundDecision(InboundAction.AcceptData);
                }
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>Processes a received <c>c:&lt;index&gt;:alive</c> heartbeat.</summary>
        public InboundDecision OnAlive(uint index, HybridLogicalClock timestamp)
        {
            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state) || !RequireCompleteStream)
                {
                    return default;
                }

                // TLA+ Fix 1: an alive no later than an accepted data entry from its producer is a QoS 1 redelivery from before that
                // entry, so its stale count is not checked (its producer still is).
                bool checkIndex = !_deduplicator.IsStaleRedeliveredAlive(timestamp);
                if (PassesStrictCheck_NoLock(index, timestamp.NodeId, checkIndex, out Exception? incomplete))
                {
                    return default;
                }

                decision = Fail_NoLock(StreamStatusCode.Incomplete, index, incomplete);
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>Processes a received <c>c:&lt;index&gt;:last</c>.</summary>
        public InboundDecision OnLast(uint index, HybridLogicalClock timestamp)
        {
            InboundDecision decision;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return default;
                }

                if (IsExecutor && index == 0)
                {
                    decision = Fail_NoLock(
                        StreamStatusCode.BadRequest,
                        0,
                        SequencingViolation(StreamHeader.ForControl(0, StreamControlWord.Last), "the request stream's last is at index 0, but a request stream must have at least one entry."));
                }
                else if (RequireCompleteStream && !PassesStrictCheck_NoLock(index, timestamp.NodeId, checkIndex: true, out Exception? incomplete))
                {
                    decision = Fail_NoLock(StreamStatusCode.Incomplete, index, incomplete);
                }
                else if (_consumedClosed)
                {
                    return default;
                }
                else
                {
                    _consumedClosed = true;

                    // TLA+ Fix 5a: a canceling side whose own last went out before it canceled completes too once both streams closed.
                    if (!_producedClosed)
                    {
                        return new InboundDecision(InboundAction.ConsumedStreamClosed);
                    }

                    EnterTerminal_NoLock(ExchangeState.Completed, null);
                    decision = new InboundDecision(InboundAction.ConsumedStreamClosed);
                }
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>Processes a received status message.</summary>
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
            InboundDecision decision = default;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    // Only a side that answered the peer's cancellation answers a re-issue; any other tombstone stays silent, or the
                    // two sides would answer each other indefinitely.
                    return statusCode == StreamStatusCode.Canceled && _state == ExchangeState.CanceledByPeer
                        ? new InboundDecision(InboundAction.Ignore, new OutboundStatus(StreamStatusCode.Canceled))
                        : default;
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
                    }
                    else
                    {
                        EnterTerminal_NoLock(ExchangeState.CanceledByPeer, StreamingErrors.CanceledByPeer(CorrelationId, statusMessage, CommandName));
                        decision = new InboundDecision(InboundAction.Ignore, new OutboundStatus(StreamStatusCode.Canceled));
                    }
                }
                else if (statusCode == StreamStatusCode.Unresponsive)
                {
                    EnterTerminal_NoLock(ExchangeState.TimedOut, StreamingErrors.UnresponsiveReceived(LivenessInterval, statusMessage, CorrelationId, CommandName));
                }
                else
                {
                    // Every other status, recognized or not, ends the exchange and is not answered. A Failed after this side's consumed
                    // stream already closed (from a replacement executor) faults only the completion signal.
                    EnterTerminal_NoLock(ExchangeState.Failed, ReceivedStatusError(statusCode, referenceIndex, statusMessage, applicationErrorCode, applicationErrorPayload));
                }
            }

            SignalTerminated();
            return decision;
        }

        /// <summary>Ends the exchange because a new entry did not fit in the consumer's full buffer (<c>Overflow</c>, <c>429</c>).</summary>
        public InboundDecision OnBufferOverflow(uint index)
        {
            StreamOverflowException error = StreamingErrors.OverflowLocal(index, CorrelationId, CommandName);
            return Reject(new OutboundStatus(StreamStatusCode.Overflow, index, error.Message), error);
        }

        /// <summary>
        /// Ends the exchange with <paramref name="error"/> because of a received message that breaks the protocol or cannot be taken,
        /// answering with <paramref name="reply"/>.
        /// </summary>
        public InboundDecision Reject(OutboundStatus reply, Exception error)
        {
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return default;
                }

                EnterTerminal_NoLock(ExchangeState.Failed, error);
            }

            SignalTerminated();
            return new InboundDecision(InboundAction.Ignore, reply);
        }

        /// <summary>Records that this side hands over its own <c>last</c>.</summary>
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

        /// <summary>Begins this side's cancellation.</summary>
        /// <param name="userProperties">The reason for the cancellation, sent on the initiating <c>Canceled</c> and its re-issues.</param>
        /// <returns>True if the exchange entered <see cref="ExchangeState.Canceling"/> and the initiating <c>Canceled</c> is to be sent.</returns>
        public bool TryInitiateCancel(IReadOnlyDictionary<string, string>? userProperties = null)
        {
            lock (_lock)
            {
                if (_state != ExchangeState.Active)
                {
                    return false;
                }

                _state = ExchangeState.Canceling;
                _ownCancellationUserProperties = userProperties is { Count: > 0 } ? new Dictionary<string, string>(userProperties) : null;
                return true;
            }
        }

        /// <summary>
        /// Ends the exchange because this side's own stream failed: the application's stream or handler threw, or the broker
        /// rejected one of its messages. A canceling side has already stopped producing, so it stays canceling.
        /// </summary>
        /// <param name="error">The error to report.</param>
        /// <param name="sendFailedStatus">True if a best-effort <c>Failed</c> is to be sent: never after this side's own <c>last</c>.</param>
        /// <returns>True if this ended the exchange.</returns>
        public bool TryFailLocalStream(Exception error, out bool sendFailedStatus)
        {
            sendFailedStatus = false;
            lock (_lock)
            {
                if (_state != ExchangeState.Active)
                {
                    return false;
                }

                sendFailedStatus = !_producedClosed;
                EnterTerminal_NoLock(ExchangeState.Failed, error);
            }

            SignalTerminated();
            return true;
        }

        /// <summary>
        /// Ends the exchange as <see cref="ExchangeState.Failed"/> with an error that sends nothing to the peer, such as the loss of
        /// this side's MQTT session.
        /// </summary>
        /// <returns>True if this ended the exchange.</returns>
        public bool TryFail(Exception error)
        {
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return false;
                }

                EnterTerminal_NoLock(ExchangeState.Failed, error);
            }

            SignalTerminated();
            return true;
        }

        /// <summary>Ends the exchange because the broker answered one of this side's messages with <c>no matching subscribers</c>.</summary>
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

        /// <summary>Ends the exchange because its exchange timeout fired: a canceling side becomes canceled, an active one times out.</summary>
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

        /// <summary>Ends the exchange because nothing was heard from the peer for 3x the liveness interval.</summary>
        /// <returns>
        /// True if an active exchange timed out and announces it with <c>Unresponsive</c>; false if it was already terminal, or was
        /// canceling and became canceled without one, since it already announced its cancellation.
        /// </returns>
        public bool OnLivenessTimeout(TimeSpan livenessInterval)
        {
            bool sendUnresponsive;
            lock (_lock)
            {
                if (IsTerminalState(_state))
                {
                    return false;
                }

                sendUnresponsive = _state == ExchangeState.Active;
                if (sendUnresponsive)
                {
                    EnterTerminal_NoLock(ExchangeState.TimedOut, StreamingErrors.LivenessTimeout(livenessInterval, CorrelationId, CommandName));
                }
                else
                {
                    EnterTerminal_NoLock(ExchangeState.CanceledOwn, StreamingErrors.CanceledLocally(CorrelationId, CommandName));
                }
            }

            SignalTerminated();
            return sendUnresponsive;
        }

        internal static bool IsTerminalState(ExchangeState state) => state is not (ExchangeState.Active or ExchangeState.Canceling);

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

        private InboundDecision Fail_NoLock(uint statusCode, uint referenceIndex, Exception? error)
        {
            EnterTerminal_NoLock(ExchangeState.Failed, error!);
            return new InboundDecision(InboundAction.Ignore, new OutboundStatus(statusCode, referenceIndex, error!.Message));
        }

        private void EnterTerminal_NoLock(ExchangeState target, Exception? error)
        {
            _state = target;
            _terminalError = error;
        }

        // Runs the terminated callbacks of an exchange that just became terminal, then resolves Completion; called outside the
        // lock by the transitioning thread only. Completion comes last so whoever awaits it sees the exchange fully released.
        private void SignalTerminated()
        {
            List<Action<ExchangeStateMachine>>? callbacks;
            lock (_lock)
            {
                callbacks = _terminatedCallbacks;
                _terminatedCallbacks = null;
            }

            if (callbacks == null)
            {
                return;
            }

            foreach (Action<ExchangeStateMachine> callback in callbacks)
            {
                InvokeTerminatedCallback(callback);
            }

            switch (State)
            {
                case ExchangeState.Completed:
                    _completion.TrySetResult();
                    break;
                case ExchangeState.CanceledByPeer:
                case ExchangeState.CanceledOwn:
                    _completion.TrySetCanceled();
                    break;
                default:
                    _completion.TrySetException(TerminalError!);
                    break;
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