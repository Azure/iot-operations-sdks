// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// Invokes a streaming command (ADR 25): sends a stream of requests and receives a stream of responses in one exchange.
    /// </summary>
    public abstract class StreamingCommandInvoker<TReq, TResp> : IAsyncDisposable, IExchangeOwner
        where TReq : class
        where TResp : class
    {
        private readonly object _lock = new();
        private readonly ApplicationContext _applicationContext;
        private readonly IMqttPubSubClient _mqttClient;
        private readonly string _commandName;
        private readonly IPayloadSerializer _serializer;
        private readonly HashSet<string> _subscribedTopics = [];
        private readonly Dictionary<Guid, ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>>> _exchanges = [];
        private readonly bool _requireCompleteStream;
        private int _streamBufferLimit = 1000;
        private bool _attached;
        private bool _disposed;

        /// <summary>
        /// Creates a streaming command invoker.
        /// </summary>
        /// <param name="applicationContext">The application context whose clock stamps every entry this invoker sends.</param>
        /// <param name="mqttClient">The MQTT client to use; if it is an <see cref="IMqttSessionMonitor"/>, losing its session ends every exchange.</param>
        /// <param name="commandName">The command's name.</param>
        /// <param name="serializer">The serializer for requests and responses.</param>
        protected StreamingCommandInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient, string commandName, IPayloadSerializer serializer)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(commandName), string.Empty);
            }

            _applicationContext = applicationContext;
            _mqttClient = mqttClient ?? throw AkriMqttException.GetConfigurationInvalidException(commandName, nameof(mqttClient), string.Empty);
            _commandName = commandName;
            _serializer = serializer ?? throw AkriMqttException.GetConfigurationInvalidException(commandName, nameof(serializer), string.Empty);
            _requireCompleteStream = AttributeRetriever.HasAttribute<CompleteDeliveryAttribute>(this);
            RequestTopicPattern = AttributeRetriever.GetAttribute<CommandTopicAttribute>(this)?.RequestTopic ?? string.Empty;
            TopicTokenMap = new();
        }

        /// <summary>
        /// The topic token replacements this invoker uses by default; a call's additional map takes precedence.
        /// </summary>
        public Dictionary<string, string> TopicTokenMap { get; protected set; }

        /// <summary>
        /// The request topic pattern; by default from the class's <see cref="CommandTopicAttribute"/>.
        /// </summary>
        public string RequestTopicPattern { get; init; }

        /// <summary>
        /// A namespace prepended to the request and response topics.
        /// </summary>
        public string? TopicNamespace { get; set; }

        /// <summary>
        /// The prefix of the response topic, which is {prefix}/{request topic pattern}/{suffix}. Ignored when
        /// <see cref="ResponseTopicPattern"/> is set. Without a prefix or suffix, the prefix is "clients/{MQTT client ID}".
        /// </summary>
        public string? ResponseTopicPrefix { get; set; }

        /// <summary>
        /// The suffix of the response topic. Ignored when <see cref="ResponseTopicPattern"/> is set.
        /// </summary>
        public string? ResponseTopicSuffix { get; set; }

        /// <summary>
        /// The response topic pattern, used instead of a prefix and suffix.
        /// </summary>
        public string? ResponseTopicPattern { get; set; }

        /// <summary>
        /// The most responses held until the caller takes them; one more ends the exchange with <c>Overflow</c>. At least 1.
        /// </summary>
        public int StreamBufferLimit
        {
            get => _streamBufferLimit;
            set => _streamBufferLimit = value >= 1 ? value : throw AkriMqttException.GetConfigurationInvalidException(nameof(StreamBufferLimit), value, "StreamBufferLimit must be at least 1", commandName: _commandName);
        }

        /// <summary>
        /// Strict completeness for the response stream: a lost response, a missing tail before the end, or a changed producer ends
        /// the exchange with <c>Incomplete</c>. Always true, and cannot be set to false, for a command marked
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
        /// Starts a streaming exchange: sends the first request and returns once the broker accepted it, without waiting for the
        /// rest of the request stream.
        /// </summary>
        /// <param name="requests">The request stream; it must contain at least one entry. It ends the request stream when it completes, and fails it when it throws.</param>
        /// <param name="additionalTopicTokenMap">Topic token replacements for this call, taking precedence over <see cref="TopicTokenMap"/>.</param>
        /// <param name="exchangeTimeout">The total time the exchange may take, rounded up to whole seconds; 10 seconds by default, at most 4,294,967 seconds.</param>
        /// <param name="livenessInterval">Enables liveness: each side sends a heartbeat when it has sent nothing for this interval, and the exchange ends if the executor is silent for 3 times it. Rounded up to whole seconds, at most 4,294,967 seconds; off by default.</param>
        /// <param name="correlationId">The exchange's correlation ID; a new one by default.</param>
        /// <param name="cancellationToken">Cancels the call until it returns. Afterwards, cancel the exchange through its handle.</param>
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
            if (cancellationToken.IsCancellationRequested)
            {
                throw StreamingErrors.Canceled(isRemote: false);
            }

            ObjectDisposedException.ThrowIf(_disposed, this);
            if (requests == null)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(requests), null);
            }

            (TimeSpan timeout, TimeSpan? liveness) = Durations(exchangeTimeout, livenessInterval);
            Guid id = correlationId ?? Guid.NewGuid();
            Dictionary<string, string> tokens = new(TopicTokenMap);

            // The response subscription keeps every token the invoker has a default for, so it is never wider than the invoker's
            // own topics, and turns each level of a value only this call supplies into '+', so one subscription serves every such call.
            Dictionary<string, string> subscribedTokens = new(TopicTokenMap);
            foreach (KeyValuePair<string, string> token in additionalTopicTokenMap ?? [])
            {
                tokens[token.Key] = token.Value;
                subscribedTokens[token.Key] = TopicTokenMap.ContainsKey(token.Key)
                    ? token.Value
                    : string.Join('/', Enumerable.Repeat("+", token.Value.Split('/').Length));
            }

            ThrowIfInvalid(RequestTopicPattern, nameof(RequestTopicPattern), tokens);
            string requestTopic = GetTopic(RequestTopicPattern, tokens);
            string responsePattern = GetResponseTopicPattern(tokens);
            string responseTopic = GetTopic(responsePattern, tokens);
            if (string.IsNullOrEmpty(_mqttClient.ClientId))
            {
                throw new InvalidOperationException("No MQTT client ID configured. Connect to the MQTT broker before invoking a command.");
            }

            Attach();
            try
            {
                await SubscribeAsNeededAsync(GetTopic(responsePattern, subscribedTokens), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw StreamingErrors.Canceled(isRemote: false);
            }

            ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>> exchange;
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_exchanges.ContainsKey(id))
                {
                    throw new AkriMqttException($"Command '{_commandName}' invocation failed due to duplicate request with same correlationId")
                    {
                        Kind = AkriMqttErrorKind.StateInvalid,
                        IsShallow = true,
                        IsRemote = false,
                        CommandName = _commandName,
                        CorrelationId = id,
                    };
                }

                exchange = new(this, id, RequireCompleteStream, StreamBufferLimit, timeout, liveness, LivenessMode.Automatic, manualAck: false, requestTopic, responseTopic, CreateEntry);
                _exchanges[id] = exchange;
            }

            IAsyncEnumerator<IStreamEntry<TReq>>? entries = null;
            bool started = false;
            try
            {
                entries = requests.GetAsyncEnumerator(exchange.CancellationToken);

                // The exchange timeout starts only with the first request, so until then only the caller's token can end the wait.
                using (cancellationToken.Register(() => exchange.Abort()))
                {
                    if (!await entries.MoveNextAsync().ConfigureAwait(false))
                    {
                        throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(requests), null, "The request stream must contain at least one entry.");
                    }
                }

                exchange.Start();
                started = true;
                if (!await exchange.SendAsync(entries.Current).WaitAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw exchange.Error!;
                }
            }
            catch (Exception ex)
            {
                // Once started, the first request may have reached the executor, so a cancellation is also sent to it.
                if (started && cancellationToken.IsCancellationRequested)
                {
                    _ = exchange.CancelAsync(cancellationToken: CancellationToken.None);
                }

                // The invocation fails before an exchange is returned, and leaves nothing behind.
                exchange.Abort();
                ((IExchangeOwner)this).Forget(id, exchange);
                try
                {
                    if (entries != null)
                    {
                        await entries.DisposeAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception disposeError)
                {
                    Trace.TraceWarning($"Disposing the request stream of exchange {id} failed: {disposeError}");
                }

                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    throw StreamingErrors.Canceled(isRemote: false);
                }

                if (ex is AkriMqttException)
                {
                    throw;
                }

                throw StreamingErrors.StreamFailed(ex);
            }

            _ = exchange.ProduceAsync(entries);
            return (exchange, exchange);
        }

        /// <summary>
        /// The single-request shortcut: sends one request and returns the response payloads. Strict completeness applies as for
        /// <see cref="InvokeStreamingCommandAsync"/>. Ending the enumeration early cancels the exchange without waiting for the
        /// executor's answer. Arguments are checked when it is called; the exchange starts when the enumeration does.
        /// </summary>
        /// <param name="request">The request.</param>
        /// <param name="additionalTopicTokenMap">Topic token replacements for this call, taking precedence over <see cref="TopicTokenMap"/>.</param>
        /// <param name="exchangeTimeout">The total time the exchange may take, as for <see cref="InvokeStreamingCommandAsync"/>.</param>
        /// <param name="livenessInterval">Enables liveness, as for <see cref="InvokeStreamingCommandAsync"/>.</param>
        /// <param name="cancellationToken">Cancels the exchange and ends the enumeration with a cancellation error.</param>
        /// <returns>The response payloads.</returns>
        public IAsyncEnumerable<TResp> ExecuteStreamingAsync(
            TReq request,
            Dictionary<string, string>? additionalTopicTokenMap = null,
            TimeSpan? exchangeTimeout = default,
            TimeSpan? livenessInterval = default,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (request == null)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(request), null);
            }

            _ = Durations(exchangeTimeout, livenessInterval);
            return ExecuteAsync((_, _) => request, 1, null, additionalTopicTokenMap, exchangeTimeout, livenessInterval, cancellationToken);
        }

        /// <summary>
        /// The batch-pull shortcut: asks for one batch at a time and returns the response payloads, so a slow caller sets the pace
        /// and never overflows. It sends the first batch's request at once, and each next one only after the caller has taken
        /// <paramref name="batchSize"/> responses; the executor answers each with up to that many and ends its response stream after
        /// the final batch, which ends the request stream too. Ending the enumeration early cancels the exchange without waiting
        /// for the executor's answer. Arguments are checked when it is called; the exchange starts when the enumeration does.
        /// </summary>
        /// <param name="batchRequestFactory">Creates the request for a batch from its index, starting at 0, and the batch size.</param>
        /// <param name="batchSize">The most responses per batch; at least 1 and at most <see cref="StreamBufferLimit"/>.</param>
        /// <param name="additionalTopicTokenMap">Topic token replacements for this call, taking precedence over <see cref="TopicTokenMap"/>.</param>
        /// <param name="exchangeTimeout">The total time the exchange may take, as for <see cref="InvokeStreamingCommandAsync"/>.</param>
        /// <param name="livenessInterval">Enables liveness, as for <see cref="InvokeStreamingCommandAsync"/>.</param>
        /// <param name="cancellationToken">Cancels the exchange and ends the enumeration with a cancellation error.</param>
        /// <returns>The response payloads.</returns>
        public IAsyncEnumerable<TResp> ExecuteStreamingBatchedAsync(
            Func<int, int, TReq> batchRequestFactory,
            int batchSize,
            Dictionary<string, string>? additionalTopicTokenMap = null,
            TimeSpan? exchangeTimeout = default,
            TimeSpan? livenessInterval = default,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (batchRequestFactory == null)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(batchRequestFactory), null);
            }

            if (batchSize < 1 || batchSize > StreamBufferLimit)
            {
                throw AkriMqttException.GetArgumentInvalidException(_commandName, nameof(batchSize), batchSize, $"{nameof(batchSize)} must be at least 1 and at most {nameof(StreamBufferLimit)}");
            }

            _ = Durations(exchangeTimeout, livenessInterval);
            return ExecuteAsync(batchRequestFactory, batchSize, Channel.CreateUnbounded<int>(), additionalTopicTokenMap, exchangeTimeout, livenessInterval, cancellationToken);
        }

        /// <summary>
        /// Unsubscribes from the response topics this invoker subscribed to.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            MqttClientUnsubscribeOptions options = new();
            lock (_lock)
            {
                foreach (string topic in _subscribedTopics)
                {
                    options.TopicFilters.Add(topic);
                }

                _subscribedTopics.Clear();
            }

            if (options.TopicFilters.Count > 0)
            {
                MqttClientUnsubscribeResult unsubAck = await _mqttClient.UnsubscribeAsync(options, cancellationToken).ConfigureAwait(false);
                if (!unsubAck.IsUnsubAckSuccessful())
                {
                    Trace.TraceError($"Failed to unsubscribe from the topic(s) for the streaming command invoker of '{_commandName}'.");
                }
            }
        }

        /// <summary>
        /// Disposes this invoker, but not its MQTT client. Exchanges still running end locally as canceled; nothing is sent.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore(false, CancellationToken.None).ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Disposes this invoker, but not its MQTT client. Exchanges still running end locally as canceled; nothing is sent.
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
        /// Disposes this invoker and, if <paramref name="disposing"/> is true, its MQTT client.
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
        /// Disposes this invoker and, if <paramref name="disposing"/> is true, its MQTT client.
        /// </summary>
        /// <param name="disposing">True to dispose the MQTT client too.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        protected virtual async ValueTask DisposeAsyncCore(bool disposing, CancellationToken cancellationToken)
        {
            List<ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>>> running;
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

            foreach (ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>> exchange in running)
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

        private static StreamingExtendedResponse<TResp> CreateEntry(StreamPacket<TResp> packet, Func<CancellationToken, Task>? acknowledge) => new(packet.Payload!, packet.Metadata);

        // The exchange timeout, 10 s by default, and the liveness interval, off by default, each a whole number of seconds.
        private (TimeSpan Timeout, TimeSpan? Liveness) Durations(TimeSpan? exchangeTimeout, TimeSpan? livenessInterval)
        {
            return (
                WholeSeconds(exchangeTimeout ?? StreamHeaderCodec.DefaultExchangeTimeout, nameof(exchangeTimeout)),
                livenessInterval is TimeSpan interval ? WholeSeconds(interval, nameof(livenessInterval)) : null);
        }

        private TimeSpan WholeSeconds(TimeSpan duration, string name)
        {
            // Checked before rounding, which overflows for TimeSpan.MaxValue; the limit is whole seconds, so the result is the same.
            return duration > TimeSpan.Zero && duration <= StreamHeaderCodec.MaxDuration
                ? TimeSpan.FromSeconds(Math.Ceiling(duration.TotalSeconds))
                : throw AkriMqttException.GetArgumentInvalidException(_commandName, name, duration, $"{name} must be positive and at most {StreamHeaderCodec.MaxDuration.TotalSeconds} seconds");
        }

        // Both shortcuts: batches is null for a single request.
        private async IAsyncEnumerable<TResp> ExecuteAsync(
            Func<int, int, TReq> batchRequestFactory,
            int batchSize,
            Channel<int>? batches,
            Dictionary<string, string>? additionalTopicTokenMap,
            TimeSpan? exchangeTimeout,
            TimeSpan? livenessInterval,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var (responses, exchange) = await InvokeStreamingCommandAsync(
                Batches(batchRequestFactory, batchSize, batches?.Reader, CancellationToken.None), additionalTopicTokenMap, exchangeTimeout, livenessInterval, cancellationToken: cancellationToken).ConfigureAwait(false);
            bool finished = false;
            try
            {
                IAsyncEnumerator<StreamingExtendedResponse<TResp>> entries = responses.Entries.GetAsyncEnumerator(cancellationToken);
                await using ConfiguredAsyncDisposable disposeEntries = entries.ConfigureAwait(false);
                for (int taken = 1; await NextAsync(entries, cancellationToken).ConfigureAwait(false); taken++)
                {
                    yield return entries.Current.Payload;

                    // The caller has taken the response, so a full batch asks for the next one.
                    if (taken % batchSize == 0)
                    {
                        batches?.Writer.TryWrite(taken / batchSize);
                    }
                }

                finished = true;
            }
            finally
            {
                if (!finished)
                {
                    // CancelAsync without a token never throws, so the task is left alone.
                    _ = exchange.CancelAsync(cancellationToken: CancellationToken.None);
                }

                batches?.Writer.TryComplete();
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<TReq>> Batches(
            Func<int, int, TReq> batchRequestFactory,
            int batchSize,
            ChannelReader<int>? batches,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new(batchRequestFactory(0, batchSize));
            if (batches != null)
            {
                await foreach (int batch in batches.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return new(batchRequestFactory(batch, batchSize));
                }
            }
        }

        // Ends the shortcut's enumeration with a cancellation error, rather than a bare OperationCanceledException, when its caller cancels.
        private static async Task<bool> NextAsync(IAsyncEnumerator<StreamingExtendedResponse<TResp>> entries, CancellationToken cancellationToken)
        {
            try
            {
                return await entries.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw StreamingErrors.Canceled(isRemote: false);
            }
        }

        private Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
        {
            MqttApplicationMessage message = args.ApplicationMessage;
            if (StreamHeaderCodec.Property(message, AkriSystemProperties.Stream) == null
                || message.CorrelationData == null
                || !GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? correlationId))
            {
                return Task.CompletedTask;
            }

            ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>>? exchange;
            lock (_lock)
            {
                // An invoker never takes over an exchange: a message for no exchange of its own is acknowledged and discarded. Its own
                // requests reach it too when an executor shares its client.
                if (!_exchanges.TryGetValue(correlationId!.Value, out exchange) || message.Topic != exchange.ResponseTopic)
                {
                    return Task.CompletedTask;
                }
            }

            exchange.OnMessage(StreamHeaderCodec.Decode<TResp>(message, fromInvoker: false, _serializer)!, args);
            return Task.CompletedTask;
        }

        private Task OnSessionLostAsync(MqttClientDisconnectedEventArgs args)
        {
            AkriMqttException error = StreamingErrors.SessionLost(args);
            List<ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>>> running;
            lock (_lock)
            {
                running = [.. _exchanges.Values];
            }

            foreach (ExchangeHandle<TResp, TReq, StreamingExtendedResponse<TResp>> exchange in running)
            {
                exchange.End(error);
            }

            return Task.CompletedTask;
        }

        private void Attach()
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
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

        private async Task SubscribeAsNeededAsync(string topicFilter, CancellationToken cancellationToken)
        {
            lock (_lock)
            {
                if (_subscribedTopics.Contains(topicFilter))
                {
                    return;
                }
            }

            if (_mqttClient.ProtocolVersion != MqttProtocolVersion.V500)
            {
                throw AkriMqttException.GetConfigurationInvalidException("MQTTClient.ProtocolVersion", _mqttClient.ProtocolVersion, "The provided MQTT client is not configured for MQTT version 5", commandName: _commandName);
            }

            MqttClientSubscribeResult subAck = await _mqttClient.SubscribeAsync(new MqttClientSubscribeOptions(topicFilter, MqttQualityOfServiceLevel.AtLeastOnce), cancellationToken).ConfigureAwait(false);
            subAck.ThrowIfNotSuccessSubAck(MqttQualityOfServiceLevel.AtLeastOnce, _commandName);
            lock (_lock)
            {
                _subscribedTopics.Add(topicFilter);
            }
        }

        private string GetResponseTopicPattern(Dictionary<string, string> tokens)
        {
            if (ResponseTopicPattern != null)
            {
                return ResponseTopicPattern;
            }

            // ADR 14: without a prefix or suffix, the response topic is under the invoker's own client ID.
            string? prefix = string.IsNullOrWhiteSpace(ResponseTopicPrefix) && string.IsNullOrWhiteSpace(ResponseTopicSuffix) ? "clients/" + _mqttClient.ClientId : ResponseTopicPrefix;
            StringBuilder pattern = new();
            if (prefix != null)
            {
                ThrowIfInvalid(prefix, nameof(ResponseTopicPrefix), tokens);
                pattern.Append(prefix).Append('/');
            }

            pattern.Append(RequestTopicPattern);
            if (ResponseTopicSuffix != null)
            {
                ThrowIfInvalid(ResponseTopicSuffix, nameof(ResponseTopicSuffix), tokens);
                pattern.Append('/').Append(ResponseTopicSuffix);
            }

            return pattern.ToString();
        }

        private string GetTopic(string pattern, Dictionary<string, string> tokens)
        {
            if (TopicNamespace != null && !MqttTopicProcessor.IsValidReplacement(TopicNamespace))
            {
                throw AkriMqttException.GetConfigurationInvalidException(nameof(TopicNamespace), TopicNamespace, "MQTT topic namespace is not valid", commandName: _commandName);
            }

            string topic = MqttTopicProcessor.ResolveTopic(pattern, tokens);
            return TopicNamespace != null ? $"{TopicNamespace}/{topic}" : topic;
        }

        private void ThrowIfInvalid(string pattern, string name, Dictionary<string, string> tokens)
        {
            PatternValidity validity = MqttTopicProcessor.ValidateTopicPattern(pattern, tokens, requireReplacement: true, out string errMsg, out string? errToken, out string? errReplacement);
            if (validity != PatternValidity.Valid)
            {
                throw validity switch
                {
                    PatternValidity.MissingReplacement => AkriMqttException.GetArgumentInvalidException(_commandName, errToken!, null, errMsg),
                    PatternValidity.InvalidTransientReplacement => AkriMqttException.GetArgumentInvalidException(_commandName, errToken!, errReplacement, errMsg),
                    PatternValidity.InvalidResidentReplacement => AkriMqttException.GetConfigurationInvalidException(errToken!, errReplacement!, errMsg, commandName: _commandName),
                    _ => AkriMqttException.GetConfigurationInvalidException(name, pattern, errMsg, commandName: _commandName),
                };
            }
        }
    }
}
