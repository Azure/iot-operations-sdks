// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    internal enum ExchangeState
    {
        // Executor only: before the message that begins the exchange.
        New,
        Active,
        Canceling,
        Completed,
        Canceled,
        Failed,
        TimedOut,
    }

    internal enum Effect
    {
        None,
        Deliver,
        CloseConsumed,
    }

    internal enum Heartbeat
    {
        None,
        Alive,
        Last,
        Cancel,
    }

    internal readonly record struct Decision(Effect Effect, StatusReply? Reply = null);

    // The only holder of an exchange's state. Every method decides under one lock and does no I/O; the terminated callback runs
    // after the lock is released, then Completion resolves.
    internal sealed class ExchangeStateMachine
    {
        private readonly object _lock = new();
        private readonly bool _isExecutor;
        private readonly bool _strict;
        private readonly Action _terminated;
        private readonly HlcDeduplicator _deduplicator;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ExchangeState _state;
        private bool _producedClosed;
        private bool _consumedClosed;
        private bool _answeredPeerCancel;
        private uint _expectedIndex;
        private string? _expectedProducer;
        private Dictionary<string, string>? _ownCancelProperties;
        private Dictionary<string, string>? _peerCancelProperties;
        private AkriMqttException? _error;

        internal ExchangeStateMachine(bool isExecutor, bool strict, Action terminated)
        {
            _isExecutor = isExecutor;
            _strict = strict;
            _terminated = terminated;
            _deduplicator = new HlcDeduplicator(reclaimsAfterTakeover: isExecutor);
            _state = isExecutor ? ExchangeState.New : ExchangeState.Active;
        }

        internal Task Completion => _completion.Task;

        internal bool CanProduce
        {
            get
            {
                lock (_lock)
                {
                    return _state == ExchangeState.Active && !_producedClosed;
                }
            }
        }

        internal bool IsCanceled => State == ExchangeState.Canceled;

        internal bool HasTimedOut => State == ExchangeState.TimedOut;

        internal bool IsTerminal => State >= ExchangeState.Completed;

        // The error the consumed stream ends with: null when the peer's last closed it, whatever ended the exchange afterwards.
        internal AkriMqttException? StreamError
        {
            get
            {
                lock (_lock)
                {
                    return _consumedClosed ? null : _error;
                }
            }
        }

        internal Dictionary<string, string>? PeerCancelProperties
        {
            get
            {
                lock (_lock)
                {
                    return _peerCancelProperties;
                }
            }
        }

        private ExchangeState State
        {
            get
            {
                lock (_lock)
                {
                    return _state;
                }
            }
        }

        // Executor: applies the unknown-correlation rules to the message that may begin the exchange. No reply and no effect means
        // discard; a reply without Deliver leaves a tombstone.
        internal Decision Begin<T>(StreamPacket<T> packet, bool atCapacity)
            where T : class
        {
            return Decide(() =>
            {
                if (_state != ExchangeState.New || packet.ResponseTopic == null)
                {
                    return default;
                }

                switch (packet.Form)
                {
                    case StreamForm.Alive:
                        return default;
                    case StreamForm.Status:
                        return packet.Violation == null && packet.Status == StreamHeaderCodec.Canceled ? AnswerCancel(packet) : default;
                    case StreamForm.Last when packet.Violation == null:
                        // last never begins an exchange; above 0 every request went to an earlier executor (TLA+ fix 2).
                        return packet.Index == 0 ? Violation(LastAtZero(packet)) : Incomplete(StreamingErrors.Incomplete(0, packet.Index, false), packet.Index);
                }

                if (packet.Violation != null)
                {
                    return Violation(packet.Violation);
                }

                // Strict completeness rejects a takeover here: the first entry must be index 0.
                _state = ExchangeState.Active;
                Decision decision = OnData(packet);
                if (decision.Effect == Effect.Deliver && atCapacity)
                {
                    const string busy = "The executor runs as many exchanges as it allows.";
                    return Terminate(ExchangeState.Failed, StreamingErrors.Busy(busy), new StatusReply(StreamHeaderCodec.Busy, 0, busy));
                }

                return decision;
            });
        }

        internal Decision OnPacket<T>(StreamPacket<T> packet)
            where T : class
        {
            return Decide(() =>
            {
                if (_state >= ExchangeState.Completed)
                {
                    bool reissuedCancel = _answeredPeerCancel && packet.Violation == null && packet.Form == StreamForm.Status && packet.Status == StreamHeaderCodec.Canceled;
                    return reissuedCancel ? new(Effect.None, CanceledReply(null)) : default;
                }

                if (packet.Violation != null)
                {
                    return Violation(packet.Violation);
                }

                switch (packet.Form)
                {
                    case StreamForm.Data:
                        return OnData(packet);

                    case StreamForm.Last:
                        if (_isExecutor && packet.Index == 0)
                        {
                            return Violation(LastAtZero(packet));
                        }

                        if (_strict && CheckComplete(packet.Index, packet.Timestamp!, checkIndex: true) is { } lastError)
                        {
                            return Incomplete(lastError, packet.Index);
                        }

                        if (_consumedClosed)
                        {
                            return default;
                        }

                        _consumedClosed = true;
                        if (_producedClosed)
                        {
                            _state = ExchangeState.Completed;
                        }

                        return new(Effect.CloseConsumed);

                    case StreamForm.Alive:
                        // An alive no newer than the producer's data is a redelivery whose count is stale (TLA+ fix 1).
                        return _strict && CheckComplete(packet.Index, packet.Timestamp!, _deduplicator.IsNewerThanData(packet.Timestamp!)) is { } aliveError
                            ? Incomplete(aliveError, packet.Index)
                            : default;

                    default:
                        if (packet.Status == StreamHeaderCodec.Canceled)
                        {
                            return _state == ExchangeState.Active ? AnswerCancel(packet) : Canceled(packet);
                        }

                        return Terminate(
                            packet.Status == StreamHeaderCodec.Unresponsive ? ExchangeState.TimedOut : ExchangeState.Failed,
                            StreamingErrors.FromStatus(packet.Status, packet.Index, packet.Message));
                }
            });
        }

        // The consumer's buffer was full when this entry arrived.
        internal Decision Overflow(uint index)
        {
            return Decide(() =>
            {
                StreamOverflowException error = StreamingErrors.Overflow(index, isRemote: false);
                return Fail(error, new StatusReply(StreamHeaderCodec.Overflow, index, error.Message));
            });
        }

        // Called once this side's last has been handed to the MQTT client.
        internal Decision ProducedClosed()
        {
            return Decide(() =>
            {
                if (_state is ExchangeState.Active or ExchangeState.Canceling)
                {
                    _producedClosed = true;
                    if (_consumedClosed)
                    {
                        _state = ExchangeState.Completed;
                    }
                }

                return default;
            });
        }

        // Starts or repeats this side's cancellation; the reply is the Canceled to send.
        internal Decision Cancel(Dictionary<string, string>? userProperties)
        {
            return Decide(() =>
            {
                if (_state == ExchangeState.Active)
                {
                    _state = ExchangeState.Canceling;
                    _ownCancelProperties = userProperties;
                }

                return _state == ExchangeState.Canceling ? new(Effect.None, CanceledReply(_ownCancelProperties)) : default;
            });
        }

        // What this side sends when it has sent nothing for the liveness interval; Cancel comes with the Canceled to re-issue.
        internal (Heartbeat Kind, StatusReply? Cancel) NextHeartbeat()
        {
            lock (_lock)
            {
                return _state switch
                {
                    ExchangeState.Active => (_producedClosed ? Heartbeat.Last : Heartbeat.Alive, null),
                    ExchangeState.Canceling => (Heartbeat.Cancel, CanceledReply(_ownCancelProperties)),
                    _ => (Heartbeat.None, null),
                };
            }
        }

        internal Decision ExchangeTimedOut(TimeSpan exchangeTimeout)
        {
            return Decide(() => _state switch
            {
                ExchangeState.Active => Terminate(ExchangeState.TimedOut, StreamingErrors.ExchangeTimeout(exchangeTimeout)),
                ExchangeState.Canceling => Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: false)),
                _ => default,
            });
        }

        // Nothing heard from the peer for 3 × the liveness interval. A canceling side has already announced its cancellation.
        internal Decision LivenessTimedOut(TimeSpan livenessInterval)
        {
            return Decide(() =>
            {
                if (_state != ExchangeState.Active)
                {
                    return _state == ExchangeState.Canceling ? Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: false)) : default;
                }

                AkriMqttException error = StreamingErrors.LivenessTimeout(livenessInterval);
                return Terminate(ExchangeState.TimedOut, error, new StatusReply(StreamHeaderCodec.Unresponsive, 0, error.Message));
            });
        }

        // The broker answered `no matching subscribers`: no peer is left, including one that could answer a cancellation.
        internal Decision PeerUnreachable(AkriMqttException error)
        {
            return Decide(() => _state switch
            {
                ExchangeState.Active => Terminate(ExchangeState.Failed, error),
                ExchangeState.Canceling => Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: false)),
                _ => default,
            });
        }

        // A local failure: this side's stream or publish failed, or its session was lost. The reply, if any, is best effort.
        internal Decision Failed(AkriMqttException error, StatusReply? reply = null)
        {
            return Decide(() => Fail(error, reply));
        }

        // Ends the exchange locally as canceled, sending nothing.
        internal Decision Abort()
        {
            return Decide(() => _state < ExchangeState.Completed ? Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: false)) : default);
        }

        private Decision Decide(Func<Decision> decide)
        {
            Decision decision;
            bool ended;
            lock (_lock)
            {
                bool wasTerminal = _state >= ExchangeState.Completed;
                decision = decide();
                ended = !wasTerminal && _state >= ExchangeState.Completed;
            }

            if (ended)
            {
                _terminated();

                // Terminal states never change, so they are read without the lock.
                if (_state == ExchangeState.Completed)
                {
                    _completion.TrySetResult();
                }
                else if (_state == ExchangeState.Canceled)
                {
                    _completion.TrySetCanceled();
                }
                else
                {
                    _completion.TrySetException(_error!);

                    // An application may never await Completion; observing the fault keeps it from surfacing at finalization.
                    _ = _completion.Task.Exception;
                }
            }

            return decision;
        }

        private Decision OnData<T>(StreamPacket<T> packet)
            where T : class
        {
            switch (_deduplicator.Classify(packet.Index, packet.Timestamp!))
            {
                case DedupVerdict.Duplicate:
                    return default;
                case DedupVerdict.Reclaimed:
                    return _consumedClosed ? default : new(Effect.Deliver);
            }

            if (_consumedClosed)
            {
                return Violation(StreamHeaderCodec.HeaderViolation(StreamHeaderCodec.BadRequest, packet.Index, "New data after the stream's last.", AkriSystemProperties.Stream, Stream(packet)));
            }

            if (_strict)
            {
                if (CheckComplete(packet.Index, packet.Timestamp!, checkIndex: true) is { } error)
                {
                    return Incomplete(error, packet.Index);
                }

                _expectedIndex = packet.Index + 1;
            }

            return new(Effect.Deliver);
        }

        // Strict completeness: the first message received fixes the producer; a later one must come from it and, when checked, carry
        // the index expected next.
        private StreamIncompleteException? CheckComplete(uint index, HybridLogicalClock timestamp, bool checkIndex)
        {
            _expectedProducer ??= timestamp.NodeId;
            bool producerChanged = !string.Equals(_expectedProducer, timestamp.NodeId, StringComparison.Ordinal);
            return producerChanged || (checkIndex && index != _expectedIndex) ? StreamingErrors.Incomplete(_expectedIndex, index, producerChanged) : null;
        }

        private Decision AnswerCancel<T>(StreamPacket<T> packet)
            where T : class
        {
            _answeredPeerCancel = true;
            return Canceled(packet) with { Reply = CanceledReply(null) };
        }

        private Decision Canceled<T>(StreamPacket<T> packet)
            where T : class
        {
            Dictionary<string, string> reason = StreamHeaderCodec.UserData(packet.Message);
            _peerCancelProperties = reason.Count > 0 ? reason : null;
            return Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: _answeredPeerCancel));
        }

        private Decision Fail(AkriMqttException error, StatusReply? reply)
        {
            return _state < ExchangeState.Completed ? Terminate(ExchangeState.Failed, error, reply) : default;
        }

        private Decision Violation(StatusReply reply)
        {
            return Terminate(
                ExchangeState.Failed,
                StreamingErrors.ProtocolViolation(reply.Code, reply.Message, name => reply.Properties?.GetValueOrDefault(name), isRemote: false),
                reply);
        }

        private Decision Incomplete(StreamIncompleteException error, uint index)
        {
            return Terminate(ExchangeState.Failed, error, new StatusReply(StreamHeaderCodec.Incomplete, index, error.Message));
        }

        private Decision Terminate(ExchangeState state, AkriMqttException error, StatusReply? reply = null)
        {
            _state = state;
            _error = error;
            return new(Effect.None, reply);
        }

        private static StatusReply LastAtZero<T>(StreamPacket<T> packet)
            where T : class
        {
            return StreamHeaderCodec.HeaderViolation(StreamHeaderCodec.BadRequest, 0, "A request stream's last must follow at least one entry.", AkriSystemProperties.Stream, Stream(packet));
        }

        private static StatusReply CanceledReply(Dictionary<string, string>? userProperties)
        {
            return new StatusReply(StreamHeaderCodec.Canceled, 0, null, userProperties);
        }

        private static string? Stream<T>(StreamPacket<T> packet)
            where T : class
        {
            return StreamHeaderCodec.Property(packet.Message, AkriSystemProperties.Stream);
        }
    }
}
