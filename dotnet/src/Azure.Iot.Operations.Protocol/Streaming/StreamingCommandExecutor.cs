// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// Executes a streaming command (ADR 25): receives a stream of requests and returns a stream of responses in one exchange.
    /// </summary>
    public abstract class StreamingCommandExecutor<TReq, TResp> : IAsyncDisposable, IExchangeOwner
        where TReq : class
        where TResp : class
    {
        private readonly object _lock = new();
        private readonly ApplicationContext _applicationContext;
        private readonly IMqttPubSubClient _mqttClient;
        private readonly string _commandName;
        private readonly IPayloadSerializer _serializer;
        private readonly Dictionary<Guid, ExchangeHandle<TReq, TResp>> _exchanges = [];
        private readonly bool _requireCompleteStream;
        private int _streamBufferLimit = 1000;
        private TimeSpan _defaultExchangeTimeout = StreamHeaderCodec.DefaultExchangeTimeout;

        // Exchanges whose handler runs; guarded by _lock.
        private int _running;
        private string? _requestTopicFilter;

        // The full topic pattern with the configured token values filled in.
        private string _topicPattern = string.Empty;
        private string? _subscription;
        private bool _attached;
        private bool _disposed;

        /// <summary>
        /// Creates a streaming command executor.
        /// </summary>
        /// <param name="applicationContext">The application context whose clock stamps every entry this executor sends.</param>
        /// <param name="mqttClient">The MQTT client to use; if it is an <see cref="IMqttSessionMonitor"/>, losing its session ends every exchange.</param>
        /// <param name="commandName">The command's name.</param>
        /// <param name="serializer">The serializer for requests and responses.</param>
        protected StreamingCommandExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient, string commandName, IPayloadSerializer serializer)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(commandName), string.Empty);
            }

            _applicationContext = applicationContext;
            _mqttClient = mqttClient ?? throw AkriMqttException.GetArgumentInvalidException(commandName, nameof(mqttClient), string.Empty);
            _commandName = commandName;
            _serializer = serializer ?? throw AkriMqttException.GetArgumentInvalidException(commandName, nameof(serializer), string.Empty);
            _requireCompleteStream = AttributeRetriever.HasAttribute<CompleteDeliveryAttribute>(this);
            ServiceGroupId = AttributeRetriever.GetAttribute<ServiceGroupIdAttribute>(this)?.Id ?? string.Empty;
            RequestTopicPattern = AttributeRetriever.GetAttribute<CommandTopicAttribute>(this)?.RequestTopic ?? string.Empty;
            TopicTokenMap = new();
        }

        /// <summary>
        /// Called once per exchange, when it begins, with the request stream and the exchange handle. Returns the response stream: the SDK sends its entries, then ends it when the stream completes, or
        /// fails it when the stream or the handler throws.
        /// </summary>
        public required Func<
            IAsyncEnumerable<StreamEntry<TReq>>,
            IExecutorExchangeHandle,
            IAsyncEnumerable<StreamEntry<TResp>>> OnStreamingCommandReceived { get; set; }

        /// <summary>
        /// The executor's ID, as in the unary command executor.
        /// </summary>
        public string? ExecutorId { get; init; }

        /// <summary>
        /// The shared-subscription group of this executor; by default from the class's <see cref="ServiceGroupIdAttribute"/>. Empty
        /// for a non-shared subscription.
        /// </summary>
        public string ServiceGroupId { get; init; }

        /// <summary>
        /// The request topic pattern; by default from the class's <see cref="CommandTopicAttribute"/>.
        /// </summary>
        public string RequestTopicPattern { get; init; }

        /// <summary>
        /// A namespace prepended to the request topic.
        /// </summary>
        public string? TopicNamespace { get; set; }

        /// <summary>
        /// The topic token replacements this executor subscribes with; tokens without one match any value.
        /// </summary>
        public Dictionary<string, string> TopicTokenMap { get; protected set; }

        /// <summary>
        /// The most requests held until the handler takes them; one more ends the exchange with <c>Overflow</c>. At least 1.
        /// </summary>
        public int StreamBufferLimit
        {
            get => _streamBufferLimit;
            set => _streamBufferLimit = value >= 1 ? value : throw AkriMqttException.GetConfigurationInvalidException(nameof(StreamBufferLimit), value, "StreamBufferLimit must be at least 1", commandName: _commandName);
        }

        /// <summary>
        /// How long this executor remembers an exchange it answered but did not start, and how long that answer is valid. Rounded up to whole seconds; 10 seconds by default,
        /// at most 4,294,967 seconds.
        /// </summary>
        public TimeSpan DefaultExchangeTimeout
        {
            get => _defaultExchangeTimeout;
            set => _defaultExchangeTimeout = StreamHeaderCodec.ValidDuration(value, nameof(DefaultExchangeTimeout), _commandName);
        }

        /// <summary>
        /// What keeps each exchange's heartbeats going when its invoker enabled liveness; a handler may override it per exchange
        /// through <see cref="IExecutorExchangeHandle.HeartbeatMode"/>.
        /// </summary>
        public HeartbeatMode DefaultHeartbeatMode { get; set; } = HeartbeatMode.Automatic;

        /// <summary>
        /// The most exchanges this executor runs at once; one more is answered with <c>Busy</c> (503), which
        /// the invoker reports as a remote <see cref="NoAvailableStreamingExecutorException"/>. Null (default) for no limit.
        /// </summary>
        public int? MaxConcurrentExchanges { get; set; }

        /// <summary>
        /// The completeness check for the request stream: a lost request, or a missing tail before the end, ends the exchange
        /// with <c>Incomplete</c>. Always true, and cannot be set to false, for a command marked
        /// <see cref="CompleteDeliveryAttribute"/>.
        /// </summary>
        public bool RequireCompleteStream
        {
            get => _requireCompleteStream;
            init => _requireCompleteStream = value || !AttributeRetriever.HasAttribute<CompleteDeliveryAttribute>(this) ? value : throw AkriMqttException.GetConfigurationInvalidException(nameof(RequireCompleteStream), value, "A command marked [CompleteDelivery] always requires a complete stream", commandName: _commandName);
        }

        /// <summary>
        /// The time source of the exchange timeouts and liveness timers.
        /// </summary>
        public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

        IMqttPubSubClient IExchangeOwner.Client => _mqttClient;

        IPayloadSerializer IExchangeOwner.Serializer => _serializer;

        HybridLogicalClock IExchangeOwner.Clock => _applicationContext.ApplicationHlc;

        /// <summary>
        /// Subscribes to the request topic and begins accepting exchanges.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mqttClient.ProtocolVersion != MqttProtocolVersion.V500)
            {
                throw AkriMqttException.GetConfigurationInvalidException("MQTTClient.ProtocolVersion", _mqttClient.ProtocolVersion, "The provided MQTT client is not configured for MQTT version 5", commandName: _commandName);
            }

            if (string.IsNullOrEmpty(_mqttClient.ClientId))
            {
                throw new InvalidOperationException("No MQTT client ID configured. Connect to the MQTT broker before starting a command executor.");
            }

            if (TopicNamespace != null && !MqttTopicProcessor.IsValidReplacement(TopicNamespace))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(TopicNamespace), TopicNamespace, "MQTT topic namespace is not valid", commandName: _commandName);
            }

            PatternValidity validity = MqttTopicProcessor.ValidateTopicPattern(RequestTopicPattern, TopicTokenMap, requireReplacement: false, out string errMsg, out string? errToken, out string? errReplacement);
            if (validity != PatternValidity.Valid)
            {
                throw validity == PatternValidity.InvalidResidentReplacement
                    ? AkriMqttException.GetConfigurationInvalidException(errToken!, errReplacement!, errMsg, commandName: _commandName)
                    : AkriMqttException.GetConfigurationInvalidException(nameof(RequestTopicPattern), RequestTopicPattern, errMsg, commandName: _commandName);
            }

            _topicPattern = FullTopicPattern;
            foreach (KeyValuePair<string, string> token in TopicTokenMap)
            {
                _topicPattern = _topicPattern.Replace($"{{{token.Key}}}", token.Value, StringComparison.Ordinal);
            }

            string topic = MqttTopicProcessor.ResolveTopic(FullTopicPattern, TopicTokenMap);
            Attach(topic);
            if (_subscription == null)
            {
                string filter = ServiceGroupId != string.Empty ? $"$share/{ServiceGroupId}/{topic}" : topic;
                MqttClientSubscribeResult subAck = await _mqttClient.SubscribeAsync(new MqttClientSubscribeOptions(new MqttTopicFilter(filter, MqttQualityOfServiceLevel.AtLeastOnce)), cancellationToken).ConfigureAwait(false);
                subAck.ThrowIfNotSuccessSubAck(MqttQualityOfServiceLevel.AtLeastOnce, _commandName);
                _subscription = filter;
            }
        }

        /// <summary>
        /// Unsubscribes from the request topic. Exchanges already running continue.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_subscription != null)
            {
                MqttClientUnsubscribeResult unsubAck = await _mqttClient.UnsubscribeAsync(new MqttClientUnsubscribeOptions(_subscription), cancellationToken).ConfigureAwait(false);
                unsubAck.ThrowIfNotSuccessUnsubAck(_commandName);
                _subscription = null;
            }
        }

        /// <summary>
        /// Disposes this executor, but not its MQTT client. Exchanges still running end locally as canceled; nothing is sent.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore(false, CancellationToken.None).ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes this executor, but not its MQTT client. Exchanges still running end locally as canceled; nothing is sent.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async ValueTask DisposeAsync(CancellationToken cancellationToken)
        {
            await DisposeAsyncCore(false, cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1816 // Dispose methods should call SuppressFinalize. Reason: this is a dispose method
            GC.SuppressFinalize(this);
#pragma warning restore CA1816
        }

        /// <summary>
        /// Disposes this executor and, if <paramref name="disposing"/> is true, its MQTT client.
        /// </summary>
        /// <param name="disposing">True to dispose the MQTT client too.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async ValueTask DisposeAsync(bool disposing, CancellationToken cancellationToken = default)
        {
            await DisposeAsyncCore(disposing, cancellationToken).ConfigureAwait(false);
#pragma warning disable CA1816 // Call GC.SuppressFinalize correctly
            GC.SuppressFinalize(this);
#pragma warning restore CA1816
        }

        /// <summary>
        /// Disposes this executor and, if <paramref name="disposing"/> is true, its MQTT client.
        /// </summary>
        /// <param name="disposing">True to dispose the MQTT client too.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        protected virtual async ValueTask DisposeAsyncCore(bool disposing, CancellationToken cancellationToken)
        {
            List<ExchangeHandle<TReq, TResp>> running;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Detach();
                running = [.. _exchanges.Values];
                _exchanges.Clear();
            }

            foreach (ExchangeHandle<TReq, TResp> exchange in running)
            {
                exchange.Abort();
            }

            if (disposing)
            {
                await _mqttClient.DisposeAsync(disposing, cancellationToken).ConfigureAwait(false);
            }
        }

        void IExchangeOwner.Forget(Guid correlationId, IExchangeHandle exchange)
        {
            lock (_lock)
            {
                if (_exchanges.TryGetValue(correlationId, out var registered) && registered == exchange)
                {
                    _exchanges.Remove(correlationId);
                }
            }
        }

        private string FullTopicPattern => TopicNamespace != null ? $"{TopicNamespace}/{RequestTopicPattern}" : RequestTopicPattern;

        private Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            if (!MqttTopicProcessor.DoesTopicMatchFilter(message.Topic, Volatile.Read(ref _requestTopicFilter)!))
            {
                return Task.CompletedTask;
            }

            // A message with no usable correlation can be neither tied to an exchange nor answered: it is acknowledged and discarded.
            StreamPacket<TReq>? packet = StreamHeaderCodec.Decode<TReq>(message, fromInvoker: true, _serializer);
            if (packet == null)
            {
                return Task.CompletedTask;
            }

            ExchangeHandle<TReq, TResp>? exchange;
            bool atCapacity;
            lock (_lock)
            {
                if (_disposed)
                {
                    return Task.CompletedTask;
                }

                atCapacity = _running >= MaxConcurrentExchanges;
                _exchanges.TryGetValue(packet.CorrelationId, out exchange);
            }

            if (exchange != null)
            {
                exchange.OnMessage(packet);
                return Task.CompletedTask;
            }

            // Not a streaming message, for example a unary request on the same topic.
            if (StreamHeaderCodec.Property(message, AkriSystemProperties.Stream) == null)
            {
                return Task.CompletedTask;
            }

            // Begin decides on a handle no one else can reach yet, so it, and the end of the exchange it may cause, run outside the
            // lock. The receive callback takes one message at a time: no other one registers this correlation meanwhile, and the
            // running count can only fall.
            ExchangeMetadata metadata = new(
                packet.CorrelationId,
                StreamHeaderCodec.Property(message, AkriSystemProperties.SourceId),
                GetTopicTokens(message.Topic),
                StreamHeaderCodec.Property(message, StreamHeaderCodec.Partition));
            exchange = new(this, metadata, RequireCompleteStream, StreamBufferLimit, Received(packet.Timeout) ?? DefaultExchangeTimeout, Received(packet.Liveness), DefaultHeartbeatMode, packet.ResponseTopic, null);
            Decision begun = exchange.Begin(packet, atCapacity);
            if (begun == default)
            {
                return Task.CompletedTask;
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    return Task.CompletedTask;
                }

                if (begun.Effect == Effect.Begin)
                {
                    _running++;
                    exchange.HoldSlot(ReleaseSlot);
                }

                _exchanges[packet.CorrelationId] = exchange;
            }

            exchange.Start();
            if (begun.Effect == Effect.Begin)
            {
                ExchangeHandle<TReq, TResp> started = exchange;
                started.Produce(() => OnStreamingCommandReceived(started.Entries, started));
            }

            exchange.Apply(packet, begun);
            return Task.CompletedTask;
        }

        // Only a configured token can have a value of several levels, since the subscription matches one level for each other token.
        private Dictionary<string, string> GetTopicTokens(string topic)
        {
            Dictionary<string, string> tokens = new(TopicTokenMap);
            foreach (KeyValuePair<string, string> token in MqttTopicProcessor.GetReplacementMap(_topicPattern, topic))
            {
                tokens[token.Key] = token.Value;
            }

            return tokens;
        }

        private Task OnSessionLostAsync(MqttClientDisconnectedEventArgs args)
        {
            AkriMqttException error = StreamingErrors.SessionLost(args);
            List<ExchangeHandle<TReq, TResp>> running;
            lock (_lock)
            {
                _subscription = null;
                running = [.. _exchanges.Values];
            }

            foreach (ExchangeHandle<TReq, TResp> exchange in running)
            {
                exchange.End(error);
            }

            return Task.CompletedTask;
        }

        private void Attach(string requestTopicFilter)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Volatile.Write(ref _requestTopicFilter, requestTopicFilter);
                if (!_attached)
                {
                    _mqttClient.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;
                    if (_mqttClient is IMqttSessionMonitor monitor)
                    {
                        monitor.SessionLostAsync += OnSessionLostAsync;
                    }

                    _attached = true;
                }
            }
        }

        private void Detach()
        {
            if (_attached)
            {
                _mqttClient.ApplicationMessageReceivedAsync -= OnMessageReceivedAsync;
                if (_mqttClient is IMqttSessionMonitor monitor)
                {
                    monitor.SessionLostAsync -= OnSessionLostAsync;
                }
            }
        }

        // The executor uses the longest duration it supports in place of a longer received one.
        private static TimeSpan? Received(uint? seconds) => seconds == null ? null : StreamHeaderCodec.Limit(TimeSpan.FromSeconds(seconds.Value));

        private void ReleaseSlot()
        {
            lock (_lock)
            {
                _running--;
            }
        }
    }
}
