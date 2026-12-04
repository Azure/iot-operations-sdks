// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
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

        /// <summary>The topic this side produces on: the command topic for the invoker, the response topic for the executor.</summary>
        public required string ProducedTopic { get; init; }

        /// <summary>The invoker's response topic; required on the invoker.</summary>
        public string? ResponseTopic { get; init; }

        /// <summary>The <c>$partition</c> value; required on the invoker.</summary>
        public string? Partition { get; init; }

        /// <summary>The <c>__srcId</c> value; invoker only.</summary>
        public string? SourceId { get; init; }

        public required TimeSpan ExchangeTimeout { get; init; }

        public TimeSpan? LivenessInterval { get; init; }

        public LivenessMode LivenessMode { get; init; } = LivenessMode.Automatic;

        public required int StreamBufferLimit { get; init; }

        /// <summary>True when the handler acknowledges each consumed entry itself (executor only).</summary>
        public bool ManualAcknowledgement { get; init; }

        public required StreamingClock Clock { get; init; }
    }

    /// <summary>
    /// One side of one streaming exchange: the concrete <see cref="IExchangeHandle"/>, which also owns the consumed stream's buffer,
    /// the produced stream's pump, and (on the invoker) the response stream metadata. It applies the decisions of the exchange's
    /// <see cref="ExchangeStateMachine"/> to them.
    /// </summary>
    /// <typeparam name="TProduced">The payload type of the produced stream.</typeparam>
    /// <typeparam name="TConsumedPayload">The payload type of the consumed stream.</typeparam>
    /// <typeparam name="TConsumed">The entry type of the consumed stream, as surfaced to the application.</typeparam>
    internal sealed class ExchangeHandle<TProduced, TConsumedPayload, TConsumed> : IExchangeHandle, IAsyncDisposable
        where TProduced : class
        where TConsumedPayload : class
        where TConsumed : class
    {
        private static readonly Func<CancellationToken, Task> s_noAcknowledgement = _ => Task.CompletedTask;

        private readonly ExchangeHandleOptions _options;
        private readonly Func<TConsumedPayload, StreamMessageMetadata, Func<CancellationToken, Task>, TConsumed> _entryFactory;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _onTerminatedCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ResponseStreamMetadata>? _responseMetadata;
        private readonly CancellationTokenSource _abortCts = new();
        private readonly CancellationTokenSource _deadlineCts = new();
        private readonly ITimer _deadlineTimer;
        private readonly object _lock = new();

        // Serializes canceling the abort and deadline sources with disposing them, so neither is canceled once disposed.
        private readonly object _ctsLock = new();
        private bool _ctsDisposed;
        private CancellationTokenRegistration _callerRegistration;
        private ITimer? _retireTimer;
        private Action? _onRetired;
        private bool _retired;

        public ExchangeHandle(
            ExchangeEntry entry,
            ExchangeHandleOptions options,
            Func<TConsumedPayload, StreamMessageMetadata, Func<CancellationToken, Task>, TConsumed> entryFactory)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(entryFactory);

            Entry = entry;
            _options = options;
            _entryFactory = entryFactory;
            Buffer = new InboundStreamBuffer<TConsumed>(options.StreamBufferLimit);
            AckTracker = options.IsExecutor && options.ManualAcknowledgement ? new ManualAckTracker() : null;
            ExchangeDeadline = StreamingClock.AddClamped(options.Clock.UtcNow, options.ExchangeTimeout);

            // A StreamingClock timer rather than CancellationTokenSource(TimeSpan), which rejects timeouts above about 49.7 days.
            _deadlineTimer = options.Clock.CreateOneShotTimer(options.ExchangeTimeout, () => CancelSource(_deadlineCts));
            CancellationToken = _abortCts.Token;

            if (!options.IsExecutor)
            {
                _responseMetadata = new TaskCompletionSource<ResponseStreamMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
                MarkObservedOnFault(_responseMetadata.Task);
            }

            MarkObservedOnFault(_completion.Task);

            Pump = new OutboundStreamPump<TProduced>(new OutboundStreamPumpOptions
            {
                MqttClient = options.MqttClient,
                ApplicationContext = options.ApplicationContext,
                Serializer = options.Serializer,
                Topic = options.ProducedTopic,
                CorrelationId = entry.CorrelationId,
                IsRequestDirection = !options.IsExecutor,
                ExchangeDeadline = ExchangeDeadline,
                ExchangeDeadlineToken = _deadlineCts.Token,
                ResponseTopic = options.ResponseTopic,
                Partition = options.Partition,
                SourceId = options.SourceId,
                LivenessInterval = options.LivenessInterval,
                LivenessMode = options.IsExecutor ? options.LivenessMode : LivenessMode.Automatic,
                CommandName = options.CommandName,
                TimeProvider = options.Clock.TimeProvider,
                OnFailed = OnPumpFailed,
                OnNoPeerAfterCancel = () => StateMachine.OnNoMatchingSubscribers(),
                OnHandedOver = OnHandedOver,
            });

            entry.StateMachine.RegisterTerminatedCallback(_ => OnTerminated());
        }

        public ExchangeEntry Entry { get; }

        public ExchangeStateMachine StateMachine => Entry.StateMachine;

        public Guid CorrelationId => Entry.CorrelationId;

        public OutboundStreamPump<TProduced> Pump { get; }

        public InboundStreamBuffer<TConsumed> Buffer { get; }

        public ManualAckTracker? AckTracker { get; }

        public DateTimeOffset ExchangeDeadline { get; }

        /// <summary>The topic the consumed stream arrives on: the invoker's response topic, or null on the executor.</summary>
        public string? ConsumedTopic => _options.IsExecutor ? null : _options.ResponseTopic;

        /// <summary>The invoker's response stream metadata.</summary>
        public Task<ResponseStreamMetadata> ResponseMetadata =>
            _responseMetadata?.Task ?? throw new InvalidOperationException("Only the invoker has response stream metadata.");

        public Task Completion => _completion.Task;

        public CancellationToken CancellationToken { get; }

        public bool IsCanceled => StateMachine.IsCanceled;

        public bool HasTimedOut => StateMachine.HasTimedOut;

        public LivenessMode LivenessMode
        {
            get => _options.IsExecutor ? Pump.LivenessMode : LivenessMode.Automatic;
            set
            {
                if (!_options.IsExecutor)
                {
                    throw new InvalidOperationException("The invoker always uses automatic liveness; only an executor can choose the liveness mode of its response stream.");
                }

                Pump.LivenessMode = value;
            }
        }

        public Dictionary<string, string>? GetCancellationRequestUserProperties() => StateMachine.GetCancellationRequestUserProperties();

        public void ReportProgress()
        {
            if (_options.IsExecutor && Pump.LivenessMode == LivenessMode.ReportedProgress)
            {
                Pump.ReportProgress();
            }
        }

        public async Task CancelAsync(Dictionary<string, string>? userProperties = null, CancellationToken cancellationToken = default)
        {
            StreamingProtocol.ValidateCancellationUserProperties(userProperties, _options.CommandName);

            if (StateMachine.TryInitiateCancel(userProperties) == CancelInitiation.Initiated)
            {
                StreamingProtocol.Observe(Pump.SendCanceledAsync(StateMachine.OutgoingCancellationUserProperties));
            }

            try
            {
                await _completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_completion.Task.IsCanceled)
            {
                // The exchange ended by cancellation, which is what was asked for.
            }
        }

        /// <summary>
        /// Starts producing the invoker's request stream.
        /// </summary>
        public Task StartProducing(IAsyncEnumerable<StreamingExtendedRequest<TProduced>> requests) =>
            SetRunTask(Pump.RunAsync(requests));

        /// <summary>
        /// Starts producing the executor's response stream.
        /// </summary>
        public Task StartProducing(IAsyncEnumerable<StreamingExtendedResponse<TProduced>> responses) =>
            SetRunTask(Pump.RunAsync(responses));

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
        /// Registers what to do once the exchange's tombstone retention has passed and this handle is released.
        /// </summary>
        public void OnRetired(Action onRetired)
        {
            lock (_lock)
            {
                _onRetired = onRetired;
            }
        }

        /// <summary>
        /// Applies the state machine's decision about a received, wire-valid message for this exchange.
        /// </summary>
        public void HandleInbound(StreamIncomingPacket packet, InboundDecision decision, MqttApplicationMessageReceivedEventArgs args)
        {
            switch (decision.Action)
            {
                case InboundAction.AcceptData:
                    AcceptData(packet, args);
                    break;
                case InboundAction.AckDuplicate:
                    AckTracker?.HandleDuplicateRedelivery(AckKey(packet), args);
                    break;
                case InboundAction.ConsumedStreamClosed:
                    Buffer.CompleteGracefully();
                    _responseMetadata?.TrySetResult(new ResponseStreamMetadata());
                    break;
                case InboundAction.SendBadRequest:
                case InboundAction.SendIncomplete:
                case InboundAction.SendOverflow:
                case InboundAction.ReplyCanceled:
                    SendReply(decision);
                    break;
            }
        }

        /// <summary>
        /// Ends the exchange because a correlation-matched message broke the wire contract, answering with the error status.
        /// </summary>
        public void HandleViolation(StreamProtocolViolation violation)
        {
            ArgumentNullException.ThrowIfNull(violation);

            if (StateMachine.IsTerminal)
            {
                return;
            }

            Entry.Timers.NotifyPeerMessageReceived();
            AkriMqttException error = StreamingProtocol.ViolationToError(violation, CorrelationId, _options.CommandName);
            InboundDecision decision = StateMachine.RejectBeforeHandler(violation.StatusCode, violation.ReferenceIndex, error);
            if (decision.ReplyStatusCode != null)
            {
                StreamingProtocol.Observe(Pump.SendStatusAsync(new OutboundStatus(violation.StatusCode, violation.ReferenceIndex, Violation: violation)));
            }
        }

        /// <summary>
        /// Buffers a data entry that began the executor's exchange, before its handler is invoked.
        /// </summary>
        public void AcceptFirstEntry(StreamIncomingPacket packet, TConsumedPayload payload, MqttApplicationMessageReceivedEventArgs args) =>
            Enqueue(packet, payload, args);

        /// <summary>
        /// The liveness interval passed without anything sent: send the heartbeat due, if any.
        /// </summary>
        public void OnHeartbeatDue() => StreamingProtocol.Observe(Pump.SendHeartbeatIfDueAsync());

        /// <summary>
        /// The peer was silent for 3x the liveness interval and the exchange timed out: announce it with <c>Unresponsive</c>.
        /// </summary>
        public void OnUnresponsiveDue()
        {
            TimeSpan silence = StreamingClock.Scale(StateMachine.LivenessInterval ?? TimeSpan.Zero, 3);
            StreamingProtocol.Observe(Pump.SendStatusAsync(new OutboundStatus(
                StreamStatusCode.Unresponsive,
                0,
                $"Nothing was heard from the peer for {silence.TotalSeconds} s (3x the liveness interval).")));
        }

        /// <summary>
        /// Releases the produced stream's pump and timers; the exchange's state is ended first if it is still running.
        /// </summary>
        public async ValueTask RetireAsync()
        {
            Action? onRetired;
            lock (_lock)
            {
                if (_retired)
                {
                    return;
                }

                _retired = true;
                onRetired = _onRetired;
                _retireTimer?.Dispose();
                _retireTimer = null;
            }

            if (!StateMachine.IsTerminal)
            {
                StateMachine.TryFail(StreamingErrors.LocalStreamFailure(new ObjectDisposedException(GetType().Name), CorrelationId, _options.CommandName));
            }

            _callerRegistration.Unregister();

            // Production itself is not awaited: an application stream that ignores its cancellation must not hold up disposal.
            await Pump.DisposeAsync().ConfigureAwait(false);

            // The state machine is terminal before its terminated callbacks run, so OnTerminated may still be using the sources.
            await _onTerminatedCompleted.Task.ConfigureAwait(false);

            DisposeSources();
            onRetired?.Invoke();
        }

        private static Task SetRunTask(Task run)
        {
            // Every production failure also ends the exchange through OnPumpFailed, so the task itself is only observed here.
            MarkObservedOnFault(run);
            return run;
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
                StreamProtocolViolation violation = StreamingProtocol.ClassifyDeserializationFailure(ex, packet);
                InboundDecision decision = StateMachine.RejectBeforeHandler(
                    violation.StatusCode,
                    violation.ReferenceIndex,
                    StreamingProtocol.ViolationToError(violation, CorrelationId, _options.CommandName));
                if (decision.ReplyStatusCode != null)
                {
                    StreamingProtocol.Observe(Pump.SendStatusAsync(new OutboundStatus(violation.StatusCode, violation.ReferenceIndex, Violation: violation)));
                }

                return;
            }

            Enqueue(packet, payload, args);
        }

        private void Enqueue(StreamIncomingPacket packet, TConsumedPayload payload, MqttApplicationMessageReceivedEventArgs args)
        {
            StreamMessageMetadata metadata = new()
            {
                Index = packet.Header.Index,
                Timestamp = packet.Timestamp,
                UserData = new Dictionary<string, string>(packet.ApplicationUserProperties),
            };

            Func<CancellationToken, Task> acknowledge = AckTracker != null ? AckTracker.TrackIncomingData(AckKey(packet), args) : s_noAcknowledgement;

            _responseMetadata?.TrySetResult(new ResponseStreamMetadata
            {
                ContentType = packet.ContentType,
                PayloadFormatIndicator = packet.PayloadFormatIndicator,
            });

            if (!Buffer.TryEnqueue(_entryFactory(payload, metadata, acknowledge)))
            {
                // An entry held for manual acknowledgement is released when the exchange ends, which the overflow does.
                SendReply(StateMachine.OnBufferOverflow(packet.Header.Index));
            }
        }

        private void SendReply(InboundDecision decision)
        {
            if (decision.ReplyStatusCode is not uint statusCode)
            {
                return;
            }

            Task<OutboundPublishOutcome> send = statusCode == StreamStatusCode.Canceled
                ? Pump.SendCanceledAsync()
                : Pump.SendStatusAsync(new OutboundStatus(statusCode, decision.ReplyReferenceIndex, decision.ReplyStatusMessage));
            StreamingProtocol.Observe(send);
        }

        private void OnPumpFailed(AkriMqttException error)
        {
            if (error is NoAvailableStreamingExecutorException or NoAvailableStreamingInvokerException)
            {
                StateMachine.OnNoMatchingSubscribers();
                return;
            }

            // A canceling side has already stopped producing; its cancellation handshake ends the exchange.
            if (StateMachine.State == ExchangeState.Canceling)
            {
                return;
            }

            StateMachine.TryFail(error);
        }

        private void OnHandedOver(bool isLast)
        {
            Entry.Timers.NotifyMessageSent();
            if (isLast)
            {
                StateMachine.MarkProducedLast();
            }
        }

        ValueTask IAsyncDisposable.DisposeAsync() => RetireAsync();

        private void OnTerminated()
        {
            try
            {
                ExchangeState state = StateMachine.State;
                Exception? terminalError = StateMachine.TerminalError;
                try
                {
                    ReleaseStreams(state, terminalError, StateMachine.ConsumedStreamError);
                }
                finally
                {
                    try
                    {
                        if (AckTracker != null)
                        {
                            StreamingProtocol.Observe(AckTracker.AcknowledgeAllRemainingAsync());
                        }

                        lock (_lock)
                        {
                            _callerRegistration.Unregister();
                            if (!_retired)
                            {
                                _retireTimer = _options.Clock.CreateOneShotTimer(Entry.TombstoneRetention, () => StreamingProtocol.Observe(RetireAsync().AsTask()));
                            }
                        }
                    }
                    finally
                    {
                        ResolveCompletion(state, terminalError);
                    }
                }
            }
            finally
            {
                _onTerminatedCompleted.TrySetResult();
            }
        }

        private void ReleaseStreams(ExchangeState state, Exception? terminalError, Exception? consumedError)
        {
            // Production stops before the abort token fires, so an application stream that ends on that token is not taken for a
            // failure. Both happen before the consumed stream ends: an application stream that iterates the consumed stream would
            // otherwise wake up, throw, and have the pump report it as a failure of a stream that was already stopped.
            Pump.StopProducing();

            if (state != ExchangeState.Completed)
            {
                CancelSource(_abortCts);
            }

            if (consumedError == null)
            {
                Buffer.CompleteGracefully();
            }
            else
            {
                Buffer.FaultAfterBufferedEntries(consumedError);
            }

            if (_responseMetadata != null)
            {
                if (state == ExchangeState.Completed || terminalError == null)
                {
                    _responseMetadata.TrySetResult(new ResponseStreamMetadata());
                }
                else
                {
                    _responseMetadata.TrySetException(terminalError);
                }
            }
        }

        private void ResolveCompletion(ExchangeState state, Exception? terminalError)
        {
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
                    _completion.TrySetException(terminalError ?? new InvalidOperationException("The streaming exchange ended without an error."));
                    break;
            }
        }

        // Cancels one of the exchange's token sources unless RetireAsync has already disposed it.
        private void CancelSource(CancellationTokenSource source)
        {
            lock (_ctsLock)
            {
                if (_ctsDisposed)
                {
                    return;
                }

                try
                {
                    source.Cancel();
                }
                catch (AggregateException ex)
                {
                    Trace.TraceWarning($"A callback registered on a cancellation token of streaming exchange {CorrelationId} threw: {ex.Message}");
                }
                catch (ObjectDisposedException)
                {
                    // Disposed by a path outside this handle's coordination; there is nothing left to cancel.
                }
            }
        }

        private void DisposeSources()
        {
            _deadlineTimer.Dispose();
            lock (_ctsLock)
            {
                if (_ctsDisposed)
                {
                    return;
                }

                _ctsDisposed = true;
                _deadlineCts.Dispose();
                _abortCts.Dispose();
            }
        }

        private static (string NodeId, uint Index, DateTime Timestamp, int Counter) AckKey(StreamIncomingPacket packet)
        {
            HybridLogicalClock timestamp = packet.Timestamp!;
            return (timestamp.NodeId, packet.Header.Index, timestamp.Timestamp, timestamp.Counter);
        }

        private static void MarkObservedOnFault(Task task) =>
            task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Protocol helpers shared by the streaming invoker and executor.
    /// </summary>
    internal static class StreamingProtocol
    {
        public const uint DefaultUnknownTimeoutSeconds = 10;

        private const string ContentTypeHeader = "Content Type";

        /// <summary>
        /// Rejects cancellation reasons whose names are empty or reserved for the protocol (<c>__</c>) or the broker (<c>$</c>).
        /// </summary>
        public static void ValidateCancellationUserProperties(IReadOnlyDictionary<string, string>? userProperties, string? commandName)
        {
            if (userProperties == null)
            {
                return;
            }

            foreach (string name in userProperties.Keys)
            {
                if (string.IsNullOrEmpty(name) || !StreamHeaderCodec.IsApplicationUserPropertyName(name))
                {
                    throw AkriMqttException.GetArgumentInvalidException(
                        commandName,
                        "userProperties",
                        name,
                        $"User property '{name}' is invalid: names must not be empty or start with '__' or '$', which are reserved for the protocol and the broker.");
                }
            }
        }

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
            if (error is AkriMqttException { Kind: AkriMqttErrorKind.HeaderInvalid } akriError
                && akriError.HeaderName != null
                && (akriError.HeaderName.Equals(ContentTypeHeader, StringComparison.Ordinal)
                    || akriError.HeaderName.Contains("Format", StringComparison.OrdinalIgnoreCase)))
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
        /// Sends a response-direction status for an exchange the executor holds no running state for, without waiting for it.
        /// </summary>
        public static void PublishResponseStatus(
            IMqttPubSubClient mqttClient,
            string responseTopic,
            Guid correlationId,
            uint statusCode,
            uint referenceIndex,
            string? statusMessage,
            uint? timeoutSeconds,
            StreamProtocolViolation? violation = null)
        {
            MqttApplicationMessage message;
            try
            {
                message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
                {
                    Topic = responseTopic,
                    CorrelationData = correlationId.ToByteArray(),
                    Header = StreamHeader.ForStatus(referenceIndex),
                    IsRequestDirection = false,
                    MessageExpirySeconds = Math.Max(1u, timeoutSeconds ?? DefaultUnknownTimeoutSeconds),
                    StatusCode = violation == null ? statusCode : null,
                    StatusMessage = statusMessage,
                    Violation = violation,
                });
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Could not build streaming status {statusCode} for correlation {correlationId}: {ex.Message}");
                return;
            }

            Observe(PublishAsync(mqttClient, message));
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

        private static async Task PublishAsync(IMqttPubSubClient mqttClient, MqttApplicationMessage message)
        {
            MqttClientPublishResult result = await mqttClient.PublishAsync(message, CancellationToken.None).ConfigureAwait(false);
            if (!result.IsSuccess && result.ReasonCode != MqttClientPublishReasonCode.NoMatchingSubscribers)
            {
                Trace.TraceWarning($"The broker did not accept a streaming status ({result.ReasonCode}).");
            }
        }
    }
}
