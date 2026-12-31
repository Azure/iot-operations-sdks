// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    internal enum ExchangeState
    {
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
        Begin,
        Deliver,
        CloseConsumed,
    }

    // What a side hands to its MQTT client.
    internal enum Outgoing
    {
        First,
        Data,
        Last,
        Status,
        Alive,
        RepeatedLast,

        // A heartbeat still to be decided under the gate; left as is, nothing is sent.
        Heartbeat,
    }

    internal readonly record struct Decision(Effect Effect, StatusReply? Reply = null);

    // The only holder of an exchange's state. Every method decides under one lock and does no I/O; the terminated callback runs
    // after the lock is released, then Completion resolves.
    internal sealed class ExchangeStateMachine
    {
        private readonly object _lock = new();
        private readonly bool _strict;
        private readonly Action<AkriMqttException?> _terminated;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ExchangeState _state;
        private bool _producedClosed;
        private bool _consumedClosed;
        private bool _answeredPeerCancel;

        // The consumed stream's producer, once known, and the index that follows the highest one received on it.
        private Guid? _producerId;
        private ulong _nextIndex;
        private Dictionary<string, string>? _ownCancelProperties;
        private Dictionary<string, string>? _peerCancelProperties;
        private AkriMqttException? _error;

        internal ExchangeStateMachine(bool strict, Action<AkriMqttException?> terminated)
        {
            _strict = strict;
            _terminated = terminated;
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

        internal AkriMqttException? Error
        {
            get
            {
                lock (_lock)
                {
                    return _error;
                }
            }
        }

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

        // Executor: applies the unknown-correlation rules to the first message received for an exchange, on a new state machine. No
        // reply and no effect means discard; a reply without Begin leaves a tombstone.
        internal Decision Begin<T>(StreamPacket<T> packet, bool atCapacity)
            where T : class
        {
            return Decide(() =>
            {
                if (packet.ResponseTopic == null)
                {
                    return default;
                }

                switch (packet.Form)
                {
                    case StreamForm.First when packet.Violation == null:
                        if (atCapacity)
                        {
                            const string busy = "The executor runs as many exchanges as it allows.";
                            return Terminate(ExchangeState.Failed, StreamingErrors.Busy(busy), new StatusReply(StreamHeaderCodec.Busy, 0, busy));
                        }

                        _producerId = packet.ProducerId;
                        return new(Effect.Begin);

                    // An unreadable __stream may have been a first.
                    case StreamForm.First or null:
                        return Violation(packet.Violation!);

                    case StreamForm.Data or StreamForm.Last:
                        return Incomplete(StreamingErrors.NotStarted(packet.Index));

                    case StreamForm.Status when packet.Violation == null && packet.Status == StreamHeaderCodec.Canceled:
                        return AnswerCancel(packet);

                    default:
                        return default;
                }
            });
        }

        internal Decision OnPacket<T>(StreamPacket<T> packet)
            where T : class
        {
            return Decide(() =>
            {
                bool status = packet.Violation == null && packet.Form == StreamForm.Status;
                bool canceled = status && packet.Status == StreamHeaderCodec.Canceled;
                if (_state >= ExchangeState.Completed)
                {
                    return canceled && _answeredPeerCancel ? new(Effect.None, CanceledReply(null)) : default;
                }

                // A canceling side ignores everything but what tells it that the peer has ended the exchange.
                if (_state == ExchangeState.Canceling)
                {
                    bool peerCompleted = _producedClosed && packet.Violation == null && packet.Form == StreamForm.Last;
                    return status || peerCompleted ? Canceled(packet) : default;
                }

                if (packet.Violation != null)
                {
                    return Violation(packet.Violation);
                }

                if (canceled)
                {
                    return AnswerCancel(packet);
                }

                if (status)
                {
                    return Terminate(
                        packet.Status == StreamHeaderCodec.Unresponsive ? ExchangeState.TimedOut : ExchangeState.Failed,
                        StreamingErrors.FromStatus(packet.Status, packet.Index, packet.Message));
                }

                _producerId ??= packet.ProducerId;
                if (packet.ProducerId != _producerId)
                {
                    StreamConflictException conflict = StreamingErrors.Conflict(_producerId.Value, packet.ProducerId);
                    return Terminate(ExchangeState.Failed, conflict, new StatusReply(StreamHeaderCodec.Conflict, packet.Index, conflict.Message));
                }

                return packet.Form switch
                {
                    StreamForm.Data => OnData(packet),
                    StreamForm.Last => OnLast(packet.Index),

                    // A lower count is a redelivery of an alive sent before entries that have since arrived.
                    StreamForm.Alive when _strict && packet.Index > _nextIndex => Incomplete(StreamingErrors.Incomplete((uint)_nextIndex, packet.Index)),
                    _ => default,
                };
            });
        }

        // The consumer's buffer was full when this entry arrived.
        internal Decision Overflow(uint index)
        {
            return Decide(() =>
            {
                StreamOverflowException error = StreamingErrors.Overflow(index, isRemote: false);
                return FailActive(error, new StatusReply(StreamHeaderCodec.Overflow, index, error.Message));
            });
        }

        // Called once this side's last has been handed to the MQTT client.
        internal Decision ProducedClosed()
        {
            return Decide(() =>
            {
                _producedClosed = true;
                if (!_consumedClosed)
                {
                    return default;
                }

                // The peer has now completed the exchange, so it will not answer a cancellation.
                if (_state == ExchangeState.Active)
                {
                    _state = ExchangeState.Completed;
                }

                return _state == ExchangeState.Canceling ? CanceledLocally() : default;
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
        internal (Outgoing Kind, StatusReply? Cancel) NextHeartbeat()
        {
            lock (_lock)
            {
                return _state switch
                {
                    ExchangeState.Active => (_producedClosed ? Outgoing.RepeatedLast : Outgoing.Alive, null),
                    ExchangeState.Canceling => (Outgoing.Status, CanceledReply(_ownCancelProperties)),
                    _ => (Outgoing.Heartbeat, null),
                };
            }
        }

        internal Decision ExchangeTimedOut(TimeSpan exchangeTimeout)
        {
            return Decide(() => EndActive(ExchangeState.TimedOut, StreamingErrors.ExchangeTimeout(exchangeTimeout)));
        }

        // Nothing heard from the peer for 3 × the liveness interval. A canceling side has already announced its cancellation.
        internal Decision LivenessTimedOut(TimeSpan livenessInterval)
        {
            AkriMqttException error = StreamingErrors.LivenessTimeout(livenessInterval);
            return Decide(() => EndActive(ExchangeState.TimedOut, error, new StatusReply(StreamHeaderCodec.Unresponsive, 0, error.Message)));
        }

        // Ends the exchange without telling the peer: it is unreachable, or this side's session was lost.
        internal Decision End(AkriMqttException error)
        {
            return Decide(() => EndActive(ExchangeState.Failed, error));
        }

        // This side's stream or publish failed. The reply is best effort, and is dropped after this side's last, whose result is final.
        internal Decision Failed(AkriMqttException error, StatusReply reply)
        {
            return Decide(() => FailActive(error, _producedClosed ? null : reply));
        }

        // Ends the exchange locally as canceled, sending nothing.
        internal Decision Abort()
        {
            return Decide(() => _state < ExchangeState.Completed ? CanceledLocally() : default);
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
                _terminated(_error);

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
            if (packet.Index < _nextIndex)
            {
                return default;
            }

            if (_consumedClosed)
            {
                return Violation(StreamHeaderCodec.HeaderViolation(
                    StreamHeaderCodec.BadRequest,
                    packet.Index,
                    "New data after the stream's last.",
                    AkriSystemProperties.Stream,
                    StreamHeaderCodec.Property(packet.Message, AkriSystemProperties.Stream)));
            }

            if (_strict && packet.Index != _nextIndex)
            {
                return Incomplete(StreamingErrors.Incomplete((uint)_nextIndex, packet.Index));
            }

            _nextIndex = packet.Index + 1ul;
            return new(Effect.Deliver);
        }

        private Decision OnLast(uint count)
        {
            if (_consumedClosed)
            {
                return default;
            }

            if (_strict && count != _nextIndex)
            {
                return Incomplete(StreamingErrors.Incomplete((uint)_nextIndex, count));
            }

            _consumedClosed = true;
            if (_producedClosed)
            {
                _state = ExchangeState.Completed;
            }

            return new(Effect.CloseConsumed);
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
            if (packet.Status == StreamHeaderCodec.Canceled)
            {
                Dictionary<string, string> reason = StreamHeaderCodec.UserData(packet.Message);
                _peerCancelProperties = reason.Count > 0 ? reason : null;
            }

            return Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: _answeredPeerCancel));
        }

        private Decision CanceledLocally() => Terminate(ExchangeState.Canceled, StreamingErrors.Canceled(isRemote: false));

        // A canceling side has already told the peer to stop, so a failure changes nothing for it.
        private Decision FailActive(AkriMqttException error, StatusReply? reply)
        {
            return _state == ExchangeState.Active ? Terminate(ExchangeState.Failed, error, reply) : default;
        }

        // A timeout or a lost peer ends an active exchange as given, and a canceling one as canceled without confirmation.
        private Decision EndActive(ExchangeState state, AkriMqttException error, StatusReply? reply = null)
        {
            return _state switch
            {
                ExchangeState.Active => Terminate(state, error, reply),
                ExchangeState.Canceling => CanceledLocally(),
                _ => default,
            };
        }

        private Decision Violation(StatusReply reply)
        {
            return Terminate(
                ExchangeState.Failed,
                StreamingErrors.ProtocolViolation(reply.Code, reply.Message, name => reply.Properties?.GetValueOrDefault(name), isRemote: false),
                reply);
        }

        private Decision Incomplete(StreamIncompleteException error)
        {
            return Terminate(ExchangeState.Failed, error, new StatusReply(StreamHeaderCodec.Incomplete, error.ActualIndex, error.Message));
        }

        private Decision Terminate(ExchangeState state, AkriMqttException error, StatusReply? reply = null)
        {
            _state = state;
            _error = error;
            return new(Effect.None, reply);
        }

        private static StatusReply CanceledReply(Dictionary<string, string>? userProperties)
        {
            return new StatusReply(StreamHeaderCodec.Canceled, 0, null, userProperties);
        }
    }
}
