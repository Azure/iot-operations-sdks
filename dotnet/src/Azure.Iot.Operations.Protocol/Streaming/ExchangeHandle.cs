// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    // What an exchange needs from the endpoint that owns it.
    internal interface IExchangeOwner
    {
        IMqttPubSubClient Client { get; }

        IPayloadSerializer Serializer { get; }

        HybridLogicalClock Clock { get; }

        TimeProvider TimeProvider { get; }

        // Removes the exchange's tombstone, if it is still registered.
        void Forget(Guid correlationId, IExchangeHandle exchange);
    }

    // One exchange on one side, from its first message until its tombstone is forgotten. It consumes TIn payloads as TEntry entries
    // and produces TOut payloads. The state machine decides; this class does the I/O those decisions call for.
#pragma warning disable CA1001 // Types that own disposable fields should be disposable. Reason: the application may read CancellationToken after the exchange is forgotten, and none of these fields holds unmanaged resources once the exchange timeout has passed.
    internal sealed class ExchangeHandle<TIn, TOut, TEntry> : IExchangeHandle, IResponseStream<TEntry>
#pragma warning restore CA1001
        where TIn : class
        where TOut : class
        where TEntry : class
    {
        private readonly object _lock = new();
        private readonly IExchangeOwner _owner;
        private readonly Guid _correlationId;
        private readonly byte[] _correlationData;
        private readonly TimeSpan _exchangeTimeout;

        // Null when liveness is off.
        private readonly TimeSpan? _livenessInterval;
        private readonly Func<StreamPacket<TIn>, Func<CancellationToken, Task>?, TEntry> _createEntry;

        // Executor only, when the handler acknowledges request entries itself.
        private readonly ManualAckTracker? _acks;

        // Executor only: frees the concurrency slot a running handler holds, synchronously, when the exchange ends.
        private Action? _releaseSlot;
        private readonly ExchangeStateMachine _machine;
        private readonly Channel<TEntry> _consumed;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _canceled = new();
        private readonly TaskCompletionSource<ResponseStreamMetadata> _responseMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenSource? _expired;
        // When Start ran, on the TimeProvider's monotonic clock, which its timers also follow.
        private long _started;
        private string? _publishTopic;
        private uint _sent;
        private LivenessMode _livenessMode;
        private ITimer? _heartbeatTimer;
        private ITimer? _silenceTimer;
        private bool _progressReported;
        private bool _heartbeatDue;
        private ITimer? _forgetTimer;

        internal ExchangeHandle(
            IExchangeOwner owner,
            Guid correlationId,
            bool strict,
            int bufferLimit,
            TimeSpan exchangeTimeout,
            TimeSpan? livenessInterval,
            LivenessMode livenessMode,
            bool manualAck,
            string? publishTopic,
            string? responseTopic,
            Func<StreamPacket<TIn>, Func<CancellationToken, Task>?, TEntry> createEntry)
        {
            _owner = owner;
            _correlationId = correlationId;
            _correlationData = correlationId.ToByteArray();
            _exchangeTimeout = exchangeTimeout;
            _livenessInterval = livenessInterval;
            _livenessMode = livenessMode;
            _acks = manualAck ? new ManualAckTracker() : null;
            _publishTopic = publishTopic;
            ResponseTopic = responseTopic;
            _createEntry = createEntry;
            _machine = new ExchangeStateMachine(isExecutor: responseTopic == null, strict, OnEnded);
            _consumed = Channel.CreateBounded<TEntry>(bufferLimit);
        }

        public Task Completion => _machine.Completion;

        public CancellationToken CancellationToken => _canceled.Token;

        public bool IsCanceled => _machine.IsCanceled;

        public bool HasTimedOut => _machine.HasTimedOut;

        public IAsyncEnumerable<TEntry> Entries => _consumed.Reader.ReadAllAsync();

        public Task<ResponseStreamMetadata> StreamMetadata => _responseMetadata.Task;

        // Invoker only: the topic its responses arrive on, carried on every request-direction message so the executor knows where
        // to reply.
        internal string? ResponseTopic { get; }

        // The error the consumed stream ended with.
        internal AkriMqttException? Error => _machine.StreamError;

        public Dictionary<string, string>? GetCancellationRequestUserProperties() => _machine.PeerCancelProperties;

        public async Task CancelAsync(Dictionary<string, string>? userProperties = null, CancellationToken cancellationToken = default)
        {
            if (userProperties != null)
            {
                StreamHeaderCodec.ThrowIfReserved(userProperties);
            }

            Send(_machine.Cancel(userProperties).Reply);
            await Completion.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }

        public LivenessMode LivenessMode
        {
            get
            {
                lock (_lock)
                {
                    return _livenessMode;
                }
            }

            set
            {
                if (ResponseTopic != null)
                {
                    throw AkriMqttException.GetConfigurationInvalidException(nameof(LivenessMode), value, "An invoker always sends its heartbeats automatically.");
                }

                bool send;
                lock (_lock)
                {
                    _livenessMode = value;
                    send = _heartbeatDue && value == LivenessMode.Automatic;
                    if (send)
                    {
                        _heartbeatDue = false;
                    }
                }

                if (send)
                {
                    _ = SendAsync(Outgoing.Heartbeat);
                }
            }
        }

        public void ReportProgress()
        {
            bool send;
            lock (_lock)
            {
                send = _heartbeatDue;
                _heartbeatDue = false;
                _progressReported = !send;
            }

            if (send)
            {
                _ = SendAsync(Outgoing.Heartbeat);
            }
        }

        // Starts the exchange timeout and, with liveness on, the heartbeat and silence timers: the invoker before it sends its first
        // request, the executor on the first message it received.
        internal void Start()
        {
            _started = _owner.TimeProvider.GetTimestamp();
            _expired = new CancellationTokenSource(_exchangeTimeout, _owner.TimeProvider);
            _expired.Token.Register(() => _machine.ExchangeTimedOut(_exchangeTimeout));
            if (_livenessInterval is TimeSpan interval)
            {
                lock (_lock)
                {
                    // Checked under the lock OnEnded disposes the timers under, so an exchange that is already a tombstone gets none.
                    if (!_machine.IsTerminal)
                    {
                        _heartbeatTimer = _owner.TimeProvider.CreateTimer(_ => OnHeartbeatDue(), null, interval, Timeout.InfiniteTimeSpan);
                        _silenceTimer = _owner.TimeProvider.CreateTimer(_ => Send(_machine.LivenessTimedOut(interval).Reply), null, StreamHeaderCodec.Limit(interval * 3), Timeout.InfiniteTimeSpan);
                    }
                }
            }
        }

        // Executor: decides on the message that may begin the exchange. The endpoint applies the decision once it has registered it.
        internal Decision Begin(StreamPacket<TIn> packet, bool atCapacity) => _machine.Begin(packet, atCapacity);

        // Executor: set before Start, so nothing can end the exchange before it holds the slot.
        internal void HoldSlot(Action release) => _releaseSlot = release;

        // Runs on the MQTT receive callback, so it never waits and never runs application code.
        internal void OnMessage(StreamPacket<TIn> packet, MqttApplicationMessageReceivedEventArgs args)
        {
            lock (_lock)
            {
                if (packet.ResponseTopic != null)
                {
                    _publishTopic = packet.ResponseTopic;
                }

                _silenceTimer?.Change(StreamHeaderCodec.Limit(_livenessInterval!.Value * 3), Timeout.InfiniteTimeSpan);
            }

            Apply(packet, _machine.OnPacket(packet), args);
        }

        internal void Apply(StreamPacket<TIn> packet, Decision decision, MqttApplicationMessageReceivedEventArgs args)
        {
            if (decision.Effect == Effect.Deliver)
            {
                _responseMetadata.TrySetResult(new ResponseStreamMetadata(packet.Message));

                // Held before the entry is buffered, so the handler cannot acknowledge it first.
                Func<CancellationToken, Task>? acknowledge = _acks?.Hold(packet.Index, packet.Timestamp!, args);
                if (!_consumed.Writer.TryWrite(_createEntry(packet, acknowledge)))
                {
                    decision = _machine.Overflow(packet.Index);
                }
            }
            else if (decision.Effect == Effect.CloseConsumed)
            {
                _responseMetadata.TrySetResult(new ResponseStreamMetadata(packet.Message));
                _consumed.Writer.TryComplete();
            }
            else if (packet.Form == StreamForm.Data && packet.Timestamp != null)
            {
                _acks?.NotDelivered(packet.Index, packet.Timestamp, args);
            }

            Send(decision.Reply);
        }

        // Ends the exchange locally, sending nothing.
        internal void Abort() => _machine.Abort();

        internal void End(AkriMqttException error) => _machine.Failed(error);

        // Executor: runs the application's handler and produces the stream it returns.
        internal void Run(Func<IAsyncEnumerable<IStreamEntry<TOut>>> handler)
        {
            _ = Task.Run(async () =>
            {
                IAsyncEnumerator<IStreamEntry<TOut>> entries;
                try
                {
                    entries = handler().GetAsyncEnumerator(_canceled.Token);
                }
                catch (Exception ex)
                {
                    Fail(StreamingErrors.StreamFailed(ex));
                    return;
                }

                await ProduceAsync(entries).ConfigureAwait(false);
            });
        }

        // Sends the remaining entries one at a time, each once the broker accepted the previous one, then last. It first returns to
        // the caller, so an invoker's call returns after its first request.
        internal async Task ProduceAsync(IAsyncEnumerator<IStreamEntry<TOut>> entries)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                while (await entries.MoveNextAsync().ConfigureAwait(false))
                {
                    if (!await SendAsync(entries.Current).ConfigureAwait(false))
                    {
                        return;
                    }
                }

                await SendAsync(Outgoing.Last).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(StreamingErrors.StreamFailed(ex));
            }
            finally
            {
                try
                {
                    await entries.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"Disposing the produced stream of exchange {_correlationId} failed: {ex}");
                }
            }
        }

        internal Task<bool> SendAsync(IStreamEntry<TOut> entry) => SendAsync(Outgoing.Data, entry);

        // Every message on this side's topic passes the gate, so it reaches the MQTT client in the order decided, and c:N counts only
        // entries already handed over. Returns whether the broker accepted the message; false when nothing was sent.
        private async Task<bool> SendAsync(Outgoing kind, IStreamEntry<TOut>? entry = null, StatusReply? reply = null)
        {
            Task<MqttClientPublishResult>? puback = null;
            Exception? failure = null;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (kind == Outgoing.Heartbeat)
                {
                    (Heartbeat beat, reply) = _machine.NextHeartbeat();
                    kind = beat switch
                    {
                        Heartbeat.Alive => Outgoing.Alive,
                        Heartbeat.Last => Outgoing.RepeatedLast,
                        Heartbeat.Cancel => Outgoing.Status,
                        _ => Outgoing.Heartbeat,
                    };
                }

                string? timestamp = kind is Outgoing.Status or Outgoing.Heartbeat ? null : await _owner.Clock.UpdateNowAsync(maxClockDrift: TimeSpan.MaxValue).ConfigureAwait(false);
                MqttApplicationMessage? message = Build(kind, entry, reply, timestamp);
                if (message != null)
                {
                    try
                    {
                        puback = _owner.Client.PublishAsync(message, _expired!.Token);
                    }
                    catch (Exception ex)
                    {
                        puback = Task.FromException<MqttClientPublishResult>(ex);
                    }

                    if (kind == Outgoing.Data)
                    {
                        _sent++;
                    }
                    else if (kind == Outgoing.Last)
                    {
                        _machine.ProducedClosed();
                    }

                    RestartHeartbeat();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                _gate.Release();
            }

            if (failure != null)
            {
                Fail(StreamingErrors.StreamFailed(failure));
                return false;
            }

            if (puback == null)
            {
                return false;
            }

            MqttClientPublishResult result;
            try
            {
                result = await puback.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Past the exchange timeout, in-flight publishes are canceled. The client may complete a canceled publish before the
                // timer's own callback runs, so the exchange times out here too; whichever comes second does nothing.
                if (_expired!.IsCancellationRequested)
                {
                    _machine.ExchangeTimedOut(_exchangeTimeout);
                }
                else
                {
                    Fail(StreamingErrors.PublishFailed(null, ex));
                }

                return false;
            }

            if (result.ReasonCode == MqttClientPublishReasonCode.NoMatchingSubscribers)
            {
                _machine.PeerUnreachable(ResponseTopic == null ? StreamingErrors.NoInvoker() : StreamingErrors.NoExecutor());
                return false;
            }

            if (!result.IsSuccess)
            {
                Fail(StreamingErrors.PublishFailed(result.ReasonCode, null));
                return false;
            }

            return true;
        }

        // Builds the next message under the gate, or returns null when the exchange may no longer send it.
        private MqttApplicationMessage? Build(Outgoing kind, IStreamEntry<TOut>? entry, StatusReply? reply, string? timestamp)
        {
            TimeSpan remaining = _exchangeTimeout - _owner.TimeProvider.GetElapsedTime(_started);
            if (kind == Outgoing.Heartbeat || remaining <= TimeSpan.Zero || (kind is Outgoing.Data or Outgoing.Last or Outgoing.Alive && !_machine.CanProduce))
            {
                return null;
            }

            string topic;
            lock (_lock)
            {
                topic = _publishTopic!;
            }

            uint? timeout = ResponseTopic != null ? StreamHeaderCodec.WholeSeconds(remaining) : null;
            uint? liveness = ResponseTopic != null && _livenessInterval != null ? StreamHeaderCodec.WholeSeconds(_livenessInterval.Value) : null;
            MqttApplicationMessage message;
            switch (kind)
            {
                case Outgoing.Data:
                    // c:N counts the entries in 32 bits, so a stream that would need more ends with Failed.
                    if (_sent == uint.MaxValue)
                    {
                        throw new InvalidOperationException($"A stream holds at most {uint.MaxValue} entries.");
                    }

                    TimeSpan expiry = entry!.MessageExpiry ?? remaining;
                    if (expiry <= TimeSpan.Zero)
                    {
                        throw AkriMqttException.GetArgumentInvalidException(null, nameof(entry.MessageExpiry), expiry, "A stream entry's message expiry must be positive.");
                    }

                    message = StreamHeaderCodec.Create(topic, _correlationData, StreamHeaderCodec.Data(_sent, timeout, liveness), StreamHeaderCodec.WholeSeconds(expiry < remaining ? expiry : remaining));
                    StreamHeaderCodec.AddPayload(message, _owner.Serializer.ToBytes(entry.Payload), entry.Metadata.UserData);
                    break;
                case Outgoing.Last or Outgoing.RepeatedLast:
                    message = StreamHeaderCodec.Create(topic, _correlationData, StreamHeaderCodec.Control(_sent, last: true, timeout, liveness), StreamHeaderCodec.WholeSeconds(remaining));
                    break;
                case Outgoing.Alive:
                    message = StreamHeaderCodec.Create(topic, _correlationData, StreamHeaderCodec.Control(_sent, last: false, timeout, liveness), StreamHeaderCodec.WholeSeconds(_livenessInterval!.Value));
                    break;
                default:
                    message = StreamHeaderCodec.Create(topic, _correlationData, StreamHeaderCodec.Status(reply!.Index, timeout, liveness), StreamHeaderCodec.WholeSeconds(remaining));
                    StreamHeaderCodec.AddStatus(message, reply);
                    break;
            }

            if (ResponseTopic != null)
            {
                StreamHeaderCodec.AddRequestProperties(message, ResponseTopic, _owner.Client.ClientId!);
            }

            if (timestamp != null)
            {
                message.AddUserProperty(AkriSystemProperties.Timestamp, timestamp);
            }

            return message;
        }

        // A failure of this side's own stream or publish, reported to the peer with a best-effort Failed status.
        private void Fail(AkriMqttException error) => Send(_machine.Failed(error, StreamHeaderCodec.FailedReply(error)).Reply);

        private void Send(StatusReply? reply)
        {
            if (reply != null)
            {
                _ = SendAsync(Outgoing.Status, reply: reply);
            }
        }

        // Reported-progress mode holds a due alive until progress is reported; a repeated last or Canceled never waits for it.
        private void OnHeartbeatDue()
        {
            bool send;
            lock (_lock)
            {
                send = _livenessMode == LivenessMode.Automatic || _progressReported || _machine.NextHeartbeat().Kind != Heartbeat.Alive;
                _heartbeatDue = !send;
            }

            if (send)
            {
                _ = SendAsync(Outgoing.Heartbeat);
            }
        }

        // Every message sent on this side's topic starts a new liveness interval and clears the progress recorded for the last one.
        private void RestartHeartbeat()
        {
            lock (_lock)
            {
                _progressReported = false;
                _heartbeatDue = false;
                _heartbeatTimer?.Change(_livenessInterval!.Value, Timeout.InfiniteTimeSpan);
            }
        }

        // The terminated callback: production already stops at the gate; the steps below run in the order the design requires, and
        // Completion resolves after them.
        private void OnEnded(AkriMqttException? error)
        {
            if (error != null)
            {
                _ = _canceled.CancelAsync();
                _responseMetadata.TrySetException(error);
                _ = _responseMetadata.Task.Exception;
            }

            _consumed.Writer.TryComplete(_machine.StreamError);
            _acks?.ReleaseAll();
            _releaseSlot?.Invoke();
            lock (_lock)
            {
                _heartbeatTimer?.Dispose();
                _silenceTimer?.Dispose();
                _heartbeatTimer = null;
                _silenceTimer = null;
                _forgetTimer = _owner.TimeProvider.CreateTimer(_ => Forget(), null, StreamHeaderCodec.Limit(_exchangeTimeout * 2), Timeout.InfiniteTimeSpan);
            }
        }

        private void Forget()
        {
            lock (_lock)
            {
                _forgetTimer!.Dispose();
            }

            _owner.Forget(_correlationId, this);
        }

        private enum Outgoing
        {
            Data,
            Last,
            Status,
            Alive,
            RepeatedLast,

            // A heartbeat still to be decided under the gate; left as is, nothing is sent.
            Heartbeat,
        }
    }
}
