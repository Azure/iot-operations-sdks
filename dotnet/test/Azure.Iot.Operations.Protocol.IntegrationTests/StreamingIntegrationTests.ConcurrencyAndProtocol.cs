// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Mqtt;
using Azure.Iot.Operations.Mqtt.Session;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;
using Azure.Iot.Operations.Protocol.Streaming;
using TestEnvoys;

namespace Azure.Iot.Operations.Protocol.IntegrationTests
{
    // Live-broker coverage of ADR 25 concurrency, peer-unreachable, session-loss, and wire-level protocol-violation behavior.
    // Every test uses a fresh {testId} topic token so it never collides with other tests sharing the broker.
    public partial class StreamingIntegrationTests
    {
        // The wire names of the ADR 25 user properties; the SDK's own constants for most of them are internal.
        private const string CpProtocolVersionProperty = "__protVer";
        private const string CpStreamProperty = "__stream";
        private const string CpStatusProperty = "__stat";
        private const string CpSupportedMajorVersionsProperty = "__supProtMajVer";
        private const string CpPartitionProperty = "$partition";

        private static readonly TimeSpan CpQuietPeriod = TimeSpan.FromSeconds(1);

        [CommandTopic("rpc/streaming/it/nms/{testId}")]
        internal sealed class NoSubscriberStreamingInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "noSubscriber", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/nms/{testId}")]
        internal sealed class NoSubscriberStreamingExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "noSubscriber", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/conc/{testId}/{tenant}/{device}")]
        internal sealed class ConcurrencyStreamingInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "concurrency", new Utf8JsonSerializer());

