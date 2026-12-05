// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The invoker side of a streaming command (ADR 25): it supplies a request stream and consumes the executor's response
    /// stream. One invoker can run any number of independent exchanges at once.
    /// </summary>
    /// <typeparam name="TReq">The payload type of the request stream.</typeparam>
    /// <typeparam name="TResp">The payload type of the response stream.</typeparam>
    public abstract class StreamingCommandInvoker<TReq, TResp> : IAsyncDisposable
        where TReq : class
        where TResp : class
    {
        private static readonly TimeSpan DefaultExchangeTimeout = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan UnsubscribeOnDisposeTimeout = TimeSpan.FromSeconds(5);

        private readonly ApplicationContext _applicationContext;
        private readonly IMqttPubSubClient _mqttClient;
        private readonly string _commandName;
        private readonly IPayloadSerializer _serializer;
        private readonly bool _isCompleteDelivery;
        private readonly object _lock = new();
        private readonly Dictionary<string, Task> _subscriptions = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>> _exchanges = [];

        private bool _isAttached;
        private bool _requireCompleteStream;
        private int _streamBufferLimit = 1000;
        private bool _isDisposed;

        protected StreamingCommandInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient, string commandName, IPayloadSerializer serializer)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(commandName), string.Empty);
            }

            _applicationContext = applicationContext ?? throw AkriMqttException.GetConfigurationInvalidException(nameof(applicationContext), null, commandName: commandName);
            _mqttClient = mqttClient ?? throw AkriMqttException.GetConfigurationInvalidException(nameof(mqttClient), null, commandName: commandName);
            _commandName = commandName;
            _serializer = serializer ?? throw AkriMqttException.GetConfigurationInvalidException(nameof(serializer), null, commandName: commandName);

            _isCompleteDelivery = AttributeRetriever.HasAttribute<CompleteDeliveryAttribute>(this);
            _requireCompleteStream = _isCompleteDelivery;

            RequestTopicPattern = AttributeRetriever.GetAttribute<CommandTopicAttribute>(this)?.RequestTopic ?? string.Empty;
            TopicTokenMap = new();
        }

        /// <summary>
        /// The topic token replacement map that this streaming command invoker uses by default.
        /// </summary>
        /// <remarks>
        /// Token replacement values can also be specified per invocation with the <c>additionalTopicTokenMap</c> argument of
        /// <see cref="InvokeStreamingCommandAsync"/>.
        /// </remarks>
        public Dictionary<string, string> TopicTokenMap { get; protected set; }

        public string RequestTopicPattern { get; init; }

        public string? TopicNamespace { get; set; }

        /// <summary>
        /// The prefix to use in the response topic. This value is ignored if <see cref="ResponseTopicPattern"/> is set.
        /// </summary>
        /// <remarks>
        /// If no prefix or suffix is specified, and no value is provided in <see cref="ResponseTopicPattern"/>, then the
        /// prefix is "clients/{invokerClientId}" for security purposes.
        /// </remarks>
        public string? ResponseTopicPrefix { get; set; }

        /// <summary>
        /// The suffix to use in the response topic. This value is ignored if <see cref="ResponseTopicPattern"/> is set.
        /// </summary>
        public string? ResponseTopicSuffix { get; set; }

        /// <summary>
        /// If provided, this topic pattern is used for the response topic.
        /// </summary>
        /// <remarks>
        /// If not provided, and no value is provided for <see cref="ResponseTopicPrefix"/> or <see cref="ResponseTopicSuffix"/>,
        /// the pattern is clients/{mqtt client id}/{request topic pattern}.
        /// </remarks>
        public string? ResponseTopicPattern { get; set; }

        /// <summary>
        /// The maximum number of received responses held until the caller takes them; another response arriving while the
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
        /// Strict completeness for the response stream: a lost response, a missing tail before <c>last</c>, or a changed producer
        /// ends the exchange with <c>Incomplete</c> instead of completing normally. Always true, and cannot be set to false, for a
        /// command marked <see cref="CompleteDeliveryAttribute"/>; other commands may opt in. Applies to the shortcuts too.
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

        /// <summary>The clock and timer source of the exchanges; tests replace it to drive virtual time.</summary>
        internal TimeProvider TimeProvider { get; set; } = TimeProvider.System;

        /// <summary>
        /// Invokes the streaming command: sends the mandatory first request and returns once the broker accepted it, without
        /// waiting for the rest of the request stream, which is sent in the background.
        /// </summary>
        /// <param name="requests">The request stream; it must contain at least one entry.</param>
        /// <param name="additionalTopicTokenMap">Topic token replacements for this invocation, in addition to <see cref="TopicTokenMap"/>.</param>
        /// <param name="exchangeTimeout">
        /// The total budget of the whole exchange, counted from the first request and never reset; rounded up to whole seconds.
        /// Defaults to 10 seconds; at most about 49.7 days.
        /// </param>
        /// <param name="livenessInterval">
        /// Enables liveness: the exchange ends if the executor is silent for 3x this interval. Rounded up to whole seconds; at
        /// most about 49.7 days.
        /// </param>
        /// <param name="correlationId">The correlation ID of the exchange; a new one when not provided.</param>
        /// <param name="cancellationToken">
        /// Cancels the invocation while the first request is sent; once the exchange is established, signaling it makes a
        /// best-effort cancellation of the exchange. Use <see cref="IExchangeHandle.CancelAsync"/> to cancel and await the outcome.
        /// </param>
        /// <returns>The response stream and the exchange handle.</returns>
        /// <exception cref="NoAvailableStreamingExecutorException">No executor is subscribed to the command topic.</exception>
        public async Task<(IResponseStream<StreamingExtendedResponse<TResp>> Responses, IExchangeHandle Exchange)> InvokeStreamingCommandAsync(
            IAsyncEnumerable<StreamingExtendedRequest<TReq>> requests,
            Dictionary<string, string>? additionalTopicTokenMap = null,
            TimeSpan? exchangeTimeout = default,
            TimeSpan? livenessInterval = default,
            Guid? correlationId = default,
            CancellationToken cancellationToken = default)
        {
            ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange = await InvokeCoreAsync(requests, additionalTopicTokenMap, exchangeTimeout, livenessInterval, correlationId, cancellationToken).ConfigureAwait(false);
            return (new ResponseStream<StreamingExtendedResponse<TResp>>(exchange.Entries, exchange.ResponseMetadata), exchange);
        }

        private async Task<ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>> InvokeCoreAsync(
            IAsyncEnumerable<StreamingExtendedRequest<TReq>> requests,
            Dictionary<string, string>? additionalTopicTokenMap,
            TimeSpan? exchangeTimeout,
            TimeSpan? livenessInterval,
            Guid? correlationId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (requests == null)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(requests), null, "The request stream must not be null.");
            }

            TimeSpan reifiedTimeout = ReifyInterval(exchangeTimeout ?? DefaultExchangeTimeout, nameof(exchangeTimeout));
            TimeSpan? reifiedLiveness = livenessInterval is TimeSpan interval ? ReifyInterval(interval, nameof(livenessInterval)) : null;
            Guid exchangeId = correlationId ?? Guid.NewGuid();

            if (_mqttClient.ProtocolVersion != MqttProtocolVersion.V500)
            {
                throw AkriMqttException.GetConfigurationInvalidException(
                    "MQTTClient.ProtocolVersion",
                    _mqttClient.ProtocolVersion,
                    "The provided MQTT client is not configured for MQTT version 5",
                    commandName: _commandName);
            }

            string? clientId = _mqttClient.ClientId;
            if (string.IsNullOrEmpty(clientId))
            {
                throw new AkriMqttException("No MQTT client Id configured. Must connect to the MQTT broker before invoking a streaming command.")
                {
                    Kind = AkriMqttErrorKind.StateInvalid,
                    IsShallow = true,
                    IsRemote = false,
                    CommandName = _commandName,
                    CorrelationId = exchangeId,
                };
            }

            Dictionary<string, string> combinedTopicTokenMap = new(TopicTokenMap);
            if (additionalTopicTokenMap != null)
            {
                foreach (KeyValuePair<string, string> token in additionalTopicTokenMap)
                {
                    combinedTopicTokenMap.TryAdd(token.Key, token.Value);
                }
            }

            ThrowIfInvalidPattern(RequestTopicPattern, nameof(RequestTopicPattern), combinedTopicTokenMap);

            string requestTopic = GetCommandTopic(RequestTopicPattern, combinedTopicTokenMap);
            string responseTopicPattern = GenerateResponseTopicPattern(clientId, combinedTopicTokenMap);
            string responseTopic = GetCommandTopic(responseTopicPattern, combinedTopicTokenMap);
            string responseTopicFilter = GetCommandTopic(responseTopicPattern, TopicTokenMap);

            AttachOnce();

            // The response topic is subscribed before the first request is published, so no early response is missed.
            await SubscribeAsNeededAsync(responseTopicFilter, cancellationToken).ConfigureAwait(false);

            // The exchange is registered before its first request is published, so a response that arrives before the PUBACK
            // is buffered rather than dropped.
            ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                if (_exchanges.ContainsKey(exchangeId))
                {
                    throw DuplicateCorrelation(exchangeId);
                }

                exchange = new ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>(
                    new ExchangeHandleOptions
                    {
                        MqttClient = _mqttClient,
                        ApplicationContext = _applicationContext,
                        Serializer = _serializer,
                        CommandName = _commandName,
                        IsExecutor = false,
                        RequireCompleteStream = RequireCompleteStream,
                        Route = new StreamRoute(requestTopic, exchangeId, responseTopic, Partition: clientId, SourceId: clientId),
                        ExchangeTimeout = reifiedTimeout,
                        LivenessInterval = reifiedLiveness,
                        StreamBufferLimit = StreamBufferLimit,
                        TimeProvider = TimeProvider,
                    },
                    static (payload, metadata, _) => new StreamingExtendedResponse<TResp>(payload, metadata),
                    Forget);
                _exchanges.Add(exchangeId, exchange);
            }

            // The request stream is sent in the background; the invocation returns once the broker accepted the first request.
            _ = exchange.ProduceAsync(requests, static request => (request.Payload, request.Metadata, request.MessageExpiry));

            bool established;
            try
            {
                established = await exchange.FirstEntryAccepted.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                // The first request may already be on its way: cancel the exchange so the executor does not run it unanswered.
                exchange.CancelInBackground();
                throw new AkriMqttException($"Streaming command '{_commandName}' was canceled while sending its first request.", ex)
                {
                    Kind = AkriMqttErrorKind.Cancellation,
                    IsShallow = false,
                    IsRemote = false,
                    CommandName = _commandName,
                    CorrelationId = exchangeId,
                };
            }

            if (!established)
            {
                // The exchange never got under way, so it is forgotten rather than kept as a tombstone.
                Exception error = exchange.TerminalError ?? StreamingErrors.ExchangeTimeout(reifiedTimeout, exchangeId, _commandName);
                Forget(exchange);
                exchange.Dispose();
                throw error;
            }

            exchange.CancelWhenSignaled(cancellationToken);
            return exchange;
        }

        /// <summary>
        /// Invokes the streaming command with a single request and returns the response payloads as a plain sequence.
        /// </summary>
        /// <remarks>
        /// Each entry's index and timestamp are hidden, so a lost entry or a changed producer cannot be detected by the caller;
        /// use <see cref="RequireCompleteStream"/> (always on for a <see cref="CompleteDeliveryAttribute"/> command) when the
        /// result must be complete. Ending the enumeration early, or canceling it, cancels the exchange.
        /// </remarks>
        /// <param name="request">The single request.</param>
        /// <param name="additionalTopicTokenMap">Topic token replacements for this invocation.</param>
        /// <param name="exchangeTimeout">The total budget of the whole exchange; defaults to 10 seconds.</param>
        /// <param name="livenessInterval">Enables liveness with this interval.</param>
        /// <param name="cancellationToken">Cancels the invocation and the enumeration.</param>
        /// <returns>The response payloads, in the order received.</returns>
        public async IAsyncEnumerable<TResp> ExecuteStreamingAsync(
            TReq request,
            Dictionary<string, string>? additionalTopicTokenMap = null,
            TimeSpan? exchangeTimeout = default,
            TimeSpan? livenessInterval = default,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange = await InvokeCoreAsync(SingleRequest(request), additionalTopicTokenMap, exchangeTimeout, livenessInterval, null, cancellationToken).ConfigureAwait(false);

            bool completed = false;
            try
            {
                await foreach (StreamingExtendedResponse<TResp> response in exchange.Entries.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    yield return response.Payload;
                }

                completed = true;
            }
            finally
            {
                if (!completed)
                {
                    exchange.CancelInBackground();
                }
            }
        }

        /// <summary>
        /// Invokes the streaming command with batch pull (ADR 25 "Consumer-set pace"): it asks for one batch at a time on the
        /// request stream, asking for the next only once the caller has consumed the current one, so the response buffer never
        /// holds more than <paramref name="batchSize"/> entries and never overflows.
        /// </summary>
        /// <remarks>
        /// The executor answers each request with up to <paramref name="batchSize"/> entries and ends its response stream once it
        /// has nothing more; the request stream stays open until then and is closed with <c>last</c> when the response stream
        /// ends or the caller stops. Ending the enumeration early, or canceling it, cancels the exchange.
        /// </remarks>
        /// <param name="batchRequestFactory">Builds the request asking for a batch, from the batch's index and the batch size.</param>
        /// <param name="batchSize">The most entries in one batch; at least 1 and at most <see cref="StreamBufferLimit"/>.</param>
        /// <param name="additionalTopicTokenMap">Topic token replacements for this invocation.</param>
        /// <param name="exchangeTimeout">The total budget of the whole exchange; defaults to 10 seconds.</param>
        /// <param name="livenessInterval">Enables liveness with this interval.</param>
        /// <param name="cancellationToken">Cancels the invocation and the enumeration.</param>
        /// <returns>The response payloads, in the order received.</returns>
        public IAsyncEnumerable<TResp> ExecuteStreamingBatchedAsync(
            Func<int, int, TReq> batchRequestFactory,
            int batchSize,
            Dictionary<string, string>? additionalTopicTokenMap = null,
            TimeSpan? exchangeTimeout = default,
            TimeSpan? livenessInterval = default,
            CancellationToken cancellationToken = default)
        {
            // Checked here rather than in the iterator, so a bad argument fails the call instead of the first enumeration.
            if (batchRequestFactory == null)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(batchRequestFactory), null, "The batch request factory must not be null.");
            }

            if (batchSize < 1 || batchSize > StreamBufferLimit)
            {
                throw AkriMqttException.GetArgumentInvalidException(
                    _commandName,
                    nameof(batchSize),
                    batchSize,
                    $"The batch size must be at least 1 and at most the stream buffer limit ({StreamBufferLimit}), so a batch never overflows the response buffer.");
            }

            return ExecuteStreamingBatchedCoreAsync(batchRequestFactory, batchSize, additionalTopicTokenMap, exchangeTimeout, livenessInterval, cancellationToken);
        }

        private async IAsyncEnumerable<TResp> ExecuteStreamingBatchedCoreAsync(
            Func<int, int, TReq> batchRequestFactory,
            int batchSize,
            Dictionary<string, string>? additionalTopicTokenMap,
            TimeSpan? exchangeTimeout,
            TimeSpan? livenessInterval,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            // One release per consumed batch asks for the next; stopping closes the request stream. Neither is disposed: the request
            // stream may still be waiting on them after this enumeration has ended.
            SemaphoreSlim nextBatch = new(0);
            CancellationTokenSource stop = new();

            ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange = await InvokeCoreAsync(
                BatchRequests(batchRequestFactory, batchSize, nextBatch, stop.Token),
                additionalTopicTokenMap,
                exchangeTimeout,
                livenessInterval,
                null,
                cancellationToken).ConfigureAwait(false);

            bool completed = false;
            try
            {
                int consumedInBatch = 0;
                await foreach (StreamingExtendedResponse<TResp> response in exchange.Entries.WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    yield return response.Payload;

                    // The caller asked for the next entry, so it has consumed this one.
                    if (++consumedInBatch == batchSize)
                    {
                        consumedInBatch = 0;
                        nextBatch.Release();
                    }
                }

                completed = true;
            }
            finally
            {
                // The response stream ended or the caller stopped: close the request stream with `last`.
                stop.Cancel();
                if (!completed)
                {
                    exchange.CancelInBackground();
                }
            }
        }

        /// <summary>
        /// Unsubscribes from the response topics this invoker subscribed to.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            List<string> filters;
            lock (_lock)
            {
                filters = [.. _subscriptions.Keys];
                _subscriptions.Clear();
            }

            if (filters.Count == 0)
            {
                return;
            }

            MqttClientUnsubscribeOptions unsubscribeOptions = new();
            foreach (string filter in filters)
            {
                unsubscribeOptions.TopicFilters.Add(filter);
            }

            MqttClientUnsubscribeResult unsubAck = await _mqttClient.UnsubscribeAsync(unsubscribeOptions, cancellationToken).ConfigureAwait(false);
            if (!unsubAck.IsUnsubAckSuccessful())
            {
                Trace.TraceError($"Failed to unsubscribe from the response topic(s) of streaming command invoker '{_commandName}'.");
            }
        }

        /// <summary>
        /// Ends every running exchange, unsubscribes from the response topics, and releases this invoker, but not the MQTT client.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        protected virtual async ValueTask DisposeAsyncCore()
        {
            List<ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>> exchanges;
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

            foreach (ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange in exchanges)
            {
                exchange.Dispose();
            }

            try
            {
                using CancellationTokenSource unsubscribeTimeout = new(UnsubscribeOnDisposeTimeout);
                await StopAsync(unsubscribeTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"Streaming command invoker '{_commandName}' could not unsubscribe while disposing: {ex.Message}");
            }
        }

        private AkriMqttException DuplicateCorrelation(Guid correlationId) =>
            new($"Streaming command '{_commandName}' invocation failed due to a duplicate exchange with the same correlation ID.")
            {
                Kind = AkriMqttErrorKind.StateInvalid,
                IsShallow = true,
                IsRemote = false,
                CommandName = _commandName,
                CorrelationId = correlationId,
            };

        // The MQTT client's events are attached with the first invocation rather than in the constructor: a property initializer
        // that throws (such as RequireCompleteStream = false on a complete-delivery command) would otherwise leave them attached to
        // an invoker the caller never receives. They are attached before the response topic is subscribed, so no response is missed.
        private void AttachOnce()
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_isDisposed, this);
                if (_isAttached)
                {
                    return;
                }

                _isAttached = true;
                _mqttClient.ApplicationMessageReceivedAsync += MessageReceivedCallbackAsync;
                if (_mqttClient is IMqttSessionMonitor sessionMonitor)
                {
                    sessionMonitor.SessionLostAsync += SessionLostCallbackAsync;
                }
            }
        }

        // Forgets an exchange once its tombstone is evicted, or when it never got under way.
        private void Forget(ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange)
        {
            lock (_lock)
            {
                if (_exchanges.TryGetValue(exchange.CorrelationId, out ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>? current) && current == exchange)
                {
                    _exchanges.Remove(exchange.CorrelationId);
                }
            }
        }

        private Task MessageReceivedCallbackAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            if (message.CorrelationData == null || !GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? correlationId) || correlationId == null)
            {
                return Task.CompletedTask;
            }

            // The invoker never takes over an exchange, so a message for an unknown correlation is left to other handlers.
            ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>? exchange;
            lock (_lock)
            {
                _exchanges.TryGetValue(correlationId.Value, out exchange);
            }

            if (exchange == null || !string.Equals(message.Topic, exchange.ConsumedTopic, StringComparison.Ordinal))
            {
                return Task.CompletedTask;
            }

            // The invoker cannot resume a response stream after a crash, so it always acknowledges at once.
            args.AutoAcknowledge = true;

            StreamPacketValidationResult validation = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);
            if (validation.IsProtocolViolation)
            {
                exchange.ReceiveViolation(validation.Violation);
            }
            else if (validation.IsValid)
            {
                exchange.Receive(validation.Packet, args);
            }

            return Task.CompletedTask;
        }

        private Task SessionLostCallbackAsync(MqttClientDisconnectedEventArgs args)
        {
            List<ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>>> exchanges;
            lock (_lock)
            {
                // The broker no longer holds the subscriptions; the next exchange subscribes again.
                _subscriptions.Clear();
                exchanges = [.. _exchanges.Values];
            }

            foreach (ExchangeHandle<TReq, TResp, StreamingExtendedResponse<TResp>> exchange in exchanges)
            {
                exchange.Fail(StreamingErrors.SessionLost(args, exchange.CorrelationId, _commandName));
            }

            return Task.CompletedTask;
        }

        private async Task SubscribeAsNeededAsync(string responseTopicFilter, CancellationToken cancellationToken)
        {
            Task? subscription;
            lock (_lock)
            {
                if (!_subscriptions.TryGetValue(responseTopicFilter, out subscription) || subscription.IsFaulted || subscription.IsCanceled)
                {
                    subscription = SubscribeAsync(responseTopicFilter);
                    _subscriptions[responseTopicFilter] = subscription;
                }
            }

            await subscription.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task SubscribeAsync(string responseTopicFilter)
        {
            MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce;
            MqttClientSubscribeResult subAck = await _mqttClient.SubscribeAsync(new MqttClientSubscribeOptions(responseTopicFilter, qos), CancellationToken.None).ConfigureAwait(false);
            subAck.ThrowIfNotSuccessSubAck(qos, _commandName);
            Trace.TraceInformation($"Subscribed to topic filter '{responseTopicFilter}' for streaming command invoker '{_commandName}'");
        }

        private TimeSpan ReifyInterval(TimeSpan value, string argumentName)
        {
            if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, argumentName, value, $"{argumentName} must be positive and finite.");
            }

            double seconds = Math.Ceiling(value.TotalSeconds);
            if (seconds > StreamHeaderCodec.MaxIntervalSeconds)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, argumentName, value, $"{argumentName} cannot be longer than {StreamHeaderCodec.MaxIntervalSeconds} seconds (about 49.7 days).");
            }

            return TimeSpan.FromSeconds(seconds);
        }

        private void ThrowIfInvalidPattern(string pattern, string propertyName, Dictionary<string, string> topicTokenMap)
        {
            PatternValidity patternValidity = MqttTopicProcessor.ValidateTopicPattern(pattern, topicTokenMap, requireReplacement: true, out string errMsg, out string? errToken, out string? errReplacement);
            if (patternValidity != PatternValidity.Valid)
            {
                throw patternValidity switch
                {
                    PatternValidity.MissingReplacement => AkriMqttException.GetArgumentInvalidException(_commandName, errToken!, null, errMsg),
                    PatternValidity.InvalidTransientReplacement => AkriMqttException.GetArgumentInvalidException(_commandName, errToken!, errReplacement, errMsg),
                    PatternValidity.InvalidResidentReplacement => AkriMqttException.GetConfigurationInvalidException(errToken!, errReplacement!, errMsg, commandName: _commandName),
                    _ => AkriMqttException.GetConfigurationInvalidException(propertyName, pattern, errMsg, commandName: _commandName),
                };
            }
        }

        private string GenerateResponseTopicPattern(string clientId, Dictionary<string, string> topicTokenMap)
        {
            if (ResponseTopicPattern != null)
            {
                return ResponseTopicPattern;
            }

            StringBuilder responseTopicPattern = new();
            string? prefix = ResponseTopicPrefix;
            if (string.IsNullOrWhiteSpace(ResponseTopicPrefix) && string.IsNullOrWhiteSpace(ResponseTopicSuffix))
            {
                // ADR 14: the response topic is unique to the invoker when the user provides no prefix, suffix, or pattern.
                prefix = "clients/" + clientId;
            }

            if (prefix != null)
            {
                ThrowIfInvalidPattern(prefix, nameof(ResponseTopicPrefix), topicTokenMap);
                responseTopicPattern.Append(prefix).Append('/');
            }

            responseTopicPattern.Append(RequestTopicPattern);

            if (ResponseTopicSuffix != null)
            {
                ThrowIfInvalidPattern(ResponseTopicSuffix, nameof(ResponseTopicSuffix), topicTokenMap);
                responseTopicPattern.Append('/').Append(ResponseTopicSuffix);
            }

            return responseTopicPattern.ToString();
        }

        private string GetCommandTopic(string pattern, Dictionary<string, string> topicTokenMap)
        {
            StringBuilder commandTopic = new();
            if (TopicNamespace != null)
            {
                if (!MqttTopicProcessor.IsValidReplacement(TopicNamespace))
                {
                    throw AkriMqttException.GetConfigurationInvalidException(nameof(TopicNamespace), TopicNamespace, "MQTT topic namespace is not valid", commandName: _commandName);
                }

                commandTopic.Append(TopicNamespace).Append('/');
            }

            commandTopic.Append(MqttTopicProcessor.ResolveTopic(pattern, topicTokenMap));
            return commandTopic.ToString();
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<TReq>> SingleRequest(TReq request)
        {
            await Task.CompletedTask.ConfigureAwait(false);
            yield return new StreamingExtendedRequest<TReq>(request);
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<TReq>> BatchRequests(
            Func<int, int, TReq> batchRequestFactory,
            int batchSize,
            SemaphoreSlim nextBatch,
            [EnumeratorCancellation] CancellationToken stop)
        {
            for (int batchIndex = 0; ; batchIndex++)
            {
                yield return new StreamingExtendedRequest<TReq>(batchRequestFactory(batchIndex, batchSize));

                // A cancellation already requested wins over a pending release, so no batch is asked for after the stop.
                try
                {
                    await nextBatch.WaitAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    yield break;
                }
            }
        }
    }
}
