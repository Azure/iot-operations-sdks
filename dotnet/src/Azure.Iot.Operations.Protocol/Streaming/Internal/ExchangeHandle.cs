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

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// Everything one side needs to run one streaming exchange.
    /// </summary>
    internal sealed class ExchangeHandleOptions
    {
        public required IMqttPubSubClient MqttClient { get; init; }

        public required ApplicationContext ApplicationContext { get; init; }

        public required IPayloadSerializer Serializer { get; init; }

        public required string CommandName { get; init; }

        /// <summary>True on the executor (consuming requests, producing responses).</summary>
        public required bool IsExecutor { get; init; }

        public bool RequireCompleteStream { get; init; }

        /// <summary>The topic this side produces on: the command topic for the invoker, the response topic for the executor.</summary>
        public required string ProducedTopic { get; init; }

        /// <summary>Invoker only: its response topic, which every request-direction message carries.</summary>
        public string? ResponseTopic { get; init; }

        /// <summary>Invoker only: the <c>$partition</c> value.</summary>
        public string? Partition { get; init; }

        /// <summary>Invoker only: the <c>__srcId</c> value.</summary>
        public string? SourceId { get; init; }

        public required TimeSpan ExchangeTimeout { get; init; }

        public TimeSpan? LivenessInterval { get; init; }

        public LivenessMode LivenessMode { get; init; } = LivenessMode.Automatic;

        public required int StreamBufferLimit { get; init; }

        /// <summary>True when the handler acknowledges each consumed entry itself (executor only).</summary>
        public bool ManualAcknowledgement { get; init; }

        public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    }

    /// <summary>
    /// One side of one streaming exchange: the concrete <see cref="IExchangeHandle"/>. It owns the exchange's state machine and
    /// timers, the consumed stream's buffer, and the produced stream, which it hands to the MQTT client one message at a time.
    /// Once the exchange is terminal, only its tombstone is left, kept for twice the exchange timeout and then evicted.
    /// </summary>
    internal sealed class ExchangeHandle<TProduced, TConsumedPayload, TConsumed> : IExchangeHandle, IDisposable
        where TProduced : class
        where TConsumedPayload : class
        where TConsumed : class
    {
        // TimeProvider timers wait at most about 49.7 days, so 3x the liveness interval and the tombstone's 2x the exchange
        // timeout are clamped to the longest exchange timeout.
        private static readonly TimeSpan MaxTimerDueTime = TimeSpan.FromSeconds(StreamingProtocol.MaxIntervalSeconds);

        private readonly ExchangeHandleOptions _options;
        private readonly Func<TConsumedPayload, StreamMessageMetadata, Func<CancellationToken, Task>, TConsumed> _entryFactory;
        private readonly Action<ExchangeHandle<TProduced, TConsumedPayload, TConsumed>> _onEvicted;
        private readonly DateTimeOffset _deadline;
        private readonly uint? _livenessSeconds;
        private readonly Channel<TConsumed> _buffer;
        private readonly ManualAckTracker? _ackTracker;
        private readonly TaskCompletionSource<ResponseStreamMetadata>? _responseMetadata;
        private readonly TaskCompletionSource<bool> _firstEntryAccepted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // None of these has a timer or linked tokens, so none needs disposing.
        private readonly CancellationTokenSource _abortCts = new();
        private readonly CancellationTokenSource _produceCts = new();
        private readonly CancellationTokenSource _deadlineCts = new();

        // Hands messages to the MQTT client one at a time, in the order they are decided (ADR 25 "Publishing order").
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _lock = new();

        private ITimer? _deadlineTimer;
        private StreamRoute _route;
        private ITimer? _livenessTimer;
        private ITimer? _heartbeatTimer;
        private ITimer? _evictionTimer;
        private Task<bool> _lastPublish = Task.FromResult(true);
        private uint _sentDataCount;
        private HybridLogicalClock? _lastTimestamp;
        private DateTimeOffset _lastSentAt;
        private DateTimeOffset _lastReceivedAt;
        private bool _progressReported;
        private LivenessMode _livenessMode;
        private CancellationTokenRegistration _callerRegistration;
        private bool _disposed;

        public ExchangeHandle(
            Guid correlationId,
            ExchangeHandleOptions options,
            Func<TConsumedPayload, StreamMessageMetadata, Func<CancellationToken, Task>, TConsumed> entryFactory,
            Action<ExchangeHandle<TProduced, TConsumedPayload, TConsumed>> onEvicted)
        {
            _options = options;
            _entryFactory = entryFactory;
            _onEvicted = onEvicted;
            StateMachine = new ExchangeStateMachine(options.IsExecutor, options.RequireCompleteStream, correlationId, options.CommandName, options.LivenessInterval);
            _route = new StreamRoute(options.ProducedTopic, correlationId, options.IsExecutor ? null : options.ResponseTopic, options.Partition, options.SourceId);
            _buffer = Channel.CreateBounded<TConsumed>(options.StreamBufferLimit);
            _ackTracker = options.IsExecutor && options.ManualAcknowledgement ? new ManualAckTracker() : null;
            _livenessMode = options.IsExecutor ? options.LivenessMode : LivenessMode.Automatic;
            if (!options.IsExecutor)
            {
                _responseMetadata = new TaskCompletionSource<ResponseStreamMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
                MarkObservedOnFault(_responseMetadata.Task);
            }

            MarkObservedOnFault(StateMachine.Completion);
            StateMachine.RegisterTerminatedCallback(_ => OnTerminated());

            _lastSentAt = _lastReceivedAt = options.TimeProvider.GetUtcNow();
            _deadline = _lastSentAt + options.ExchangeTimeout;
            _deadlineTimer = CreateTimer(options.ExchangeTimeout, OnDeadline);
            if (options.LivenessInterval is TimeSpan interval)
            {
                _livenessSeconds = (uint)Math.Ceiling(interval.TotalSeconds);
                _livenessTimer = CreateTimer(interval * 3, OnLivenessTimer);
                _heartbeatTimer = CreateTimer(interval, OnHeartbeatTimer);
            }
        }

        public ExchangeStateMachine StateMachine { get; }

        public Guid CorrelationId => StateMachine.CorrelationId;

        /// <summary>The topic the consumed stream arrives on: the invoker's response topic, or null on the executor.</summary>
        public string? ConsumedTopic => _options.IsExecutor ? null : _options.ResponseTopic;

        /// <summary>The consumed stream: the buffered entries, then its normal end or the exchange's error.</summary>
        public IAsyncEnumerable<TConsumed> Entries => _buffer.Reader.ReadAllAsync();

        /// <summary>The invoker's response stream metadata.</summary>
        public Task<ResponseStreamMetadata> ResponseMetadata => _responseMetadata!.Task;

        /// <summary>True once the broker accepted the first data entry; false if production ended before that.</summary>
        public Task<bool> FirstEntryAccepted => _firstEntryAccepted.Task;

        public Task Completion => StateMachine.Completion;

        public CancellationToken CancellationToken => _abortCts.Token;

        public bool IsCanceled => StateMachine.IsCanceled;

        public bool HasTimedOut => StateMachine.HasTimedOut;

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
                if (!_options.IsExecutor)
                {
                    throw new InvalidOperationException("The invoker always uses automatic liveness; only an executor can choose the liveness mode of its response stream.");
                }

                lock (_lock)
                {
                    _livenessMode = value;
                }
            }
        }

        public Dictionary<string, string>? GetCancellationRequestUserProperties() => StateMachine.GetCancellationRequestUserProperties();

        public void ReportProgress()
        {
            bool due;
            lock (_lock)
            {
                if (_livenessMode != LivenessMode.ReportedProgress || _options.LivenessInterval is not TimeSpan interval)
                {
                    return;
                }

                _progressReported = true;
                due = _options.TimeProvider.GetUtcNow() - _lastSentAt >= interval;
            }

            // Progress reported after the interval has already passed goes out at once rather than at the next interval.
            if (due && StateMachine.CanProduce)
            {
                StreamingProtocol.Observe(SendControlAsync(StreamControlWord.Alive));
            }
        }

        public async Task CancelAsync(Dictionary<string, string>? userProperties = null, CancellationToken cancellationToken = default)
        {
            StreamHeaderCodec.ValidateUserProperties(userProperties, _options.CommandName);

            if (StateMachine.TryInitiateCancel(userProperties))
            {
                Cancel(_produceCts);
                StreamingProtocol.Observe(SendStatusAsync(new OutboundStatus(StreamStatusCode.Canceled, UserProperties: StateMachine.OutgoingCancellationUserProperties)));
            }

            try
            {
                await Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Completion.IsCanceled)
            {
                // The exchange ended by cancellation, which is what was asked for.
            }
        }

        /// <summary>
        /// Makes a best-effort cancellation of the exchange when <paramref name="cancellationToken"/> is signaled.
        /// </summary>
        public void CancelWhenSignaled(CancellationToken cancellationToken)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                return;
            }

            CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(
                static state => ((ExchangeHandle<TProduced, TConsumedPayload, TConsumed>)state!).CancelInBackground(),
                this);

            lock (_lock)
            {
                if (!StateMachine.IsTerminal)
                {
                    _callerRegistration = registration;
                    return;
                }
            }

            registration.Unregister();
        }

        /// <summary>
        /// Requests a cancellation without waiting for it, if the exchange is still running.
        /// </summary>
        public void CancelInBackground()
        {
            if (!StateMachine.IsTerminal)
            {
                StreamingProtocol.Observe(CancelAsync());
            }
        }

        /// <summary>
        /// Produces this side's stream: takes each entry from the application's stream only after the broker accepted the previous
        /// one, then ends the stream with <c>last</c> when the application's stream completes, or with <c>Failed</c> when it throws.
        /// </summary>
        public async Task ProduceAsync<TEntry>(IAsyncEnumerable<TEntry> entries, Func<TEntry, (TProduced Payload, StreamMessageMetadata Metadata, TimeSpan? MessageExpiry)> select)
        {
            CancellationToken produceToken = _produceCts.Token;
            IAsyncEnumerator<TEntry>? enumerator = null;
            try
            {
                enumerator = entries.GetAsyncEnumerator(produceToken);
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception) when (produceToken.IsCancellationRequested)
                    {
                        // Production was already stopped: whatever the application's stream raised while abandoning its work changes nothing.
                        return;
                    }

                    if (!hasNext)
                    {
                        if (!_options.IsExecutor && _sentDataCount == 0)
                        {
                            // c:0:last would be a protocol violation on the request direction, so an empty request stream fails locally.
                            StateMachine.TryFail(AkriMqttException.GetArgumentInvalidException(_options.CommandName, "requests", null, "The request stream must contain at least one entry."));
                        }
                        else
                        {
                            await SendControlAsync(StreamControlWord.Last, closesStream: true).ConfigureAwait(false);
                        }

                        return;
                    }

                    (TProduced payload, StreamMessageMetadata metadata, TimeSpan? messageExpiry) = select(enumerator.Current);
                    if (!await SendDataAsync(payload, metadata ?? new StreamMessageMetadata(), messageExpiry).WaitAsync(produceToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (produceToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                FailProducing(StreamingErrors.LocalStreamFailure(ex, CorrelationId, _options.CommandName));
            }
            finally
            {
                _firstEntryAccepted.TrySetResult(false);
                if (enumerator != null)
                {
                    try
                    {
                        await enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Production already ended; a failure while abandoning the application's stream changes nothing.
                    }
                }
            }
        }

        /// <summary>
        /// Ends the exchange because this side's own stream failed, with a best-effort <c>Failed</c> unless its <c>last</c> already
        /// went out. A canceling side has already stopped producing, so its cancellation handshake ends the exchange instead.
        /// </summary>
        public void FailProducing(AkriMqttException error)
        {
            if (StateMachine.TryFailLocalStream(error, out bool sendFailed) && sendFailed)
            {
                StreamingApplicationException? applicationError = error as StreamingApplicationException;
                StreamingProtocol.Observe(SendStatusAsync(new OutboundStatus(
                    StreamStatusCode.Failed,
                    StatusMessage: error.Message,
                    ApplicationErrorCode: applicationError?.ErrorCode,
                    ApplicationErrorPayload: applicationError?.ErrorPayload)));
            }
        }

        /// <summary>
        /// Applies a received, wire-valid message for this exchange.
        /// </summary>
        public void Receive(StreamIncomingPacket packet, MqttApplicationMessageReceivedEventArgs args)
        {
            MarkReceived();

            // Every request-direction message carries the response topic, so the executor replies where the latest one says.
            if (_options.IsExecutor && packet.ResponseTopic is string responseTopic && responseTopic != _route.Topic)
            {
                _route = _route with { Topic = responseTopic };
            }

            InboundDecision decision = StateMachine.OnPacket(packet);
            switch (decision.Action)
            {
                case InboundAction.AcceptData:
                    AcceptData(packet, args);
                    break;
                case InboundAction.AckDuplicate:
                    _ackTracker?.HandleDuplicateRedelivery(AckKey(packet), args);
                    break;
                case InboundAction.ConsumedStreamClosed:
                    _buffer.Writer.TryComplete();
                    _responseMetadata?.TrySetResult(new ResponseStreamMetadata());
                    break;
            }

            Reply(decision);
        }

        /// <summary>
        /// Ends the exchange because a message for it broke the wire contract, answering with the error status.
        /// </summary>
        public void ReceiveViolation(StreamProtocolViolation violation)
        {
            MarkReceived();
            Reject(OutboundStatus.For(violation), StreamingProtocol.ViolationToError(violation, CorrelationId, _options.CommandName));
        }

        /// <summary>
        /// Ends the exchange with <paramref name="error"/> because of a received message, answering with <paramref name="reply"/>.
        /// </summary>
        public void Reject(OutboundStatus reply, Exception error) => Reply(StateMachine.Reject(reply, error));

        /// <summary>
        /// Ends the exchange if it is still running, and releases its timers.
        /// </summary>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
            }

            StateMachine.TryFail(StreamingErrors.LocalStreamFailure(new ObjectDisposedException(GetType().Name), CorrelationId, _options.CommandName));
            lock (_lock)
            {
                _deadlineTimer?.Dispose();
                _deadlineTimer = null;
                _evictionTimer?.Dispose();
                _evictionTimer = null;
            }
        }

        private void AcceptData(StreamIncomingPacket packet, MqttApplicationMessageReceivedEventArgs args)
        {
            TConsumedPayload payload;
            try
            {
                payload = _options.Serializer.FromBytes<TConsumedPayload>(packet.Payload, packet.ContentType, packet.PayloadFormatIndicator);
            }
            catch (Exception ex)
            {
                ReceiveViolation(StreamingProtocol.ClassifyDeserializationFailure(ex, packet));
                return;
            }

            StreamMessageMetadata metadata = new()
            {
                Index = packet.Header.Index,
                Timestamp = packet.Timestamp,
                UserData = new Dictionary<string, string>(packet.ApplicationUserProperties),
            };

            Func<CancellationToken, Task> acknowledge = _ackTracker != null ? _ackTracker.TrackIncomingData(AckKey(packet), args) : static _ => Task.CompletedTask;

            _responseMetadata?.TrySetResult(new ResponseStreamMetadata
            {
                ContentType = packet.ContentType,
                PayloadFormatIndicator = packet.PayloadFormatIndicator,
            });

            if (!_buffer.Writer.TryWrite(_entryFactory(payload, metadata, acknowledge)))
            {
                // An entry held for manual acknowledgement is released when the exchange ends, which the overflow does.
                Reply(StateMachine.OnBufferOverflow(packet.Header.Index));
            }
        }

        private void Reply(InboundDecision decision)
        {
            if (decision.Reply is OutboundStatus status)
            {
                StreamingProtocol.Observe(SendStatusAsync(status));
            }
        }

        private async Task<bool> SendDataAsync(TProduced payload, StreamMessageMetadata metadata, TimeSpan? messageExpiry)
        {
            SerializedPayloadContext serialized = _options.Serializer.ToBytes(payload);

            // Producer pacing: a data entry waits until the broker has accepted the message before it.
            await _lastPublish.ConfigureAwait(false);

            uint index = _sentDataCount;
            bool accepted = await HandOverAsync(
                remainingSeconds =>
                {
                    if (!StateMachine.CanProduce)
                    {
                        return null;
                    }

                    if (index == uint.MaxValue)
                    {
                        throw new InvalidOperationException($"The stream cannot carry more than {uint.MaxValue} entries.");
                    }

                    HybridLogicalClock timestamp = NextTimestamp();
                    MqttApplicationMessage message = StreamHeaderCodec.CreateDataMessage(
                        _route,
                        StreamHeader.ForData(index, RequestTimeout(remainingSeconds), RequestLiveness),
                        StreamHeaderCodec.ComputeDataMessageExpirySeconds(messageExpiry, remainingSeconds),
                        timestamp,
                        serialized,
                        metadata.UserData);
                    _sentDataCount++;
                    metadata.SetIndex(index);
                    metadata.SetTimestamp(timestamp);
                    lock (_lock)
                    {
                        _progressReported = false;
                    }

                    return message;
                },
                $"stream entry {index}").ConfigureAwait(false);

            if (accepted)
            {
                _firstEntryAccepted.TrySetResult(true);
            }

            return accepted;
        }

        private Task<bool> SendControlAsync(StreamControlWord word, bool closesStream = false) =>
            HandOverAsync(
                remainingSeconds =>
                {
                    // This side's own last is decided under the gate, so neither an entry nor a last can follow its cancellation.
                    if (closesStream && !StateMachine.MarkProducedLast())
                    {
                        return null;
                    }

                    bool isAlive = word == StreamControlWord.Alive;
                    if (isAlive)
                    {
                        lock (_lock)
                        {
                            _progressReported = false;
                        }
                    }

                    return StreamHeaderCodec.CreateControlMessage(
                        _route,
                        StreamHeader.ForControl(_sentDataCount, word, RequestTimeout(remainingSeconds), RequestLiveness),
                        isAlive ? _livenessSeconds ?? remainingSeconds : remainingSeconds,
                        NextTimestamp());
                },
                word == StreamControlWord.Alive ? "'alive' control message" : "'last' control message");

        private Task<bool> SendStatusAsync(OutboundStatus status) =>
            HandOverAsync(
                remainingSeconds => StreamHeaderCodec.CreateStatusMessage(
                    _route,
                    StreamHeader.ForStatus(status.ReferenceIndex, RequestTimeout(remainingSeconds), RequestLiveness),
                    remainingSeconds,
                    status),
                $"status message ({status.StatusCode})");

        // Hands one message to the MQTT client under the gate, so messages go out in the order they are decided and c:N counts
        // exactly the data entries handed over before it. Nothing is sent once the exchange timeout has passed, or when build
        // decides against it. Returns whether the broker accepted the message.
        private async Task<bool> HandOverAsync(Func<uint, MqttApplicationMessage?> build, string what)
        {
            Task<bool> accepted;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!StreamHeaderCodec.TryComputeRemainingTimeoutSeconds(_deadline - _options.TimeProvider.GetUtcNow(), out uint remainingSeconds)
                    || build(remainingSeconds) is not MqttApplicationMessage message)
                {
                    return false;
                }

                Task<MqttClientPublishResult> publish;
                try
                {
                    publish = _options.MqttClient.PublishAsync(message, _deadlineCts.Token);
                }
                catch (Exception ex)
                {
                    publish = Task.FromException<MqttClientPublishResult>(ex);
                }

                accepted = ObservePublishAsync(publish, what);
                _lastPublish = accepted;
                lock (_lock)
                {
                    _lastSentAt = _options.TimeProvider.GetUtcNow();
                }
            }
            finally
            {
                _gate.Release();
            }

            return await accepted.ConfigureAwait(false);
        }

        // Maps the broker's answer to a message onto the exchange. IsSuccess is also true for `no matching subscribers`, which
        // means the peer is gone; a failure reason code ends the exchange.
        private async Task<bool> ObservePublishAsync(Task<MqttClientPublishResult> publish, string what)
        {
            MqttClientPublishResult result;
            try
            {
                result = await publish.WaitAsync(_deadlineCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_deadlineCts.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                FailProducing(StreamingErrors.LocalStreamFailure(ex, CorrelationId, _options.CommandName));
                return false;
            }

            if (result.ReasonCode == MqttClientPublishReasonCode.NoMatchingSubscribers)
            {
                StateMachine.OnNoMatchingSubscribers();
                return false;
            }

            if (!result.IsSuccess)
            {
                FailProducing(StreamingErrors.BrokerRejected(result.ReasonCode, what, CorrelationId, _options.CommandName));
                return false;
            }

            return true;
        }

        // The HLC timestamp of a data entry, alive or last: the wall clock in whole milliseconds, but always later than this
        // stream's previous one, so a consumer never takes a new message for a redelivery even if the wall clock steps back.
        private HybridLogicalClock NextTimestamp()
        {
            DateTime now = DateTime.UtcNow;
            now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
            string nodeId = _options.ApplicationContext.ApplicationHlc.NodeId;
            _lastTimestamp = _lastTimestamp == null || now > _lastTimestamp.Timestamp
                ? new HybridLogicalClock(now, 0, nodeId)
                : new HybridLogicalClock(_lastTimestamp.Timestamp, _lastTimestamp.Counter + 1, nodeId);
            return _lastTimestamp;
        }

        // Only request-direction messages carry the remaining exchange timeout and the liveness interval.
        private uint? RequestTimeout(uint remainingSeconds) => _options.IsExecutor ? null : remainingSeconds;

        private uint? RequestLiveness => _options.IsExecutor ? null : _livenessSeconds;

        private void MarkReceived()
        {
            lock (_lock)
            {
                _lastReceivedAt = _options.TimeProvider.GetUtcNow();
            }
        }

        private void OnDeadline()
        {
            // The state machine ends first, so whoever wakes up on the deadline token sees why.
            StateMachine.OnExchangeTimeout(_options.ExchangeTimeout);
            Cancel(_deadlineCts);
        }

        // Fires 3x the liveness interval after the last message from the peer. A message only records when it arrived; the timer
        // checks that when it fires, and waits for the rest of the interval if one arrived since.
        private void OnLivenessTimer()
        {
            TimeSpan interval = _options.LivenessInterval!.Value;
            lock (_lock)
            {
                if (_livenessTimer == null || !IsDue(_livenessTimer, _lastReceivedAt + (interval * 3)))
                {
                    return;
                }
            }

            if (StateMachine.OnLivenessTimeout(interval))
            {
                StreamingProtocol.Observe(SendStatusAsync(new OutboundStatus(
                    StreamStatusCode.Unresponsive,
                    StatusMessage: $"Nothing was heard from the peer for {(interval * 3).TotalSeconds} s (3x the liveness interval).")));
            }
        }

        // Fires once this side has sent nothing for the liveness interval, the same way: sending only records the time.
        private void OnHeartbeatTimer()
        {
            TimeSpan interval = _options.LivenessInterval!.Value;
            bool hasProgress;
            lock (_lock)
            {
                if (_heartbeatTimer == null || !IsDue(_heartbeatTimer, _lastSentAt + interval))
                {
                    return;
                }

                _heartbeatTimer.Change(Clamp(interval), Timeout.InfiniteTimeSpan);
                hasProgress = _livenessMode == LivenessMode.Automatic || _progressReported;
            }

            Task heartbeat = StateMachine.GetHeartbeatKind() switch
            {
                HeartbeatKind.Alive when hasProgress => SendControlAsync(StreamControlWord.Alive),
                HeartbeatKind.RepeatLast => SendControlAsync(StreamControlWord.Last),
                HeartbeatKind.ReissueCanceled => SendStatusAsync(new OutboundStatus(StreamStatusCode.Canceled, UserProperties: StateMachine.OutgoingCancellationUserProperties)),
                _ => Task.CompletedTask,
            };
            StreamingProtocol.Observe(heartbeat);
        }

        private void OnTerminated()
        {
            // Production stops before the abort token fires and before the consumed stream ends, so an application stream that
            // ends on either is not taken for a failure.
            Cancel(_produceCts);
            if (StateMachine.State != ExchangeState.Completed)
            {
                Cancel(_abortCts);
            }

            if (StateMachine.ConsumedStreamError is Exception consumedError)
            {
                _buffer.Writer.TryComplete(consumedError);
            }
            else
            {
                _buffer.Writer.TryComplete();
            }

            if (StateMachine.TerminalError is Exception terminalError)
            {
                _responseMetadata?.TrySetException(terminalError);
            }
            else
            {
                _responseMetadata?.TrySetResult(new ResponseStreamMetadata());
            }

            if (_ackTracker != null)
            {
                StreamingProtocol.Observe(_ackTracker.AcknowledgeAllRemainingAsync());
            }

            CancellationTokenRegistration callerRegistration;
            lock (_lock)
            {
                callerRegistration = _callerRegistration;

                // Only the tombstone is left: the state machine with its de-duplication watermarks, kept for twice the exchange
                // timeout, or the longest a timer can wait, which still outlasts every message of the exchange.
                _livenessTimer?.Dispose();
                _livenessTimer = null;
                _heartbeatTimer?.Dispose();
                _heartbeatTimer = null;
                if (!_disposed)
                {
                    _evictionTimer = CreateTimer(_options.ExchangeTimeout * 2, Evict);
                }
            }

            callerRegistration.Unregister();
        }

        private void Evict()
        {
            _onEvicted(this);
            Dispose();
        }

        private ITimer CreateTimer(TimeSpan dueTime, Action callback) =>
            _options.TimeProvider.CreateTimer(static state => ((Action)state!)(), callback, Clamp(dueTime), Timeout.InfiniteTimeSpan);

        // The liveness and heartbeat timers only record when messages go in or out, so one that fires before its due time
        // re-arms for the rest. Called under the lock.
        private bool IsDue(ITimer timer, DateTimeOffset dueAt)
        {
            TimeSpan remaining = dueAt - _options.TimeProvider.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return true;
            }

            timer.Change(Clamp(remaining), Timeout.InfiniteTimeSpan);
            return false;
        }

        private static TimeSpan Clamp(TimeSpan duration) => duration < MaxTimerDueTime ? duration : MaxTimerDueTime;

        // A callback the application registered on a token that throws must not stop the exchange's cleanup.
        private void Cancel(CancellationTokenSource source)
        {
            try
            {
                source.Cancel();
            }
            catch (AggregateException ex)
            {
                Trace.TraceWarning($"A callback registered on a cancellation token of streaming exchange {CorrelationId} threw: {ex.Message}");
            }
        }

        private static (uint Index, HybridLogicalClock Timestamp) AckKey(StreamIncomingPacket packet) => (packet.Header.Index, packet.Timestamp!);

        // The exchange's own outcome tasks fault whenever it fails, which the application is told about. This only keeps one nobody
        // awaits from being reported as unobserved, without the warning StreamingProtocol.Observe traces for a background send.
        private static void MarkObservedOnFault(Task task) =>
            task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Protocol helpers shared by the streaming invoker and executor.
    /// </summary>
    internal static class StreamingProtocol
    {
        /// <summary>
        /// The longest exchange timeout or liveness interval, in whole seconds (about 49.7 days): the longest a
        /// <see cref="TimeProvider"/> timer can wait, <c>uint.MaxValue - 1</c> ms. The invoker rejects longer values, and the
        /// executor limits a longer <c>timeout_length</c> or <c>liveness_interval</c> from another SDK to it.
        /// </summary>
        public const uint MaxIntervalSeconds = (uint.MaxValue - 1) / 1000;

        /// <summary>
        /// The error reported locally for a protocol violation this side detected on a received message.
        /// </summary>
        public static AkriMqttException ViolationToError(StreamProtocolViolation violation, Guid correlationId, string? commandName)
        {
            string message = $"Protocol violation: {violation.StatusMessage}";
            return violation.StatusCode switch
            {
                StreamStatusCode.VersionNotSupported => StreamingErrors.UnsupportedVersion(false, correlationId, violation.RequestedProtocolVersion, StreamingVersion.SupportedMajorVersions, message, commandName),
                StreamStatusCode.UnsupportedMediaType => StreamingErrors.UnsupportedMediaType(false, correlationId, violation.InvalidPropertyValue, message, commandName),
                _ => StreamingErrors.BadRequest(false, correlationId, message, violation.InvalidPropertyName, violation.InvalidPropertyValue, commandName),
            };
        }

        /// <summary>
        /// Classifies a payload the serializer could not deserialize: an unsupported content type or payload format indicator is
        /// <c>415</c>, anything else <c>400</c>.
        /// </summary>
        public static StreamProtocolViolation ClassifyDeserializationFailure(Exception error, StreamIncomingPacket packet)
        {
            if (error is AkriMqttException { Kind: AkriMqttErrorKind.HeaderInvalid, HeaderName: StreamingErrors.ContentTypeHeaderName or StreamingErrors.PayloadFormatIndicatorHeaderName } akriError)
            {
                return new StreamProtocolViolation(
                    StreamStatusCode.UnsupportedMediaType,
                    packet.Header.Index,
                    error.Message,
                    akriError.HeaderName,
                    akriError.HeaderValue ?? packet.ContentType);
            }

            return new StreamProtocolViolation(StreamStatusCode.BadRequest, packet.Header.Index, $"The payload could not be deserialized: {error.Message}");
        }

        /// <summary>
        /// Observes a background task so that its failure is traced rather than left unobserved.
        /// </summary>
        public static void Observe(Task task)
        {
            if (task.IsCompletedSuccessfully)
            {
                return;
            }

            task.ContinueWith(
                static t => Trace.TraceWarning($"A background streaming operation failed: {t.Exception?.GetBaseException().Message}"),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
