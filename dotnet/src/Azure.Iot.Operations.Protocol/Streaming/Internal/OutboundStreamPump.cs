// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// The outcome of handing one message to the MQTT client.
    /// </summary>
    internal enum OutboundPublishOutcome
    {
        /// <summary>The broker accepted the message (PUBACK <c>Success</c>).</summary>
        Accepted,

        /// <summary>The broker answered <c>no matching subscribers</c>: the message reached no one.</summary>
        NoMatchingSubscribers,

        /// <summary>The broker rejected the message (a failure PUBACK), or the MQTT client failed to publish it.</summary>
        Failed,

        /// <summary>
        /// The message was never handed over, or its PUBACK never arrived: the pump stopped, a terminal failure was already
        /// detected, or the exchange deadline passed.
        /// </summary>
        NotSent,

        /// <summary>No heartbeat was due, so nothing was enqueued.</summary>
        NotDue,
    }

    /// <summary>
    /// A status message to send on the produced topic.
    /// </summary>
    /// <param name="StatusCode">The <c>__stat</c> value; must agree with <paramref name="Violation"/> when both are set.</param>
    /// <param name="ReferenceIndex">
    /// For a status about a received message, that message's index; <c>0</c> for a status about the whole exchange.
    /// </param>
    /// <param name="StatusMessage">An optional human-readable <c>__stMsg</c>.</param>
    /// <param name="UserProperties">Application user properties; allowed on a <c>499</c> status only.</param>
    /// <param name="Violation">A protocol violation being reported.</param>
    /// <param name="ApplicationErrorCode">ADR 21 <c>AppErrCode</c>; allowed on a <c>500</c> status only.</param>
    /// <param name="ApplicationErrorPayload">ADR 21 <c>AppErrPayload</c>; allowed on a <c>500</c> status only.</param>
    internal sealed record OutboundStatus(
        uint StatusCode,
        uint ReferenceIndex = 0,
        string? StatusMessage = null,
        IReadOnlyDictionary<string, string>? UserProperties = null,
        StreamProtocolViolation? Violation = null,
        string? ApplicationErrorCode = null,
        string? ApplicationErrorPayload = null);

    /// <summary>
    /// Configuration of an <see cref="OutboundStreamPump{TPayload}"/>.
    /// </summary>
    internal sealed class OutboundStreamPumpOptions
    {
        public required IMqttPubSubClient MqttClient { get; init; }

        public required ApplicationContext ApplicationContext { get; init; }

        public required IPayloadSerializer Serializer { get; init; }

        /// <summary>The topic this side produces on: the command topic for the invoker, the response topic for the executor.</summary>
        public required string Topic { get; init; }

        public required Guid CorrelationId { get; init; }

        /// <summary>True for the invoker (request direction); false for the executor (response direction).</summary>
        public required bool IsRequestDirection { get; init; }

        /// <summary>When the exchange timeout fires, on <see cref="TimeProvider"/>'s clock; nothing is sent after it.</summary>
        public required DateTimeOffset ExchangeDeadline { get; init; }

        /// <summary>Fires at the exchange deadline; bounds every wait for a PUBACK and the application's stream.</summary>
        public CancellationToken ExchangeDeadlineToken { get; init; }

        /// <summary>The invoker's response topic; required on the request direction.</summary>
        public string? ResponseTopic { get; init; }

        /// <summary>The <c>$partition</c> value (the invoker's client id); required on the request direction.</summary>
        public string? Partition { get; init; }

        /// <summary>The optional <c>__srcId</c>; emitted on the request direction only.</summary>
        public string? SourceId { get; init; }

        /// <summary>The liveness interval <c>L</c>; null when liveness is off. Rounded up to whole seconds.</summary>
        public TimeSpan? LivenessInterval { get; init; }

        public LivenessMode LivenessMode { get; init; } = LivenessMode.Automatic;

        public string? CommandName { get; init; }

        public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

        /// <summary>
        /// The most data entries the stream may carry. ADR 25 caps it at <see cref="uint.MaxValue"/> so that <c>c:N</c> stays a
        /// <c>&lt;uint&gt;</c>; a lower value exists for tests.
        /// </summary>
        public uint MaxDataEntries { get; init; } = uint.MaxValue;

        /// <summary>
        /// Called at most once, with the first terminal failure the pump detects: the application's stream threw, the stream
        /// would exceed <see cref="MaxDataEntries"/>, the broker rejected a message, or it answered <c>no matching subscribers</c>
        /// outside a cancellation.
        /// </summary>
        public Action<AkriMqttException>? OnFailed { get; init; }

        /// <summary>
        /// Called at most once, instead of <see cref="OnFailed"/>, when the broker answers <c>no matching subscribers</c> after this
        /// side has handed over a <c>Canceled</c>: no peer is left to answer the cancellation, so canceling completes at once.
        /// </summary>
        public Action? OnNoPeerAfterCancel { get; init; }

        /// <summary>
        /// Called, outside the pump's lock, after each message is handed to the MQTT client; the argument is true when the
        /// message was this side's <c>last</c> (or a repeat of it).
        /// </summary>
        public Action<bool>? OnHandedOver { get; init; }
    }

    /// <summary>
    /// Publishes the stream one side of an exchange produces — data entries, <c>last</c>, <c>alive</c>, and that side's own
    /// statuses — as one serialized sequence on its topic, following ADR 25's publishing order and producer pacing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every message is handed to the MQTT client in the order it was decided. A data entry waits for the PUBACK of the message
    /// before it, and the next entry is taken from the application's stream only after the broker accepted the previous one;
    /// a control or status message is handed over as soon as everything before it has been. The header, HLC timestamp, timeout
    /// and expiry of each message are computed when it is handed over, so <c>c:N</c> counts exactly the data entries already
    /// handed over.
    /// </para>
    /// <para>
    /// Liveness: the owner calls <see cref="SendHeartbeatIfDueAsync"/> on its timer. A heartbeat is due when nothing was handed
    /// over for <c>L</c>; it is a re-issued <c>Canceled</c> while canceling, a repeated <c>last</c> after this side's <c>last</c>,
    /// and otherwise an <c>alive</c> — in <see cref="LivenessMode.ReportedProgress"/> only when progress was reported since the
    /// last data entry or <c>alive</c>.
    /// </para>
    /// </remarks>
    /// <typeparam name="TPayload">The payload type of the produced entries.</typeparam>
    internal sealed class OutboundStreamPump<TPayload> : IAsyncDisposable
        where TPayload : class
    {
        private readonly OutboundStreamPumpOptions _options;
        private readonly object _lock = new();
        private readonly LinkedList<OutboundItem> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly CancellationTokenSource _produceCts;
        private readonly uint? _livenessSeconds;
        private readonly Task _senderTask;

        private Task _previousPublish = Task.CompletedTask;
        private OutboundItem? _current;
        private HybridLogicalClock? _lastStamp;
        private uint _handedOverDataCount;
        private DateTimeOffset _lastOutboundTime;
        private bool _hasProgressSinceLastResponseMessage;
        private LivenessMode _livenessMode;
        private bool _producingClosed;
        private bool _lastEnqueued;
        private bool _lastHandedOver;
        private bool _terminalStatusEnqueued;
        private bool _cancelHandedOver;
        private IReadOnlyDictionary<string, string>? _cancelUserProperties;
        private string? _cancelStatusMessage;
        private bool _peerGone;
        private bool _terminalReported;
        private AkriMqttException? _failure;
        private bool _runStarted;
        private bool _disposed;

        public OutboundStreamPump(OutboundStreamPumpOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentException.ThrowIfNullOrEmpty(options.Topic);
            if (options.IsRequestDirection && (string.IsNullOrEmpty(options.ResponseTopic) || string.IsNullOrEmpty(options.Partition)))
            {
                throw new ArgumentException("A request-direction stream requires a response topic and a partition.", nameof(options));
            }

            if (options.LivenessInterval is TimeSpan interval)
            {
                if (interval <= TimeSpan.Zero || interval.TotalSeconds > uint.MaxValue)
                {
                    throw new ArgumentOutOfRangeException(nameof(options), "The liveness interval must be positive and at most uint.MaxValue seconds.");
                }

                _livenessSeconds = (uint)Math.Ceiling(interval.TotalSeconds);
            }

            _options = options;
            _livenessMode = options.LivenessMode;
            _lastOutboundTime = options.TimeProvider.GetUtcNow();
            _produceCts = CancellationTokenSource.CreateLinkedTokenSource(options.ExchangeDeadlineToken);
            _senderTask = Task.Run(SenderLoopAsync);
        }

        /// <summary>The number of data entries already handed to the MQTT client; the <c>N</c> of the next <c>c:N</c>.</summary>
        public uint HandedOverDataCount
        {
            get
            {
                lock (_lock)
                {
                    return _handedOverDataCount;
                }
            }
        }

        /// <summary>When a message — data, <c>last</c>, <c>alive</c>, or status — was last handed to the MQTT client.</summary>
        public DateTimeOffset LastOutboundTime
        {
            get
            {
                lock (_lock)
                {
                    return _lastOutboundTime;
                }
            }
        }

        /// <summary>True once this side's <c>last</c> has been handed over: its stream is closed and heartbeats repeat it.</summary>
        public bool IsLastHandedOver
        {
            get
            {
                lock (_lock)
                {
                    return _lastHandedOver;
                }
            }
        }

        /// <summary>The first terminal failure the pump detected, if any.</summary>
        public AkriMqttException? Failure
        {
            get
            {
                lock (_lock)
                {
                    return _failure;
                }
            }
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
                lock (_lock)
                {
                    _livenessMode = value;
                }
            }
        }

        /// <summary>
        /// Produces the invoker's request stream; see <see cref="RunCoreAsync{TEntry}"/>.
        /// </summary>
        public Task RunAsync(IAsyncEnumerable<StreamingExtendedRequest<TPayload>> entries)
        {
            return RunCoreAsync(entries, e => (e.Payload, e.Metadata, e.MessageExpiry));
        }

        /// <summary>
        /// Produces the executor's response stream; see <see cref="RunCoreAsync{TEntry}"/>.
        /// </summary>
        public Task RunAsync(IAsyncEnumerable<StreamingExtendedResponse<TPayload>> entries)
        {
            return RunCoreAsync(entries, e => (e.Payload, e.Metadata, e.MessageExpiry));
        }

        /// <summary>
        /// Records progress for <see cref="LivenessMode.ReportedProgress"/>. If <c>L</c> has already passed since the last
        /// outbound message while the stream is still open, an <c>alive</c> is enqueued at once.
        /// </summary>
        public void ReportProgress()
        {
            lock (_lock)
            {
                if (_producingClosed || _lastEnqueued || _terminalStatusEnqueued)
                {
                    return;
                }

                _hasProgressSinceLastResponseMessage = true;
                if (_livenessMode == LivenessMode.ReportedProgress)
                {
                    TryEnqueueHeartbeatLocked();
                }
            }
        }

        /// <summary>
        /// Enqueues the heartbeat due now, if any, and completes with the outcome of publishing it, or with
        /// <see cref="OutboundPublishOutcome.NotDue"/> when none is due.
        /// </summary>
        public Task<OutboundPublishOutcome> SendHeartbeatIfDueAsync()
        {
            lock (_lock)
            {
                OutboundItem? item = TryEnqueueHeartbeatLocked();
                return item?.Completion.Task ?? Task.FromResult(OutboundPublishOutcome.NotDue);
            }
        }

        /// <summary>
        /// Enqueues a <c>Canceled</c> (<c>499</c>) status after everything already enqueued and stops producing. While no answer
        /// arrives, heartbeats re-issue it with the same reason.
        /// </summary>
        /// <param name="userProperties">The reason for the cancellation; null for an answer to the peer's cancellation.</param>
        /// <param name="statusMessage">An optional <c>__stMsg</c>.</param>
        public Task<OutboundPublishOutcome> SendCanceledAsync(IReadOnlyDictionary<string, string>? userProperties = null, string? statusMessage = null)
        {
            return SendStatusAsync(new OutboundStatus(StreamStatusCode.Canceled, 0, statusMessage, userProperties));
        }

        /// <summary>
        /// Enqueues a status after everything already enqueued. Every status ends this side's production: no further data entry
        /// or <c>last</c> is sent after it.
        /// </summary>
        public Task<OutboundPublishOutcome> SendStatusAsync(OutboundStatus status)
        {
            ArgumentNullException.ThrowIfNull(status);
            if (status.UserProperties != null)
            {
                foreach (string name in status.UserProperties.Keys)
                {
                    if (string.IsNullOrEmpty(name) || !StreamHeaderCodec.IsApplicationUserPropertyName(name))
                    {
                        throw AkriMqttException.GetArgumentInvalidException(null, "userProperties", name, "User property names must not be empty or start with '__' or '$'.");
                    }
                }
            }

            OutboundItem? item;
            lock (_lock)
            {
                if (status.StatusCode == StreamStatusCode.Canceled)
                {
                    _cancelUserProperties = status.UserProperties;
                    _cancelStatusMessage = status.StatusMessage;
                }

                CloseProducingLocked();
                _terminalStatusEnqueued = true;
                item = EnqueueLocked(OutboundItem.ForStatus(status));
            }

            return item?.Completion.Task ?? Task.FromResult(OutboundPublishOutcome.NotSent);
        }

        /// <summary>
        /// Stops taking entries from the application's stream and never sends <c>last</c>; messages already enqueued still go out.
        /// </summary>
        public void StopProducing()
        {
            lock (_lock)
            {
                CloseProducingLocked();
            }
        }

        public async ValueTask DisposeAsync()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                CloseProducingLocked();
            }

            await _disposeCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await _senderTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            Drain();
            _produceCts.Dispose();
            _disposeCts.Dispose();
            _signal.Dispose();
        }

        /// <summary>
        /// Takes entries from the application's stream one at a time — the next only after the broker accepted the previous one —
        /// and sends <c>last</c> when the stream completes normally.
        /// </summary>
        /// <returns>
        /// A task that completes when production ends: after <c>last</c> was accepted, or when production was stopped or the
        /// exchange deadline passed. It faults with the failure also reported to <see cref="OutboundStreamPumpOptions.OnFailed"/>
        /// when the application's stream threw, the stream would exceed <see cref="OutboundStreamPumpOptions.MaxDataEntries"/>, or
        /// the broker rejected or found no subscriber for one of this stream's messages.
        /// </returns>
        private async Task RunCoreAsync<TEntry>(IAsyncEnumerable<TEntry> entries, Func<TEntry, (TPayload Payload, StreamMessageMetadata Metadata, TimeSpan? MessageExpiry)> select)
        {
            ArgumentNullException.ThrowIfNull(entries);

            lock (_lock)
            {
                if (_runStarted)
                {
                    throw new InvalidOperationException("The outbound stream can be produced only once.");
                }

                _runStarted = true;
            }

            CancellationToken produceToken = _produceCts.Token;
            IAsyncEnumerator<TEntry>? enumerator = null;
            try
            {
                enumerator = entries.GetAsyncEnumerator(produceToken);
                while (true)
                {
                    if (IsProducingClosed())
                    {
                        return;
                    }

                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (Exception) when (produceToken.IsCancellationRequested)
                    {
                        // Production was already stopped (a status, the end of the exchange, or its deadline): whatever the
                        // application's stream raised while abandoning its work changes nothing.
                        ThrowIfFailed();
                        return;
                    }
                    catch (Exception ex)
                    {
                        throw FailStream(StreamingErrors.LocalStreamFailure(ex, _options.CorrelationId, _options.CommandName), sendFailedStatus: true);
                    }

                    if (!hasNext)
                    {
                        // A request stream needs at least one entry: `c:0:last` would be a protocol violation on the request
                        // direction, so an empty one fails locally before anything reaches the broker.
                        if (_options.IsRequestDirection && HandedOverDataCount == 0)
                        {
                            AkriMqttException empty = AkriMqttException.GetArgumentInvalidException(_options.CommandName, "requests", null, "The request stream must contain at least one entry.");
                            throw FailStream(empty, sendFailedStatus: false);
                        }

                        break;
                    }

                    OutboundItem? dataItem;
                    lock (_lock)
                    {
                        if (_producingClosed)
                        {
                            return;
                        }

                        _hasProgressSinceLastResponseMessage = true;
                    }

                    if (HandedOverDataCount >= _options.MaxDataEntries)
                    {
                        InvalidOperationException tooLong = new($"The stream cannot carry more than {_options.MaxDataEntries} entries.");
                        throw FailStream(StreamingErrors.LocalStreamFailure(tooLong, _options.CorrelationId, _options.CommandName), sendFailedStatus: true);
                    }

                    (TPayload payload, StreamMessageMetadata metadata, TimeSpan? messageExpiry) = select(enumerator.Current);
                    SerializedPayloadContext serialized;
                    try
                    {
                        // Validates a manual expiry now, so an invalid one fails the stream before anything is handed over.
                        _ = StreamHeaderCodec.ComputeDataMessageExpirySeconds(messageExpiry, uint.MaxValue);
                        serialized = _options.Serializer.ToBytes(payload);
                    }
                    catch (Exception ex)
                    {
                        throw FailStream(StreamingErrors.LocalStreamFailure(ex, _options.CorrelationId, _options.CommandName), sendFailedStatus: true);
                    }

                    lock (_lock)
                    {
                        dataItem = _producingClosed ? null : EnqueueLocked(OutboundItem.ForData(serialized, metadata ?? new StreamMessageMetadata(), messageExpiry));
                    }

                    if (dataItem == null || await dataItem.Completion.Task.ConfigureAwait(false) != OutboundPublishOutcome.Accepted)
                    {
                        ThrowIfFailed();
                        return;
                    }
                }

                OutboundItem? lastItem;
                lock (_lock)
                {
                    if (_producingClosed)
                    {
                        return;
                    }

                    _lastEnqueued = true;
                    _producingClosed = true;
                    lastItem = EnqueueLocked(OutboundItem.ForControl(StreamControlWord.Last));
                }

                if (lastItem == null || await lastItem.Completion.Task.ConfigureAwait(false) != OutboundPublishOutcome.Accepted)
                {
                    ThrowIfFailed();
                }
            }
            finally
            {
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

        private OutboundItem? TryEnqueueHeartbeatLocked()
        {
            if (_livenessSeconds == null || _disposed || _peerGone || _terminalReported || _queue.Count > 0 || _current != null)
            {
                return null;
            }

            if (_options.TimeProvider.GetUtcNow() - _lastOutboundTime < _options.LivenessInterval!.Value)
            {
                return null;
            }

            if (_cancelHandedOver)
            {
                return EnqueueLocked(OutboundItem.ForStatus(new OutboundStatus(StreamStatusCode.Canceled, 0, _cancelStatusMessage, _cancelUserProperties)));
            }

            if (_terminalStatusEnqueued)
            {
                return null;
            }

            if (_lastHandedOver)
            {
                return EnqueueLocked(OutboundItem.ForControl(StreamControlWord.Last));
            }

            if (_producingClosed)
            {
                return null;
            }

            if (_livenessMode == LivenessMode.ReportedProgress && !_hasProgressSinceLastResponseMessage)
            {
                return null;
            }

            return EnqueueLocked(OutboundItem.ForControl(StreamControlWord.Alive));
        }

        private OutboundItem? EnqueueLocked(OutboundItem item)
        {
            if (_disposed || _peerGone)
            {
                return null;
            }

            _queue.AddLast(item);
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }

            return item;
        }

        private void CloseProducingLocked()
        {
            if (!_producingClosed)
            {
                _producingClosed = true;
                _produceCts.Cancel();
            }
        }

        private bool IsProducingClosed()
        {
            lock (_lock)
            {
                return _producingClosed;
            }
        }

        private void ThrowIfFailed()
        {
            AkriMqttException? failure = Failure;
            if (failure != null)
            {
                throw failure;
            }
        }

        private async Task SenderLoopAsync()
        {
            CancellationToken stopToken = _disposeCts.Token;
            while (true)
            {
                try
                {
                    await _signal.WaitAsync(stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                while (true)
                {
                    OutboundItem item;
                    lock (_lock)
                    {
                        if (_queue.First == null)
                        {
                            break;
                        }

                        item = _queue.First.Value;
                        _queue.RemoveFirst();
                        _current = item;
                    }

                    try
                    {
                        await HandOverAsync(item, stopToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                    {
                        item.Completion.TrySetResult(OutboundPublishOutcome.NotSent);
                        return;
                    }
                    catch (Exception ex)
                    {
                        // Never leave an item uncompleted or let a failure escape the sender: whoever waits on it, if anyone,
                        // observes the failure through the pump.
                        FailStream(StreamingErrors.LocalStreamFailure(ex, _options.CorrelationId, _options.CommandName), sendFailedStatus: false);
                        item.Completion.TrySetResult(OutboundPublishOutcome.Failed);
                    }
                    finally
                    {
                        lock (_lock)
                        {
                            _current = null;
                        }
                    }
                }
            }
        }

        // Hands one message to the MQTT client. The header, timestamp, timeout and expiry are taken now, so they reflect exactly
        // what was handed over before it.
        private async Task HandOverAsync(OutboundItem item, CancellationToken stopToken)
        {
            if (item.Kind == OutboundItemKind.Data)
            {
                try
                {
                    await _previousPublish.WaitAsync(stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // The outcome of the previous message is handled by its own observer.
                }
            }

            lock (_lock)
            {
                if (_peerGone || (_terminalReported && item.Kind == OutboundItemKind.Data))
                {
                    item.Completion.TrySetResult(OutboundPublishOutcome.NotSent);
                    return;
                }
            }

            TimeSpan remaining = _options.ExchangeDeadline - _options.TimeProvider.GetUtcNow();
            if (!StreamHeaderCodec.TryComputeRemainingTimeoutSeconds(remaining, out uint remainingSeconds))
            {
                item.Completion.TrySetResult(OutboundPublishOutcome.NotSent);
                return;
            }

            MqttApplicationMessage message;
            HybridLogicalClock? timestamp = null;
            uint dataIndex;
            try
            {
                if (item.Kind != OutboundItemKind.Status)
                {
                    timestamp = await NextStampAsync(stopToken).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    dataIndex = _handedOverDataCount;
                }

                message = StreamHeaderCodec.BuildOutgoingMessage(BuildPacket(item, dataIndex, remainingSeconds, timestamp));
            }
            catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A message that cannot be built ends the stream. Only a data entry is followed by a `Failed` status: after a
                // control message or a status, the producer already closed its stream or reported its outcome.
                FailStream(StreamingErrors.LocalStreamFailure(ex, _options.CorrelationId, _options.CommandName), sendFailedStatus: item.Kind == OutboundItemKind.Data);
                item.Completion.TrySetResult(OutboundPublishOutcome.Failed);
                return;
            }

            Task<MqttClientPublishResult> publish;
            try
            {
                publish = _options.MqttClient.PublishAsync(message, _options.ExchangeDeadlineToken);
            }
            catch (Exception ex)
            {
                publish = Task.FromException<MqttClientPublishResult>(ex);
            }

            lock (_lock)
            {
                _current = null;
                _lastOutboundTime = _options.TimeProvider.GetUtcNow();
                switch (item.Kind)
                {
                    case OutboundItemKind.Data:
                        _lastStamp = timestamp;
                        item.Metadata!.SetIndex(dataIndex);
                        item.Metadata.SetTimestamp(timestamp);
                        _handedOverDataCount++;
                        _hasProgressSinceLastResponseMessage = false;
                        break;
                    case OutboundItemKind.Alive:
                        _lastStamp = timestamp;
                        _hasProgressSinceLastResponseMessage = false;
                        break;
                    case OutboundItemKind.Last:
                        _lastStamp = timestamp;
                        _lastHandedOver = true;
                        break;
                    case OutboundItemKind.Status when item.Status!.StatusCode == StreamStatusCode.Canceled:
                        _cancelHandedOver = true;
                        break;
                }

                _previousPublish = publish;
            }

            InvokeSafely(() => _options.OnHandedOver?.Invoke(item.Kind == OutboundItemKind.Last));
            _ = ObservePublishAsync(item, publish);
        }

        // Takes the next HLC stamp for a data entry, `alive` or `last`. The wall clock may step back (an NTP adjustment, say),
        // but the clock never moves back even if the wall clock does: drift is never an error here, and whenever the
        // application clock cannot give a stamp later than this stream's previous one, the previous stamp is advanced instead.
        private async Task<HybridLogicalClock> NextStampAsync(CancellationToken stopToken)
        {
            HybridLogicalClock applicationHlc = _options.ApplicationContext.ApplicationHlc;
            HybridLogicalClock? lastStamp;
            lock (_lock)
            {
                lastStamp = _lastStamp;
            }

            HybridLogicalClock? timestamp = null;
            try
            {
                string encoded = await applicationHlc.UpdateNowAsync(maxClockDrift: TimeSpan.MaxValue, cancellationToken: stopToken).ConfigureAwait(false);
                timestamp = HybridLogicalClock.DecodeFromString(AkriSystemProperties.Timestamp, encoded);
            }
            catch (AkriMqttException)
            {
                // The application clock refused to update (clock drift); fall back to this stream's own clock below.
            }

            // Two local updates of the application clock within one millisecond can yield the same value, but a consumer treats
            // an entry no later than the latest one from the same node as a redelivery, so this stream's stamps must strictly
            // increase.
            if (lastStamp != null && (timestamp == null || timestamp.CompareTo(lastStamp) <= 0))
            {
                return new HybridLogicalClock(lastStamp.Timestamp, checked(lastStamp.Counter + 1), applicationHlc.NodeId);
            }

            return timestamp ?? new HybridLogicalClock(DateTime.UtcNow, 0, applicationHlc.NodeId);
        }

        private StreamOutgoingPacket BuildPacket(OutboundItem item, uint dataIndex, uint remainingSeconds, HybridLogicalClock? timestamp)
        {
            uint? timeout = _options.IsRequestDirection ? remainingSeconds : null;
            uint? liveness = _options.IsRequestDirection ? _livenessSeconds : null;

            (StreamHeader header, uint expiry) = item.Kind switch
            {
                OutboundItemKind.Data => (StreamHeader.ForData(dataIndex, timeout, liveness), StreamHeaderCodec.ComputeDataMessageExpirySeconds(item.MessageExpiry, remainingSeconds)),
                OutboundItemKind.Last => (StreamHeader.ForControl(dataIndex, StreamControlWord.Last, timeout, liveness), remainingSeconds),
                OutboundItemKind.Alive => (StreamHeader.ForControl(dataIndex, StreamControlWord.Alive, timeout, liveness), _livenessSeconds ?? remainingSeconds),
                _ => (StreamHeader.ForStatus(item.Status!.ReferenceIndex, timeout, liveness), remainingSeconds),
            };

            OutboundStatus? status = item.Status;
            return new StreamOutgoingPacket
            {
                Topic = _options.Topic,
                CorrelationData = _options.CorrelationId.ToByteArray(),
                Header = header,
                IsRequestDirection = _options.IsRequestDirection,
                MessageExpirySeconds = expiry,
                ResponseTopic = _options.ResponseTopic,
                Partition = _options.Partition,
                SourceId = _options.SourceId,
                Timestamp = timestamp,
                Payload = item.Payload?.SerializedPayload ?? default,
                ContentType = item.Payload?.ContentType,
                PayloadFormatIndicator = item.Payload?.PayloadFormatIndicator ?? MqttPayloadFormatIndicator.Unspecified,
                UserProperties = item.Kind == OutboundItemKind.Data ? item.Metadata!.UserData : status?.UserProperties,
                StatusCode = status?.Violation == null ? status?.StatusCode : null,
                StatusMessage = status?.StatusMessage,
                Violation = status?.Violation,
                ApplicationErrorCode = status?.ApplicationErrorCode,
                ApplicationErrorPayload = status?.ApplicationErrorPayload,
            };
        }

        private async Task ObservePublishAsync(OutboundItem item, Task<MqttClientPublishResult> publish)
        {
            MqttClientPublishResult result;
            try
            {
                result = await publish.WaitAsync(_options.ExchangeDeadlineToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_options.ExchangeDeadlineToken.IsCancellationRequested)
            {
                item.Completion.TrySetResult(OutboundPublishOutcome.NotSent);
                return;
            }
            catch (Exception ex)
            {
                FailStream(StreamingErrors.LocalStreamFailure(ex, _options.CorrelationId, _options.CommandName), sendFailedStatus: false);
                item.Completion.TrySetResult(OutboundPublishOutcome.Failed);
                return;
            }

            // IsSuccess is also true for `no matching subscribers`, so that code is checked first.
            if (result.ReasonCode == MqttClientPublishReasonCode.NoMatchingSubscribers)
            {
                HandleNoMatchingSubscribers();
                item.Completion.TrySetResult(OutboundPublishOutcome.NoMatchingSubscribers);
                return;
            }

            if (!result.IsSuccess)
            {
                AkriMqttException rejected = StreamingErrors.BrokerRejected(result.ReasonCode, item.Describe(), _options.CorrelationId, _options.CommandName);
                bool sendFailed;
                lock (_lock)
                {
                    sendFailed = item.Kind == OutboundItemKind.Data && !_lastEnqueued;
                }

                // The failure is recorded before the item completes, so a producer waiting on it observes the failure.
                FailStream(rejected, sendFailed);
                item.Completion.TrySetResult(OutboundPublishOutcome.Failed);
                return;
            }

            item.Completion.TrySetResult(OutboundPublishOutcome.Accepted);
        }

        // The peer is gone: nothing further is sent, and the owner learns why.
        private void HandleNoMatchingSubscribers()
        {
            bool afterCancel;
            AkriMqttException? error = null;
            lock (_lock)
            {
                if (_peerGone)
                {
                    return;
                }

                _peerGone = true;
                CloseProducingLocked();
                afterCancel = _cancelHandedOver;
                if (!_terminalReported)
                {
                    _terminalReported = true;
                    if (!afterCancel)
                    {
                        error = _options.IsRequestDirection
                            ? StreamingErrors.NoAvailableStreamingExecutor(_options.CorrelationId, _options.CommandName)
                            : StreamingErrors.NoAvailableStreamingInvoker(_options.CorrelationId, _options.CommandName);
                        _failure = error;
                    }
                }
                else
                {
                    afterCancel = false;
                }
            }

            Drain();

            if (error != null)
            {
                InvokeSafely(() => _options.OnFailed?.Invoke(error));
            }
            else if (afterCancel)
            {
                InvokeSafely(() => _options.OnNoPeerAfterCancel?.Invoke());
            }
        }

        // Records the first terminal failure, stops production, optionally enqueues a best-effort `Failed` status, and reports
        // the failure to the owner. Returns the failure that ends the stream (the first one, if several occur).
        private AkriMqttException FailStream(AkriMqttException error, bool sendFailedStatus)
        {
            lock (_lock)
            {
                if (_terminalReported)
                {
                    return _failure ?? error;
                }

                _terminalReported = true;
                _failure = error;
                CloseProducingLocked();
                if (sendFailedStatus && !_lastEnqueued && !_terminalStatusEnqueued)
                {
                    _terminalStatusEnqueued = true;
                    StreamingApplicationException? appError = error as StreamingApplicationException;
                    EnqueueLocked(OutboundItem.ForStatus(new OutboundStatus(
                        StreamStatusCode.Failed,
                        0,
                        error.Message,
                        ApplicationErrorCode: appError?.ErrorCode,
                        ApplicationErrorPayload: appError?.ErrorPayload)));
                }
            }

            InvokeSafely(() => _options.OnFailed?.Invoke(error));
            return error;
        }

        private void Drain()
        {
            List<OutboundItem> dropped;
            lock (_lock)
            {
                dropped = [.. _queue];
                _queue.Clear();
            }

            foreach (OutboundItem item in dropped)
            {
                item.Completion.TrySetResult(OutboundPublishOutcome.NotSent);
            }
        }

        private static void InvokeSafely(Action callback)
        {
            try
            {
                callback();
            }
            catch (Exception)
            {
                // A failing owner callback must not break the pump.
            }
        }

        private enum OutboundItemKind
        {
            Data,
            Last,
            Alive,
            Status,
        }

        private sealed class OutboundItem
        {
            private OutboundItem(OutboundItemKind kind)
            {
                Kind = kind;
            }

            public OutboundItemKind Kind { get; }

            public SerializedPayloadContext? Payload { get; private init; }

            public StreamMessageMetadata? Metadata { get; private init; }

            public TimeSpan? MessageExpiry { get; private init; }

            public OutboundStatus? Status { get; private init; }

            public TaskCompletionSource<OutboundPublishOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public static OutboundItem ForData(SerializedPayloadContext payload, StreamMessageMetadata metadata, TimeSpan? messageExpiry) =>
                new(OutboundItemKind.Data) { Payload = payload, Metadata = metadata, MessageExpiry = messageExpiry };

            public static OutboundItem ForControl(StreamControlWord word) =>
                new(word == StreamControlWord.Last ? OutboundItemKind.Last : OutboundItemKind.Alive);

            public static OutboundItem ForStatus(OutboundStatus status) =>
                new(OutboundItemKind.Status) { Status = status };

            public string Describe() => Kind switch
            {
                OutboundItemKind.Data => $"stream entry {Metadata!.Index}",
                OutboundItemKind.Last => "'last' control message",
                OutboundItemKind.Alive => "'alive' control message",
                _ => $"status message ({Status!.StatusCode})",
            };
        }
    }
}
