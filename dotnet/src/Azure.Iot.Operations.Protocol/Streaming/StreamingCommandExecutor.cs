// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The executor side of a streaming command (ADR 25): for each exchange it receives the request stream and returns the
    /// response stream. One executor can run any number of independent exchanges at once.
    /// </summary>
    /// <typeparam name="TReq">The payload type of the request stream.</typeparam>
    /// <typeparam name="TResp">The payload type of the response stream.</typeparam>
    public abstract class StreamingCommandExecutor<TReq, TResp> : IAsyncDisposable
        where TReq : class
        where TResp : class
    {
        private static readonly TimeSpan DefaultExchangeTimeout = TimeSpan.FromSeconds(StreamingProtocol.DefaultUnknownTimeoutSeconds);

        private readonly ApplicationContext _applicationContext;
        private readonly IMqttPubSubClient _mqttClient;
        private readonly string _commandName;
        private readonly IPayloadSerializer _serializer;
        private readonly bool _isCompleteDelivery;
        private readonly object _lock = new();
        private readonly ConcurrentDictionary<Guid, ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>> _exchanges = new();

        private ExchangeTable? _table;
        private StreamingClock? _clock;
        private string? _subscriptionTopic;
        private string? _requestTopicFilter;
        private bool _requireCompleteStream;
        private int _streamBufferLimit = 1000;
        private bool _isDisposed;

        protected StreamingCommandExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient, string commandName, IPayloadSerializer serializer)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(commandName), string.Empty);
            }

            _applicationContext = applicationContext ?? throw AkriMqttException.GetArgumentInvalidException(commandName, nameof(applicationContext), null);
            _mqttClient = mqttClient ?? throw AkriMqttException.GetArgumentInvalidException(commandName, nameof(mqttClient), null);
            _commandName = commandName;
            _serializer = serializer ?? throw AkriMqttException.GetArgumentInvalidException(commandName, nameof(serializer), null);

            _isCompleteDelivery = AttributeRetriever.HasAttribute<CompleteDeliveryAttribute>(this);
            _requireCompleteStream = _isCompleteDelivery;

            ServiceGroupId = AttributeRetriever.GetAttribute<ServiceGroupIdAttribute>(this)?.Id ?? string.Empty;
            RequestTopicPattern = AttributeRetriever.GetAttribute<CommandTopicAttribute>(this)?.RequestTopic ?? string.Empty;
            TopicTokenMap = new();

            // The MQTT client's events are attached in StartAsync rather than here: a property initializer that throws (such as
            // RequireCompleteStream = false on a complete-delivery command) would otherwise leave them attached to an executor
            // the caller never receives.
        }

        /// <summary>
        /// Invoked once per exchange, when the message that begins it passes validation: it receives the request stream, its
        /// stream metadata, and the exchange handle, and returns the response stream.
        /// </summary>
        /// <remarks>
        /// The SDK sends <c>last</c> when the returned stream completes normally, and a <c>Failed</c> status when it throws
        /// (raise a <see cref="StreamingApplicationException"/> to report an application error).
        /// </remarks>
        public required Func<
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<TReq>>,
            RequestStreamMetadata,
            IExchangeHandle,
            IAsyncEnumerable<StreamingExtendedResponse<TResp>>> OnStreamingCommandReceived { get; set; }

        /// <summary>
        /// When false, the handler acknowledges each request entry with
        /// <see cref="ReceivedStreamingExtendedRequest{TReq}.AcknowledgeAsync"/> as soon as it has processed it; the SDK
        /// acknowledges any left unacknowledged when the exchange ends.
        /// </summary>
        /// <remarks>
        /// MQTT acknowledgements go out in order across the whole client, so an entry held unacknowledged holds back every later
        /// acknowledgement on that client.
        /// </remarks>
        public bool AutomaticallyAcknowledgeRequests { get; set; } = true;

        /// <summary>
        /// The liveness mode of response streams when the invoker enables liveness; a handler may override it per exchange
        /// through <see cref="IExchangeHandle.LivenessMode"/>.
        /// </summary>
        public LivenessMode DefaultLivenessMode { get; set; } = LivenessMode.Automatic;

        /// <summary>
        /// The maximum number of received requests held until the handler takes them; another request arriving while the
        /// buffer is full ends the exchange with <c>Overflow</c>. Must be at least 1.
        /// </summary>
        public int StreamBufferLimit
        {
            get => _streamBufferLimit;
            set
            {
                if (value < 1)
                {
                    throw AkriMqttException.GetConfigurationInvalidException(nameof(StreamBufferLimit), value, "StreamBufferLimit must be at least 1.", commandName: _commandName);
                }

                _streamBufferLimit = value;
            }
        }

        /// <summary>
        /// Strict completeness for the request stream: a lost request, a missing tail before <c>last</c>, or a takeover ends the
        /// exchange with <c>Incomplete</c> instead of completing normally. Always true, and cannot be set to false, for a command
        /// marked <see cref="CompleteDeliveryAttribute"/>; other commands may opt in.
        /// </summary>
        public bool RequireCompleteStream
        {
            get => _requireCompleteStream;
            init
            {
                if (_isCompleteDelivery && !value)
                {
                    throw AkriMqttException.GetConfigurationInvalidException(
                        nameof(RequireCompleteStream),
                        false,
                        "RequireCompleteStream cannot be turned off for a command that declares complete delivery.",
                        commandName: _commandName);
                }

                _requireCompleteStream = value;
            }
        }

        public string? ExecutorId { get; init; }

        /// <summary>The shared-subscription group; when set, exchanges are load-balanced across the executors in the group.</summary>
        public string ServiceGroupId { get; init; }

        public string RequestTopicPattern { get; init; }

        public string? TopicNamespace { get; set; }

        /// <summary>
        /// The topic token replacement map that this executor uses.
        /// </summary>
        public Dictionary<string, string> TopicTokenMap { get; protected set; }

        /// <summary>The clock and timer source of the exchanges; tests replace it to drive virtual time.</summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>
        /// Begins accepting streaming command invocations.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (_mqttClient.ProtocolVersion != MqttProtocolVersion.V500)
            {
                throw AkriMqttException.GetConfigurationInvalidException(
                    "MQTTClient.ProtocolVersion",
                    _mqttClient.ProtocolVersion,
                    "The provided MQTT client is not configured for MQTT version 5",
                    commandName: _commandName);
            }

            if (string.IsNullOrEmpty(_mqttClient.ClientId))
            {
                throw new InvalidOperationException("No MQTT client Id configured. Must connect to the MQTT broker before starting a streaming command executor.");
            }

            if (OnStreamingCommandReceived == null)
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(OnStreamingCommandReceived), null, "A streaming command handler is required.", commandName: _commandName);
            }

            CheckProperties();

            string requestTopic = GetCommandTopic();
            string subscriptionTopic = ServiceGroupId != string.Empty ? $"$share/{ServiceGroupId}/{requestTopic}" : requestTopic;

            lock (_lock)
            {
                if (_subscriptionTopic != null)
                {
                    return;
                }

                ObjectDisposedException.ThrowIf(_isDisposed, this);

                _clock ??= new StreamingClock(TimeProvider);
                if (_table == null)
                {
                    _table = new ExchangeTable(
                        isExecutor: true,
                        RequireCompleteStream,
                        _commandName,
                        DefaultExchangeTimeout,
                        _clock,
                        new ExchangeTableCallbacks(
                            HeartbeatDue: (entry, _) => Find(entry.CorrelationId)?.OnHeartbeatDue(),
                            UnresponsiveDue: entry => Find(entry.CorrelationId)?.OnUnresponsiveDue()));

                    // Attached before subscribing, so no request is delivered before this executor listens for it.
                    _mqttClient.ApplicationMessageReceivedAsync += MessageReceivedCallbackAsync;
                    if (_mqttClient is IMqttSessionMonitor sessionMonitor)
                    {
                        sessionMonitor.SessionLostAsync += SessionLostCallbackAsync;
                    }
                }

                _requestTopicFilter = requestTopic;
            }

            MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce;
            MqttClientSubscribeResult subAck = await _mqttClient.SubscribeAsync(new MqttClientSubscribeOptions(new MqttTopicFilter(subscriptionTopic, qos)), cancellationToken).ConfigureAwait(false);
            subAck.ThrowIfNotSuccessSubAck(qos, _commandName);

            lock (_lock)
            {
                _subscriptionTopic = subscriptionTopic;
            }

            Trace.TraceInformation($"Streaming command executor for '{_commandName}' started.");
        }

        /// <summary>
        /// Stops accepting new streaming command invocations by unsubscribing from the command topic.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            string? subscriptionTopic;
            lock (_lock)
            {
                subscriptionTopic = _subscriptionTopic;
                _subscriptionTopic = null;
            }

            if (subscriptionTopic != null)
            {
                MqttClientUnsubscribeResult unsubAck = await _mqttClient.UnsubscribeAsync(new MqttClientUnsubscribeOptions(subscriptionTopic), cancellationToken).ConfigureAwait(false);
                unsubAck.ThrowIfNotSuccessUnsubAck(_commandName);
            }

            Trace.TraceInformation($"Streaming command executor for '{_commandName}' stopped.");
        }

        /// <summary>
        /// Ends every running exchange, unsubscribes from the command topic, and releases this executor, but not the MQTT client.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        protected virtual async ValueTask DisposeAsyncCore()
        {
            ExchangeTable? table;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;
                table = _table;
            }

            _mqttClient.ApplicationMessageReceivedAsync -= MessageReceivedCallbackAsync;
            if (_mqttClient is IMqttSessionMonitor sessionMonitor)
            {
                sessionMonitor.SessionLostAsync -= SessionLostCallbackAsync;
            }

            table?.Dispose();
            foreach (ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> exchange in _exchanges.Values)
            {
                await exchange.RetireAsync().ConfigureAwait(false);
            }

            _exchanges.Clear();

            try
            {
                using CancellationTokenSource unsubscribeTimeout = new(TimeSpan.FromSeconds(5));
                await StopAsync(unsubscribeTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Streaming command executor '{_commandName}' could not unsubscribe while disposing: {ex.Message}");
            }
        }

        private ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>? Find(Guid correlationId) =>
            _exchanges.TryGetValue(correlationId, out ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>? exchange) ? exchange : null;

        private Task MessageReceivedCallbackAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            ExchangeTable? table = _table;
            string? requestTopicFilter = _requestTopicFilter;

            // A message without __stream belongs to another protocol handler on the same client, such as a unary command executor.
            if (table == null
                || requestTopicFilter == null
                || !MqttTopicProcessor.DoesTopicMatchFilter(message.Topic, requestTopicFilter)
                || message.UserProperties == null
                || !message.UserProperties.Any(p => p.Name == AkriSystemProperties.Stream))
            {
                return Task.CompletedTask;
            }

            try
            {
                HandleRequestMessage(table, args);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Streaming command executor '{_commandName}' failed to handle a request message: {ex}");
            }

            return Task.CompletedTask;
        }

        private void HandleRequestMessage(ExchangeTable table, MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            args.AutoAcknowledge = true;

            bool isKnownCorrelation = message.CorrelationData != null
                && GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? parsedCorrelation)
                && parsedCorrelation != null
                && table.TryGet(parsedCorrelation.Value, out _);

            StreamPacketValidationResult validation = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation);
            if (validation.IsProtocolViolation)
            {
                HandleViolation(table, validation, message);
                return;
            }

            if (!validation.IsValid)
            {
                return;
            }

            StreamIncomingPacket packet = validation.Packet;
            DispatchResult dispatch = table.Dispatch(packet);
            switch (dispatch.Disposition)
            {
                case DispatchDisposition.Existing:
                    ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>? exchange = Find(packet.CorrelationId);
                    if (exchange != null)
                    {
                        exchange.HandleInbound(packet, dispatch.Decision!.Value, args);
                    }
                    else if (dispatch.Decision?.ReplyStatusCode is uint statusCode)
                    {
                        // A tombstone left by a rejection that never reached a handler, re-answering a re-issued Canceled.
                        StreamingProtocol.PublishResponseStatus(_mqttClient, packet.ResponseTopic!, packet.CorrelationId, statusCode, dispatch.Decision.Value.ReplyReferenceIndex, null, packet.Header.TimeoutSeconds);
                    }

                    break;
                case DispatchDisposition.RejectedUnknownCorrelation:
                    if (dispatch.Decision?.ReplyStatusCode is uint rejectionCode)
                    {
                        InboundDecision decision = dispatch.Decision.Value;
                        StreamingProtocol.PublishResponseStatus(_mqttClient, packet.ResponseTopic!, packet.CorrelationId, rejectionCode, decision.ReplyReferenceIndex, decision.ReplyStatusMessage, packet.Header.TimeoutSeconds);
                    }

                    break;
                case DispatchDisposition.BeganExchange:
                    BeginExchange(dispatch.Entry!, packet, message, args);
                    break;
            }
        }

        private void HandleViolation(ExchangeTable table, StreamPacketValidationResult validation, MqttApplicationMessage message)
        {
            StreamProtocolViolation violation = validation.Violation!;
            Guid correlationId = validation.CorrelationId!.Value;

            if (table.TryGet(correlationId, out _))
            {
                Find(correlationId)?.HandleViolation(violation);
                return;
            }

            // The message would have begun an exchange: answer it, and keep a tombstone so its later messages do not begin it again.
            uint? timeoutSeconds = validation.ParsedHeader?.TimeoutSeconds;
            AkriMqttException error = StreamingProtocol.ViolationToError(violation, correlationId, _commandName);
            InboundDecision decision = table.RejectUnknownCorrelation(correlationId, violation.StatusCode, violation.ReferenceIndex, error, timeoutSeconds);
            if (decision.Action != InboundAction.Ignore && !string.IsNullOrEmpty(message.ResponseTopic))
            {
                StreamingProtocol.PublishResponseStatus(_mqttClient, message.ResponseTopic, correlationId, violation.StatusCode, violation.ReferenceIndex, null, timeoutSeconds, violation);
            }
        }

        private void BeginExchange(ExchangeEntry entry, StreamIncomingPacket packet, MqttApplicationMessage message, MqttApplicationMessageReceivedEventArgs args)
        {
            TReq firstPayload;
            try
            {
                firstPayload = _serializer.FromBytes<TReq>(packet.Payload, packet.ContentType, packet.PayloadFormatIndicator);
            }
            catch (Exception ex)
            {
                // A first request that cannot be deserialized is a protocol violation: answered without invoking the handler.
                StreamProtocolViolation violation = StreamingProtocol.ClassifyDeserializationFailure(ex, packet);
                InboundDecision decision = entry.StateMachine.RejectBeforeHandler(
                    violation.StatusCode,
                    violation.ReferenceIndex,
                    StreamingProtocol.ViolationToError(violation, packet.CorrelationId, _commandName));
                if (decision.ReplyStatusCode != null)
                {
                    StreamingProtocol.PublishResponseStatus(_mqttClient, packet.ResponseTopic!, packet.CorrelationId, violation.StatusCode, violation.ReferenceIndex, null, packet.Header.TimeoutSeconds, violation);
                }

                return;
            }

            ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> exchange = new(
                entry,
                new ExchangeHandleOptions
                {
                    MqttClient = _mqttClient,
                    ApplicationContext = _applicationContext,
                    Serializer = _serializer,
                    CommandName = _commandName,
                    IsExecutor = true,
                    ProducedTopic = packet.ResponseTopic!,
                    ExchangeTimeout = entry.ExchangeTimeout,
                    LivenessInterval = entry.StateMachine.LivenessInterval,
                    LivenessMode = DefaultLivenessMode,
                    StreamBufferLimit = StreamBufferLimit,
                    ManualAcknowledgement = !AutomaticallyAcknowledgeRequests,
                    Clock = _clock!,
                },
                static (payload, metadata, acknowledge) => new ReceivedStreamingExtendedRequest<TReq>(payload, metadata, acknowledge));

            Guid correlationId = packet.CorrelationId;
            _exchanges[correlationId] = exchange;
            exchange.OnRetired(() => _exchanges.TryRemove(new KeyValuePair<Guid, ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>>(correlationId, exchange)));

            RequestStreamMetadata metadata = new()
            {
                CorrelationId = correlationId,
                InvokerClientId = packet.SourceId ?? packet.Partition,
                TopicTokens = GetTopicTokens(message.Topic),
                Partition = packet.Partition,
                ContentType = packet.ContentType,
                PayloadFormatIndicator = packet.PayloadFormatIndicator,
            };

            // The first entry is buffered (and, with manual acknowledgement, held) before this callback returns.
            exchange.AcceptFirstEntry(packet, firstPayload, args);

            // The handler and its response stream run off the MQTT client's receive path.
            _ = Task.Run(() =>
            {
                IAsyncEnumerable<StreamingExtendedResponse<TResp>> responses;
                try
                {
                    responses = OnStreamingCommandReceived(exchange.Buffer.ReadAllAsync(CancellationToken.None), metadata, exchange)
                        ?? throw new InvalidOperationException("The streaming command handler returned no response stream.");
                }
                catch (Exception ex)
                {
                    // A handler that throws before returning its stream is an execution failure, like one whose stream throws.
                    responses = Throwing(ex);
                }

                return exchange.StartProducing(responses);
            });
        }

        private Dictionary<string, string> GetTopicTokens(string topic)
        {
            string fullPattern = TopicNamespace != null ? $"{TopicNamespace}/{RequestTopicPattern}" : RequestTopicPattern;
            try
            {
                return MqttTopicProcessor.GetReplacementMap(fullPattern, topic);
            }
            catch (IndexOutOfRangeException)
            {
                return new Dictionary<string, string>();
            }
        }

        private Task SessionLostCallbackAsync(MqttClientDisconnectedEventArgs args)
        {
            lock (_lock)
            {
                // The broker no longer holds the subscription, so there is nothing to unsubscribe from on stop or dispose.
                _subscriptionTopic = null;
            }

            _table?.FailAllOnSessionLost(correlationId => StreamingErrors.SessionLost(args, correlationId, _commandName));
            return Task.CompletedTask;
        }

        private string GetCommandTopic()
        {
            Dictionary<string, string> topicTokenMap = new(TopicTokenMap);
            if (ExecutorId != null)
            {
                topicTokenMap.TryAdd("executorId", ExecutorId);
            }

            StringBuilder commandTopic = new();
            if (TopicNamespace != null)
            {
                commandTopic.Append(TopicNamespace).Append('/');
            }

            commandTopic.Append(MqttTopicProcessor.ResolveTopic(RequestTopicPattern, topicTokenMap));
            return commandTopic.ToString();
        }

        private void CheckProperties()
        {
            if (TopicNamespace != null && !MqttTopicProcessor.IsValidReplacement(TopicNamespace))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(TopicNamespace), TopicNamespace, "MQTT topic namespace is not valid", commandName: _commandName);
            }

            PatternValidity patternValidity = MqttTopicProcessor.ValidateTopicPattern(RequestTopicPattern, TopicTokenMap, requireReplacement: false, out string errMsg, out string? errToken, out string? errReplacement);
            if (patternValidity != PatternValidity.Valid)
            {
                throw patternValidity switch
                {
                    PatternValidity.InvalidResidentReplacement => AkriMqttException.GetConfigurationInvalidException(errToken!, errReplacement!, errMsg, commandName: _commandName),
                    _ => AkriMqttException.GetConfigurationInvalidException(nameof(RequestTopicPattern), RequestTopicPattern, errMsg, commandName: _commandName),
                };
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<TResp>> Throwing(Exception error)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            if (error != null)
            {
                throw error;
            }

            yield break;
        }
    }
}