        // {testId} keeps the shared subscription filter unique per run, so parallel runs on one broker never share a group.
        [ServiceGroupId("conc-grp")]
        [CommandTopic("rpc/streaming/it/conc/{testId}/{tenant}/{device}")]
        internal sealed class ConcurrencyStreamingExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "concurrency", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/sl/{testId}")]
        internal sealed class SessionLostStreamingInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "sessionLost", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/sl/{testId}")]
        internal sealed class SessionLostStreamingExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "sessionLost", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/viol/{testId}")]
        internal sealed class ViolationStreamingExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "violation", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/coexist/{testId}")]
        internal sealed class CoexistUnaryInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : CommandInvoker<string, string>(applicationContext, mqttClient, "coexistUnary", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/coexist/{testId}")]
        internal sealed class CoexistUnaryExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : CommandExecutor<string, string>(applicationContext, mqttClient, "coexistUnary", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/coexist/{testId}")]
        internal sealed class CoexistStreamingInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "coexistStreaming", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/coexist/{testId}")]
        internal sealed class CoexistStreamingExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "coexistStreaming", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/levels/{site}")]
        internal sealed class MultiLevelStreamingInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "multiLevel", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/levels/{site}")]
        internal sealed class MultiLevelStreamingExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "multiLevel", new Utf8JsonSerializer());

        private sealed record CpPlan(int Ordinal, string Tenant, string Device, int RequestCount, int ResponseCount)
        {
            public string Key => $"{Tenant}/{Device}";
        }

        private sealed record CpExchangeResult(
            CpPlan Plan,
            ExchangeMetadata Metadata,
            List<StreamEntry<string>> Responses);

        // ---------------------------------------------------------------------------------------------------------------------
        // 1. `no matching subscribers` (PUBACK reason code 16) on the first request, a later request, and the response topic
        // ---------------------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("FirstRequest")]
        [InlineData("LaterRequest")]
        [InlineData("ResponseTopic")]
        public async Task NoMatchingSubscribers_FirstRequestLaterRequestAndResponseTopic(string scenario)
        {
            string testId = Guid.NewGuid().ToString("N");
            switch (scenario)
            {
                case "FirstRequest":
                    await NoMatchingSubscribersOnFirstRequestAsync(testId);
                    break;
                case "LaterRequest":
                    await NoMatchingSubscribersOnLaterRequestAsync(testId);
                    break;
                case "ResponseTopic":
                    await NoMatchingSubscribersOnResponseTopicAsync(testId);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }
        }

        // The broker drops a message that has no subscriber: a client that subscribes afterwards never receives it. ADR 25 relies on
        // this (see "No matching subscribers broker assumption"), and MQTT 5 does not require it.
        [Fact]
        public async Task NoMatchingSubscribers_LateSubscriberDoesNotReceiveTheMessage()
        {
            string topic = $"it/late/{Guid.NewGuid():N}";
            await using OrderedAckMqttClient publisher = await ClientFactory.CreateClientAsyncFromEnvAsync(string.Empty);
            await using OrderedAckMqttClient subscriber = await ClientFactory.CreateClientAsyncFromEnvAsync(string.Empty);
            ConcurrentQueue<string> received = new();
            TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
            subscriber.ApplicationMessageReceivedAsync += args =>
            {
                string payload = Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray());
                received.Enqueue(payload);
                if (payload == "second")
                {
                    second.TrySetResult();
                }

                return Task.CompletedTask;
            };

            MqttApplicationMessage Message(string payload) => new(topic, MqttQualityOfServiceLevel.AtLeastOnce)
            {
                Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload)),
                MessageExpiryInterval = 60,
            };

            Assert.Equal(MqttClientPublishReasonCode.NoMatchingSubscribers, (await publisher.PublishAsync(Message("first"))).ReasonCode);
            await subscriber.SubscribeAsync(new MqttClientSubscribeOptions(topic, MqttQualityOfServiceLevel.AtLeastOnce));
            await Task.Delay(CpQuietPeriod);
            await publisher.PublishAsync(Message("second"));

            await second.Task.WaitAsync(Wait);
            Assert.Equal(["second"], received);
        }

        private static async Task NoMatchingSubscribersOnFirstRequestAsync(string testId)
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using NoSubscriberStreamingInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            // No executor is subscribed: the broker answers the first request with reason code 16, and the invocation fails
            // before an exchange is returned.
            NoAvailableStreamingExecutorException noExecutor = await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(
                () => invoker.InvokeStreamingCommandAsync(CpRequests("first", 1)).WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.MqttError, noExecutor.Kind);
            Assert.False(noExecutor.IsRemote);

            // The failed invocation left no state behind: once an executor subscribes, the same topic works.
            await using NoSubscriberStreamingExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _) => CpEcho(requests, "echo:"),
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(CpRequests("control", 1));
            List<StreamEntry<string>> received = await ReadAllAsync(responses);
            await exchange.Completion.WaitAsync(Wait);
            Assert.Equal(["echo:control:req0"], received.Select(r => r.Payload));
        }

        private static async Task NoMatchingSubscribersOnLaterRequestAsync(string testId)
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            TaskCompletionSource executorStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            NoSubscriberStreamingExecutor? executorRef = null;

            await using NoSubscriberStreamingExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return CpStopAfterFirstRequest(requests, () => executorRef!.StopAsync(), executorStopped, exchange.CancellationToken);
                },
            };
            executorRef = executor;
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            await using NoSubscriberStreamingInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            // request[1] is produced only once the executor received request[0] and unsubscribed from the command topic.
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
                CpRequestsAfterGate("later", executorStopped.Task),
                exchangeTimeout: TimeSpan.FromSeconds(30));

            await executorStopped.Task.WaitAsync(Wait);

            NoAvailableStreamingExecutorException noExecutor = await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(
                () => exchange.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.MqttError, noExecutor.Kind);
            Assert.False(noExecutor.IsRemote);
            Assert.False(exchange.Completion.IsCanceled);
            await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(() => ReadAllAsync(responses));

            // Nothing was sent to the executor: its exchange is still running.
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await Task.Delay(CpQuietPeriod);
            Assert.False(executorSide.Completion.IsCompleted);
        }

        private static async Task NoMatchingSubscribersOnResponseTopicAsync(string testId)
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using OrderedAckMqttClient probeClient = await ClientFactory.CreateClientAsyncFromEnvAsync(string.Empty);

            TaskCompletionSource invokerGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using NoSubscriberStreamingExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (_, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return CpRespondThenRespondAfterGate(invokerGone.Task, exchange.CancellationToken);
                },
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            await using NoSubscriberStreamingInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            string responseTopic = $"clients/{invokerMqttClient.ClientId}/rpc/streaming/it/nms/{testId}";

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStuckStringRequestStream(), exchangeTimeout: TimeSpan.FromSeconds(60));
            await using IAsyncEnumerator<StreamEntry<string>> entries = responses.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.Equal("response 0", entries.Current.Payload);

            // The invoker unsubscribes from its response topic and closes its session. The session client's DISCONNECT keeps
            // the broker session (its expiry interval is not reset on the wire), so the unsubscribe is what removes the
            // subscription at the broker.
            await invoker.StopAsync();
            await invokerMqttClient.DisconnectAsync();
            AkriMqttException sessionLost = await Assert.ThrowsAsync<AkriMqttException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.MqttError, sessionLost.Kind);
            Assert.False(sessionLost.IsRemote);

            await CpWaitForNoSubscribersAsync(probeClient, responseTopic);
            invokerGone.TrySetResult();

            // response[1] is answered with reason code 16: the executor ends its exchange with NoAvailableStreamingInvoker.
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            NoAvailableStreamingInvokerException noInvoker = await Assert.ThrowsAsync<NoAvailableStreamingInvokerException>(
                () => executorSide.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.MqttError, noInvoker.Kind);
            Assert.False(noInvoker.IsRemote);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 2. Concurrent exchanges on one invoker and one executor, routed by topic tokens
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task ConcurrentExchanges_SharedInvokerAndExecutorWithTopicTokensAndMetadata()
        {
            const int exchangeCount = 8;
            string testId = Guid.NewGuid().ToString("N");

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            List<CpPlan> plans = Enumerable.Range(0, exchangeCount)
                .Select(i => new CpPlan(i, $"tenant{i % 3}-{testId}", $"device{i}", RequestCount: 1 + (i % 4), ResponseCount: i % 6))
                .ToList();
            Dictionary<string, CpPlan> plansByKey = plans.ToDictionary(p => p.Key);

            ConcurrentDictionary<Guid, ExchangeMetadata> executorMetadata = new();
            ConcurrentDictionary<Guid, List<StreamEntry<string>>> executorRequests = new();

            await using ConcurrencyStreamingExecutor executor = new(new(), executorMqttClient)
            {
                TopicNamespace = "aio/edge",
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    ExchangeMetadata metadata = exchange.Metadata;
                    executorMetadata[metadata.CorrelationId] = metadata;
                    CpPlan plan = plansByKey[$"{metadata.TopicTokens["tenant"]}/{metadata.TopicTokens["device"]}"];
                    List<StreamEntry<string>> received = executorRequests.GetOrAdd(metadata.CorrelationId, _ => new());
                    return CpInterleavedResponses(requests, received, plan.Key, plan.ResponseCount, exchange.CancellationToken);
                },
            };

            executor.TopicTokenMap["testId"] = testId;

            Assert.Equal("conc-grp", executor.ServiceGroupId);
            await executor.StartAsync();

            await using ConcurrencyStreamingInvoker invoker = new(new(), invokerMqttClient)
            {
                TopicNamespace = "aio/edge",
            };
            invoker.TopicTokenMap["testId"] = testId;

            TaskCompletionSource go = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<Task<CpExchangeResult>> runs = plans.Select(plan => Task.Run(async () =>
            {
                await go.Task;
                var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
                    CpPlannedRequests(plan),
                    new Dictionary<string, string> { ["tenant"] = plan.Tenant, ["device"] = plan.Device },
                    exchangeTimeout: TimeSpan.FromSeconds(30));

                List<StreamEntry<string>> received = await ReadAllAsync(responses);
                await exchange.Completion.WaitAsync(Wait);
                return new CpExchangeResult(plan, exchange.Metadata, received);
            })).ToList();

            go.TrySetResult();
            CpExchangeResult[] results = await Task.WhenAll(runs).WaitAsync(Wait);

            Assert.Equal(exchangeCount, executorMetadata.Count);
            foreach (CpExchangeResult result in results)
            {
                CpPlan plan = result.Plan;

                // The executor saw exactly this exchange's requests, in order, with their per-message user data.
                Guid correlationId = result.Metadata.CorrelationId;
                Assert.True(executorMetadata.TryGetValue(correlationId, out ExchangeMetadata? received), $"No exchange for {plan.Key}");
                foreach (ExchangeMetadata metadata in new[] { result.Metadata, received })
                {
                    Assert.Equal(correlationId, metadata.CorrelationId);
                    Assert.Equal(invokerMqttClient.ClientId, metadata.InvokerClientId);
                    Assert.Equal(invokerMqttClient.ClientId, metadata.Partition);
                    Assert.Equal(plan.Tenant, metadata.TopicTokens["tenant"]);
                    Assert.Equal(plan.Device, metadata.TopicTokens["device"]);
                }


                List<StreamEntry<string>> requests = executorRequests[correlationId];
                Assert.Equal(plan.RequestCount, requests.Count);
                for (int j = 0; j < requests.Count; j++)
                {
                    Assert.Equal($"{plan.Key}:req{j}", requests[j].Payload);
                    Assert.Equal((uint)j, requests[j].Metadata.Index);
                    Assert.Equal(plan.Key, requests[j].Metadata.UserData["exchange"]);
                    Assert.Equal(j.ToString(), requests[j].Metadata.UserData["req"]);
                    Assert.Equal(Utf8JsonSerializer.ContentType, requests[j].Metadata.ContentType);
                    Assert.Equal(Utf8JsonSerializer.PayloadFormatIndicator, requests[j].Metadata.PayloadFormatIndicator);
                }

                CpAssertStrictlyIncreasing(requests.Select(r => r.Metadata.Timestamp));

                // The invoker received exactly this exchange's responses.
                Assert.Equal(plan.ResponseCount, result.Responses.Count);
                for (int j = 0; j < result.Responses.Count; j++)
                {
                    StreamEntry<string> response = result.Responses[j];
                    Assert.Equal($"{plan.Key}:resp{j}", response.Payload);
                    Assert.Equal((uint)j, response.Metadata.Index);
                    Assert.Equal(plan.Key, response.Metadata.UserData["exchange"]);
                    Assert.Equal(j.ToString(), response.Metadata.UserData["resp"]);
                    Assert.Equal(Utf8JsonSerializer.ContentType, response.Metadata.ContentType);
                    Assert.Equal(Utf8JsonSerializer.PayloadFormatIndicator, response.Metadata.PayloadFormatIndicator);
                }

                CpAssertStrictlyIncreasing(result.Responses.Select(r => r.Metadata.Timestamp));
            }
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 3. Session loss ends the local exchange with MqttError and sends nothing to the peer
        // ---------------------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SessionLost_TerminatesActiveExchangeLocallyWithoutWireStatus(bool disconnectInvoker)
        {
            string testId = Guid.NewGuid().ToString("N");
            string commandTopic = $"rpc/streaming/it/sl/{testId}";

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            // A sniffer on both topics of the exchange records every status message either side publishes.
            await using OrderedAckMqttClient sniffer = await ClientFactory.CreateClientAsyncFromEnvAsync(string.Empty);
            ConcurrentQueue<string> statuses = new();
            sniffer.ApplicationMessageReceivedAsync += args =>
            {
                string? stream = CpGetUserProperty(args.ApplicationMessage, CpStreamProperty);
                if (stream != null && stream.StartsWith("s:", StringComparison.Ordinal))
                {
                    statuses.Enqueue($"{args.ApplicationMessage.Topic} {stream} {CpGetUserProperty(args.ApplicationMessage, CpStatusProperty)}");
                }

                return Task.CompletedTask;
            };
            await sniffer.SubscribeAsync(new MqttClientSubscribeOptions(commandTopic, MqttQualityOfServiceLevel.AtLeastOnce));
            await sniffer.SubscribeAsync(new MqttClientSubscribeOptions($"clients/+/{commandTopic}", MqttQualityOfServiceLevel.AtLeastOnce));

            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using SessionLostStreamingExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (_, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return CpOneResponseThenWait(exchange.CancellationToken);
                },
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            await using SessionLostStreamingInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStuckStringRequestStream(), exchangeTimeout: TimeSpan.FromSeconds(60));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);

            await using IAsyncEnumerator<StreamEntry<string>> entries = responses.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.Equal("response 0", entries.Current.Payload);

            IExchangeHandle localSide = disconnectInvoker ? exchange : executorSide;
            IExchangeHandle remoteSide = disconnectInvoker ? executorSide : exchange;
            MqttSessionClient disconnectedClient = disconnectInvoker ? invokerMqttClient : executorMqttClient;

            await disconnectedClient.DisconnectAsync();

            AkriMqttException sessionLost = await Assert.ThrowsAsync<AkriMqttException>(() => localSide.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.MqttError, sessionLost.Kind);
            Assert.False(sessionLost.IsRemote);
            Assert.Contains("session", sessionLost.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(localSide.CancellationToken.IsCancellationRequested);
            Assert.False(localSide.Completion.IsCanceled);

            if (disconnectInvoker)
            {
                // The invoker's consumed stream ends with the same local error.
                AkriMqttException streamError = await Assert.ThrowsAsync<AkriMqttException>(async () => await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
                Assert.Equal(AkriMqttErrorKind.MqttError, streamError.Kind);
                Assert.False(streamError.IsRemote);
            }

            // Nothing went on the wire: the peer's exchange is still running and no status was published.
            await Task.Delay(CpQuietPeriod);
            Assert.False(remoteSide.Completion.IsCompleted);
            Assert.Empty(statuses);
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 4. Protocol violations sent by a raw MQTT client to a live executor
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task ProtocolViolations_LiveBroker400And415And505AndPostLastData()
        {
            string testId = Guid.NewGuid().ToString("N");
            string commandTopic = $"rpc/streaming/it/viol/{testId}";
            string rawResponseTopic = $"it/raw/{testId}/responses";
            Guid producerId = Guid.NewGuid();
            string first = $"c:0:first:{producerId}:30";
            Guid postLast = Guid.NewGuid();

            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using OrderedAckMqttClient rawClient = await ClientFactory.CreateClientAsyncFromEnvAsync(string.Empty);
            string partition = rawClient.ClientId!;

            ConcurrentDictionary<Guid, TaskCompletionSource<MqttApplicationMessage>> statusByCorrelation = new();
            TaskCompletionSource<MqttApplicationMessage> StatusFor(Guid correlationId) =>
                statusByCorrelation.GetOrAdd(correlationId, _ => new TaskCompletionSource<MqttApplicationMessage>(TaskCreationOptions.RunContinuationsAsynchronously));

            rawClient.ApplicationMessageReceivedAsync += args =>
            {
                MqttApplicationMessage message = args.ApplicationMessage;
                string? stream = CpGetUserProperty(message, CpStreamProperty);
                if (message.CorrelationData is { Length: 16 } correlation && stream != null && stream.StartsWith("s:", StringComparison.Ordinal))
                {
                    StatusFor(new Guid(correlation)).TrySetResult(message);
                }

                return Task.CompletedTask;
            };
            await rawClient.SubscribeAsync(new MqttClientSubscribeOptions(rawResponseTopic, MqttQualityOfServiceLevel.AtLeastOnce));

            ConcurrentQueue<Guid> handlerInvocations = new();
            TaskCompletionSource requestStreamClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IExchangeHandle> postLastExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using ViolationStreamingExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    handlerInvocations.Enqueue(exchange.Metadata.CorrelationId);
                    if (exchange.Metadata.CorrelationId == postLast)
                    {
                        postLastExchange.TrySetResult(exchange);
                    }

                    return CpDrainThenWait(requests, requestStreamClosed, exchange.CancellationToken);
                },
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            async Task<MqttApplicationMessage> SendAndAwaitStatusAsync(MqttApplicationMessage request, Guid correlationId)
            {
                TaskCompletionSource<MqttApplicationMessage> status = StatusFor(correlationId);
                await rawClient.PublishAsync(request);
                return await status.Task.WaitAsync(Wait);
            }

            // Missing __protVer: 505, answered without invoking the handler.
            Guid missingVersion = Guid.NewGuid();
            MqttApplicationMessage reply = await SendAndAwaitStatusAsync(
                CpRawRequest(commandTopic, rawResponseTopic, missingVersion, partition, first, protocolVersion: null),
                missingVersion);
            CpAssertStatus(reply, "s:0", "505");
            Assert.Equal("1", CpGetUserProperty(reply, CpSupportedMajorVersionsProperty));

            // An unsupported major version: 505.
            Guid unsupportedVersion = Guid.NewGuid();
            reply = await SendAndAwaitStatusAsync(
                CpRawRequest(commandTopic, rawResponseTopic, unsupportedVersion, partition, first, protocolVersion: "2.0"),
                unsupportedVersion);
            CpAssertStatus(reply, "s:0", "505");
            Assert.Equal("1", CpGetUserProperty(reply, CpSupportedMajorVersionsProperty));

            // Published at QoS 0: 400.
            Guid qos0 = Guid.NewGuid();
            reply = await SendAndAwaitStatusAsync(
                CpRawRequest(commandTopic, rawResponseTopic, qos0, partition, first, qos: MqttQualityOfServiceLevel.AtMostOnce),
                qos0);
            CpAssertStatus(reply, "s:0", "400");

            // An entry with an unsupported content type: 415.
            Guid unsupportedMedia = Guid.NewGuid();
            await rawClient.PublishAsync(CpRawRequest(commandTopic, rawResponseTopic, unsupportedMedia, partition, first));
            reply = await SendAndAwaitStatusAsync(
                CpRawRequest(commandTopic, rawResponseTopic, unsupportedMedia, partition, $"d:0:{producerId}", jsonPayload: "\"hello\"", contentType: "application/x-unknown"),
                unsupportedMedia);
            CpAssertStatus(reply, "s:0", "415");

            // A valid exchange whose request stream closes with `last`, followed by new data: a sequencing break (400 at index 1).
            TaskCompletionSource<MqttApplicationMessage> postLastStatus = StatusFor(postLast);
            await rawClient.PublishAsync(CpRawRequest(commandTopic, rawResponseTopic, postLast, partition, first));
            await rawClient.PublishAsync(CpRawRequest(commandTopic, rawResponseTopic, postLast, partition, $"d:0:{producerId}", jsonPayload: "\"first\"", contentType: Utf8JsonSerializer.ContentType));
            await rawClient.PublishAsync(CpRawRequest(commandTopic, rawResponseTopic, postLast, partition, $"c:1:last:{producerId}"));
            await requestStreamClosed.Task.WaitAsync(Wait);
            Assert.False(postLastStatus.Task.IsCompleted);

            await rawClient.PublishAsync(CpRawRequest(commandTopic, rawResponseTopic, postLast, partition, $"d:1:{producerId}", jsonPayload: "\"after last\"", contentType: Utf8JsonSerializer.ContentType));
            reply = await postLastStatus.Task.WaitAsync(Wait);
            CpAssertStatus(reply, "s:1", "400");

            IExchangeHandle executorSide = await postLastExchange.Task.WaitAsync(Wait);
            AkriMqttException violation = await Assert.ThrowsAnyAsync<AkriMqttException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.False(violation.IsRemote);
            Assert.NotEqual(AkriMqttErrorKind.Cancellation, violation.Kind);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);

            // Only the exchanges that began with a valid first reached the handler.
            Assert.Equal(new[] { unsupportedMedia, postLast }, handlerInvocations.ToList());
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 5. Unary and streaming commands sharing the same clients and the same command topic
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task UnaryAndStreamingCoexistence_SameClientsAndTopicOverLiveBroker()
        {
            const int unaryCalls = 6;
            const int streamingExchanges = 4;
            const int requestsPerExchange = 3;
            string testId = Guid.NewGuid().ToString("N");

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            ConcurrentQueue<string> unarySeen = new();
            ConcurrentQueue<string> streamingSeen = new();

            await using CoexistUnaryExecutor unaryExecutor = new(new(), executorMqttClient)
            {
                OnCommandReceived = (request, _) =>
                {
                    unarySeen.Enqueue(request.Request);
                    return Task.FromResult(new ExtendedResponse<string> { Response = $"unary:{request.Request}" });
                },
            };
            unaryExecutor.TopicTokenMap["testId"] = testId;

            await using CoexistStreamingExecutor streamingExecutor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _) => CpEcho(requests, "stream:", streamingSeen),
            };
            streamingExecutor.TopicTokenMap["testId"] = testId;

            await unaryExecutor.StartAsync();
            await streamingExecutor.StartAsync();

            await using CoexistUnaryInvoker unaryInvoker = new(new(), invokerMqttClient);
            unaryInvoker.TopicTokenMap["testId"] = testId;

            await using CoexistStreamingInvoker streamingInvoker = new(new(), invokerMqttClient);
            streamingInvoker.TopicTokenMap["testId"] = testId;

            TaskCompletionSource go = new(TaskCreationOptions.RunContinuationsAsynchronously);

            List<Task<string>> unaryRuns = Enumerable.Range(0, unaryCalls).Select(i => Task.Run(async () =>
            {
                await go.Task;
                ExtendedResponse<string> response = await unaryInvoker.InvokeCommandAsync($"u{i}", commandTimeout: TimeSpan.FromSeconds(30));
                return response.Response;
            })).ToList();

            List<Task<List<string>>> streamingRuns = Enumerable.Range(0, streamingExchanges).Select(i => Task.Run(async () =>
            {
                await go.Task;
                var (responses, exchange) = await streamingInvoker.InvokeStreamingCommandAsync(CpRequests($"s{i}", requestsPerExchange), exchangeTimeout: TimeSpan.FromSeconds(30));
                List<StreamEntry<string>> received = await ReadAllAsync(responses);
                await exchange.Completion.WaitAsync(Wait);
                return received.Select(r => r.Payload).ToList();
            })).ToList();

            go.TrySetResult();
            string[] unaryResults = await Task.WhenAll(unaryRuns).WaitAsync(Wait);
            List<string>[] streamingResults = await Task.WhenAll(streamingRuns).WaitAsync(Wait);

            Assert.Equal(Enumerable.Range(0, unaryCalls).Select(i => $"unary:u{i}"), unaryResults);
            for (int i = 0; i < streamingExchanges; i++)
            {
                Assert.Equal(Enumerable.Range(0, requestsPerExchange).Select(j => $"stream:s{i}:req{j}"), streamingResults[i]);
            }

            // Each executor saw only its own pattern's traffic, exactly once.
            Assert.Equal(
                Enumerable.Range(0, unaryCalls).Select(i => $"u{i}").OrderBy(s => s, StringComparer.Ordinal),
                unarySeen.OrderBy(s => s, StringComparer.Ordinal));
            Assert.Equal(
                Enumerable.Range(0, streamingExchanges).SelectMany(i => Enumerable.Range(0, requestsPerExchange).Select(j => $"s{i}:req{j}")).OrderBy(s => s, StringComparer.Ordinal),
                streamingSeen.OrderBy(s => s, StringComparer.Ordinal));
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 6. Concurrent exchanges whose call-only token values span two levels share the invoker's "+/+" response subscription
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task MultiLevelTopicTokens_ConcurrentExchangesShareOneWildcardSubscription()
        {
            string testId = Guid.NewGuid().ToString("N");
            string west = $"west-{testId}/building22";
            string east = $"east-{testId}/building7";

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient westMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient eastMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            // Each executor subscribes to its concrete site, since a '+' in its filter would match one level only.
            await using MultiLevelStreamingExecutor westExecutor = new(new(), westMqttClient) { OnStreamingCommandReceived = (requests, _) => CpEcho(requests, "west:") };
            westExecutor.TopicTokenMap["site"] = west;
            await using MultiLevelStreamingExecutor eastExecutor = new(new(), eastMqttClient) { OnStreamingCommandReceived = (requests, _) => CpEcho(requests, "east:") };
            eastExecutor.TopicTokenMap["site"] = east;
            await westExecutor.StartAsync();
            await eastExecutor.StartAsync();

            // No default for {site}: it comes only from the calls, so both exchanges' responses match the invoker's one "+/+" subscription.
            await using MultiLevelStreamingInvoker invoker = new(new(), invokerMqttClient);

            async Task<List<string>> RunAsync(string site, string prefix)
            {
                var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(CpRequests(prefix, 3), new Dictionary<string, string> { ["site"] = site }, exchangeTimeout: TimeSpan.FromSeconds(30));
                List<StreamEntry<string>> received = await ReadAllAsync(responses);
                await exchange.Completion.WaitAsync(Wait);
                return received.Select(r => r.Payload).ToList();
            }

            List<string>[] results = await Task.WhenAll(RunAsync(west, "w"), RunAsync(east, "e")).WaitAsync(Wait);

            Assert.Equal(["west:w:req0", "west:w:req1", "west:w:req2"], results[0]);
            Assert.Equal(["east:e:req0", "east:e:req1", "east:e:req2"], results[1]);
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------------------------------------------------------------

        private static async IAsyncEnumerable<StreamEntry<string>> CpRequests(string prefix, int count)
        {
            for (int i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return new($"{prefix}:req{i}");
            }
        }

        private static async IAsyncEnumerable<StreamEntry<string>> CpRequestsAfterGate(string prefix, Task gate)
        {
            yield return new($"{prefix}:req0");
            await gate.WaitAsync(Wait);
            yield return new($"{prefix}:req1");
            yield return new($"{prefix}:req2");
        }

        private static async IAsyncEnumerable<StreamEntry<string>> CpPlannedRequests(CpPlan plan)
        {
            for (int j = 0; j < plan.RequestCount; j++)
            {
                await Task.Yield();
                yield return new($"{plan.Key}:req{j}", new StreamMessageMetadata
                {
                    UserData = new() { ["exchange"] = plan.Key, ["req"] = j.ToString() },
                });
            }
        }

        private static async IAsyncEnumerable<StreamEntry<string>> CpEcho(
            IAsyncEnumerable<StreamEntry<string>> requests,
            string prefix,
            ConcurrentQueue<string>? seen = null)
        {
            await foreach (StreamEntry<string> request in requests)
            {
                seen?.Enqueue(request.Payload);
                yield return new($"{prefix}{request.Payload}");
            }
        }

        // Answers each request with one response while it has responses left, then sends the rest once the request stream ends.
        private static async IAsyncEnumerable<StreamEntry<string>> CpInterleavedResponses(
            IAsyncEnumerable<StreamEntry<string>> requests,
            List<StreamEntry<string>> received,
            string key,
            int responseCount,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int sent = 0;
            await foreach (StreamEntry<string> request in requests.WithCancellation(cancellationToken))
            {
                received.Add(request);
                if (sent < responseCount)
                {
                    yield return CpPlannedResponse(key, sent++);
                }
            }

            while (sent < responseCount)
            {
                yield return CpPlannedResponse(key, sent++);
            }
        }

        private static StreamEntry<string> CpPlannedResponse(string key, int index) =>
            new($"{key}:resp{index}", new StreamMessageMetadata
            {
                UserData = new() { ["exchange"] = key, ["resp"] = index.ToString() },
            });

        private static async IAsyncEnumerable<StreamEntry<string>> CpStopAfterFirstRequest(
            IAsyncEnumerable<StreamEntry<string>> requests,
            Func<Task> stopExecutor,
            TaskCompletionSource stopped,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await using IAsyncEnumerator<StreamEntry<string>> enumerator = requests.GetAsyncEnumerator(cancellationToken);
            if (await enumerator.MoveNextAsync())
            {
                await stopExecutor();
                stopped.TrySetResult();
            }

            await CpWaitUntilEndedAsync(cancellationToken);
            yield break;
        }

        private static async IAsyncEnumerable<StreamEntry<string>> CpRespondThenRespondAfterGate(
            Task gate,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new("response 0");
            await gate.WaitAsync(Wait, cancellationToken);
            yield return new("response 1");
            await CpWaitUntilEndedAsync(cancellationToken);
        }

        private static async IAsyncEnumerable<StreamEntry<string>> CpOneResponseThenWait([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new("response 0");
            await CpWaitUntilEndedAsync(cancellationToken);
        }

        // Keeps the response stream open (no `last`) after the request stream closes, so the exchange stays active.
        private static async IAsyncEnumerable<StreamEntry<string>> CpDrainThenWait(
            IAsyncEnumerable<StreamEntry<string>> requests,
            TaskCompletionSource requestStreamClosed,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                await foreach (StreamEntry<string> _ in requests.WithCancellation(cancellationToken))
                {
                }

                requestStreamClosed.TrySetResult();
            }
            catch (Exception ex) when (ex is AkriMqttException or OperationCanceledException)
            {
                yield break;
            }

            await CpWaitUntilEndedAsync(cancellationToken);
        }

        private static async Task CpWaitUntilEndedAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
        }

        // Publishes QoS 1 probes until the broker answers `no matching subscribers` (reason code 16) for the topic.
        private static async Task CpWaitForNoSubscribersAsync(OrderedAckMqttClient probeClient, string topic)
        {
            using CancellationTokenSource timeout = new(Wait);
            while (true)
            {
                MqttClientPublishResult result = await probeClient.PublishAsync(new MqttApplicationMessage(topic, MqttQualityOfServiceLevel.AtLeastOnce), timeout.Token);
                if (result.ReasonCode == MqttClientPublishReasonCode.NoMatchingSubscribers)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
            }
        }

        private static MqttApplicationMessage CpRawRequest(
            string topic,
            string responseTopic,
            Guid correlationId,
            string partition,
            string stream,
            string? protocolVersion = "1.0",
            MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce,
            string? jsonPayload = null,
            string? contentType = null)
        {
            MqttApplicationMessage message = new(topic, qos)
            {
                CorrelationData = correlationId.ToByteArray(),
                ResponseTopic = responseTopic,
                MessageExpiryInterval = 30,
            };

            if (protocolVersion != null)
            {
                message.AddUserProperty(CpProtocolVersionProperty, protocolVersion);
            }

            message.AddUserProperty(CpStreamProperty, stream);
            message.AddUserProperty(CpPartitionProperty, partition);

            if (jsonPayload != null)
            {
                message.Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(jsonPayload));
                message.ContentType = contentType;
                message.PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData;
            }

            return message;
        }

        private static string? CpGetUserProperty(MqttApplicationMessage message, string name) =>
            message.UserProperties?.FirstOrDefault(p => p.Name == name)?.Value;

        private static void CpAssertStatus(MqttApplicationMessage reply, string expectedStream, string expectedStatus)
        {
            Assert.Equal(expectedStream, CpGetUserProperty(reply, CpStreamProperty));
            Assert.Equal(expectedStatus, CpGetUserProperty(reply, CpStatusProperty));
            Assert.Equal("1.0", CpGetUserProperty(reply, CpProtocolVersionProperty));
            Assert.True(reply.Payload.IsEmpty);
        }

        private static void CpAssertStrictlyIncreasing(IEnumerable<HybridLogicalClock?> timestamps)
        {
            HybridLogicalClock? previous = null;
            foreach (HybridLogicalClock? timestamp in timestamps)
            {
                Assert.NotNull(timestamp);
                if (previous != null)
                {
                    Assert.True(timestamp.CompareTo(previous) > 0, $"Timestamp {timestamp} does not follow {previous}.");
                }

                previous = timestamp;
            }
        }
    }
}
