// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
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
        // Used for a message that begins an exchange without a readable timeout, such as one answered with a protocol violation.
        private static readonly TimeSpan DefaultExchangeTimeout = TimeSpan.FromSeconds(10);

        private readonly ApplicationContext _applicationContext;
        private readonly IMqttPubSubClient _mqttClient;
        private readonly string _commandName;
        private readonly IPayloadSerializer _serializer;
        private readonly bool _isCompleteDelivery;
        private readonly object _lock = new();
        private readonly Dictionary<Guid, ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>> _exchanges = [];

        private string? _subscriptionTopic;
        private string? _requestTopicFilter;
        private bool _isAttached;
        private bool _requireCompleteStream;
        private int _streamBufferLimit = 1000;
        private int? _maxConcurrentExchanges;
        private int _runningExchanges;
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
        /// (raise a <see cref="StreamingApplicationException"/> to report an application error). Enumerate the request stream
        /// once: every enumeration takes entries from the same buffer, so two enumerations split the entries between them.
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
        /// The most exchanges this executor runs at once. A request stream that would begin another is answered with
        /// <c>Busy</c> (<c>503</c>) instead of invoking the handler, and its invoker reports
        /// <see cref="NoAvailableStreamingExecutorException"/>. Unlimited when null, the default; otherwise at least 1.
        /// </summary>
        public int? MaxConcurrentExchanges
        {
            get => _maxConcurrentExchanges;
            set
            {
                if (value < 1)
                {
                    throw AkriMqttException.GetConfigurationInvalidException(nameof(MaxConcurrentExchanges), value, "MaxConcurrentExchanges must be at least 1.", commandName: _commandName);
                }

                _maxConcurrentExchanges = value;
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

                // Attached before subscribing, so no request is delivered before this executor listens for it.
                if (!_isAttached)
                {
                    _isAttached = true;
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
            List<ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>> exchanges;
            lock (_lock)
            {
                if (_isDisposed)
                {
                    return;
                }

                _isDisposed = true;
                exchanges = [.. _exchanges.Values];
                _exchanges.Clear();
            }

            _mqttClient.ApplicationMessageReceivedAsync -= MessageReceivedCallbackAsync;
            if (_mqttClient is IMqttSessionMonitor sessionMonitor)
            {
                sessionMonitor.SessionLostAsync -= SessionLostCallbackAsync;
            }

            foreach (ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> exchange in exchanges)
            {
                exchange.Dispose();
            }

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

        private Task MessageReceivedCallbackAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            string? requestTopicFilter = _requestTopicFilter;

            // A message without __stream belongs to another protocol handler on the same client, such as a unary command executor.
            if (requestTopicFilter == null
                || !MqttTopicProcessor.DoesTopicMatchFilter(message.Topic, requestTopicFilter)
                || message.UserProperties == null
                || !message.UserProperties.Any(p => p.Name == AkriSystemProperties.Stream))
            {
                return Task.CompletedTask;
            }

            try
            {
                HandleRequestMessage(args);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Streaming command executor '{_commandName}' failed to handle a request message: {ex}");
            }

            return Task.CompletedTask;
        }

        private void HandleRequestMessage(MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            args.AutoAcknowledge = true;

            // A message without usable correlation data belongs to no exchange, and is discarded.
            if (message.CorrelationData == null || !GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? parsed) || parsed is not Guid correlationId)
            {
                return;
            }

            ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>? exchange;
            bool isNew = false;
            bool isBusy = false;
            StreamPacketValidationResult validation;
            lock (_lock)
            {
                _exchanges.TryGetValue(correlationId, out exchange);
                validation = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: exchange != null);

                // A message for an unknown correlation that is not discarded either begins an exchange or is answered without
                // invoking the handler; either way its state is kept, so the exchange's later messages do not begin it again.
                if (exchange == null && validation.Disposition != StreamPacketDisposition.DiscardSilently && !_isDisposed)
                {
                    // Only a data entry begins an exchange that runs the handler, so only it counts against MaxConcurrentExchanges.
                    bool runsHandler = validation.IsValid && validation.Packet.Header.Kind == StreamPacketKind.Data;
                    isBusy = runsHandler && _runningExchanges >= MaxConcurrentExchanges;
                    if (runsHandler && !isBusy)
                    {
                        _runningExchanges++;
                    }

                    exchange = NewExchange(correlationId, message.ResponseTopic!, validation.ParsedHeader, countsAsRunning: runsHandler && !isBusy);
                    _exchanges.Add(correlationId, exchange);
                    isNew = true;
                }
            }

            if (exchange == null)
            {
                return;
            }

            if (validation.IsProtocolViolation)
            {
                exchange.ReceiveViolation(validation.Violation);
                return;
            }

            if (!validation.IsValid)
            {
                return;
            }

            StreamIncomingPacket packet = validation.Packet;
            if (isNew && packet.Header is { Kind: StreamPacketKind.Control, ControlWord: StreamControlWord.Last, Index: > 0 })
            {
                // TLA+ Fix 2: every request entry went to an earlier executor, so none remains for this one; a last never begins an
                // exchange, and the tombstone keeps repeated last heartbeats from triggering this again.
                StreamIncompleteException incomplete = StreamingErrors.IncompleteSent(0, packet.Header.Index, producerChanged: false, packet.CorrelationId, _commandName);
                exchange.Reject(new OutboundStatus(StreamStatusCode.Incomplete, packet.Header.Index, incomplete.Message), incomplete);
                return;
            }

            if (isBusy)
            {
                // The tombstone keeps the exchange's later messages from beginning it again once a slot frees up.
                NoAvailableStreamingExecutorException busy = StreamingErrors.ExecutorBusy(
                    isRemote: false,
                    $"The streaming executor already runs {MaxConcurrentExchanges} exchanges, as many as it allows.",
                    correlationId,
                    _commandName);
                exchange.Reject(new OutboundStatus(StreamStatusCode.Busy, StatusMessage: busy.Message), busy);
                return;
            }

            exchange.Receive(packet, args);
            if (isNew && packet.Header.Kind == StreamPacketKind.Data && !exchange.IsTerminal)
            {
                StartHandler(exchange, packet, message.Topic);
            }
        }

        private ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> NewExchange(Guid correlationId, string responseTopic, StreamHeader? firstHeader, bool countsAsRunning) =>
            new(
                new ExchangeHandleOptions
                {
                    MqttClient = _mqttClient,
                    ApplicationContext = _applicationContext,
                    Serializer = _serializer,
                    CommandName = _commandName,
                    IsExecutor = true,
                    RequireCompleteStream = RequireCompleteStream,
                    Route = new StreamRoute(responseTopic, correlationId),
                    ExchangeTimeout = firstHeader?.TimeoutSeconds is uint timeout ? TimeSpan.FromSeconds(Math.Min(timeout, StreamHeaderCodec.MaxIntervalSeconds)) : DefaultExchangeTimeout,
                    LivenessInterval = firstHeader?.LivenessIntervalSeconds is uint liveness ? TimeSpan.FromSeconds(Math.Min(liveness, StreamHeaderCodec.MaxIntervalSeconds)) : null,
                    LivenessMode = DefaultLivenessMode,
                    StreamBufferLimit = StreamBufferLimit,
                    ManualAcknowledgement = !AutomaticallyAcknowledgeRequests,
                    TimeProvider = TimeProvider,
                    OnEnded = countsAsRunning ? ReleaseRunningExchange : null,
                },
                static (payload, metadata, acknowledge) => new ReceivedStreamingExtendedRequest<TReq>(payload, metadata, acknowledge),
                Forget);

        private void ReleaseRunningExchange()
        {
            lock (_lock)
            {
                _runningExchanges--;
            }
        }

        // Invokes the handler for an exchange its first data entry began; the handler and its response stream run off the MQTT
        // client's receive path.
        private void StartHandler(ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> exchange, StreamIncomingPacket first, string topic)
        {
            RequestStreamMetadata metadata = new()
            {
                CorrelationId = first.CorrelationId,
                InvokerClientId = first.SourceId ?? first.Partition,
                TopicTokens = GetTopicTokens(topic),
                Partition = first.Partition,
                ContentType = first.ContentType,
                PayloadFormatIndicator = first.PayloadFormatIndicator,
            };

            _ = Task.Run(() =>
            {
                IAsyncEnumerable<StreamingExtendedResponse<TResp>> responses;
                try
                {
                    responses = OnStreamingCommandReceived(exchange.Entries, metadata, exchange)
                        ?? throw new InvalidOperationException("The streaming command handler returned no response stream.");
                }
                catch (Exception ex)
                {
                    // A handler that throws before returning its stream is an execution failure, like one whose stream throws.
                    exchange.FailProducing(StreamingErrors.LocalStreamFailure(ex, exchange.CorrelationId, _commandName));
                    return Task.CompletedTask;
                }

                return exchange.ProduceAsync(responses, static response => (response.Payload, response.Metadata, response.MessageExpiry));
            });
        }

        // Forgets an exchange once its tombstone is evicted.
        private void Forget(ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> exchange)
        {
            lock (_lock)
            {
                if (_exchanges.TryGetValue(exchange.CorrelationId, out ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>? current) && current == exchange)
                {
                    _exchanges.Remove(exchange.CorrelationId);
                }
            }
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
            List<ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>>> exchanges;
            lock (_lock)
            {
                // The broker no longer holds the subscription, so there is nothing to unsubscribe from on stop or dispose.
                _subscriptionTopic = null;
                exchanges = [.. _exchanges.Values];
            }

            foreach (ExchangeHandle<TResp, TReq, ReceivedStreamingExtendedRequest<TReq>> exchange in exchanges)
            {
                exchange.Fail(StreamingErrors.SessionLost(args, exchange.CorrelationId, _commandName));
            }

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
    }
}
