// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.JSON;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.StreamingKit;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // End-to-end protocol rules observed on the wire: message properties, unknown correlations, routing, peer loss and lifetimes.
    public class StreamingProtocolTests
    {
        private const string TapResponses = "clients/tap/streaming/echo";

        [Fact]
        public async Task MessagesCarryTheRequiredProperties()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a", "b"), exchangeTimeout: TimeSpan.FromSeconds(30));
            await ReadAllAsync(responses).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();

            string responseTopic = $"clients/invoker/{Topic}";
            Assert.Equal(["c:0:first:30", "d:0", "d:1", "c:2:last"], tap.Streams(Topic));
            Assert.Equal(["d:0", "d:1", "c:2:last"], tap.Streams(responseTopic));
            foreach (MqttApplicationMessage message in tap.Messages)
            {
                bool request = message.Topic == Topic;
                bool data = Property(message, AkriSystemProperties.Stream)!.StartsWith('d');
                Assert.Equal("1.0", Property(message, "__protVer"));
                Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, message.QualityOfServiceLevel);
                Assert.Equal(30u, message.MessageExpiryInterval);
                Assert.NotNull(Property(message, AkriSystemProperties.Timestamp));
                Assert.Equal(request ? responseTopic : null, message.ResponseTopic);
                Assert.Equal(request ? "invoker" : null, Property(message, "$partition"));
                Assert.Equal(data ? "application/json" : null, message.ContentType);
                Assert.Equal(data, !message.Payload.IsEmpty);
                Assert.Null(Property(message, "$high_priority"));
                Assert.Null(Property(message, AkriSystemProperties.IsApplicationError));
                Assert.Null(Property(message, AkriSystemProperties.Status));
            }
        }

        // The default message expiry counts down with the exchange; a manual expiry is capped at what remains.
        [Fact]
        public async Task MessageExpiryCountsDown()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = time };
            TaskCompletionSource advanced = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(ExpiringRequests(advanced.Task), exchangeTimeout: TimeSpan.FromSeconds(10));
            await WaitForAsync(() => tap.Messages.Count == 2);
            time.Advance(TimeSpan.FromSeconds(3.5));
            advanced.TrySetResult();
            await broker.WaitForIdleAsync();
            await WaitForAsync(() => tap.Messages.Count == 5);

            Assert.Equal(["c:0:first:10", "d:0", "d:1", "d:2", "c:3:last"], tap.Streams(Topic));
            Assert.Equal([10u, 10u, 2u, 7u, 7u], tap.Messages.Select(m => m.MessageExpiryInterval));
        }

        [Fact]
        public async Task NonPositiveMessageExpiryFailsTheStream()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(BadExpiryRequests());

            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, (await FaultOf(exchange.Completion)).Kind);
            await WaitForAsync(() => tap.Messages.Count == 3);
            Assert.Equal(["c:0:first:10", "d:0", "s:0"], tap.Streams(Topic));
            Assert.Equal("500", Property(tap.Messages[2], AkriSystemProperties.Status));
            Assert.Null(Property(tap.Messages[2], AkriSystemProperties.Timestamp));
        }

        // Unknown correlation: what an executor does with a message for no exchange it holds.
        [Theory]
        [InlineData("c:0:first:10", null, null, null, null, true)]
        [InlineData("c:0:first:0", null, null, "s:0", "400", false)]
        [InlineData("x:0", "x", null, "s:0", "400", false)]
        [InlineData("d:3", "x", null, "s:3", "412", false)]
        [InlineData("c:2:last", null, null, "s:2", "412", false)]
        [InlineData("c:0:alive", null, null, null, null, false)]
        [InlineData("s:0", null, 500, null, null, false)]
        [InlineData("s:0", null, 499, "s:0", "499", false)]
        public async Task ExecutorAnswersUnknownCorrelations(string stream, string? payload, int? status, string? replyStream, string? replyStatus, bool invokesHandler)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, TapResponses);
            int invocations = 0;
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, _) =>
                {
                    Interlocked.Increment(ref invocations);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await tap.PublishRequestAsync(correlationId, stream, payload, status);
            await tap.PublishRequestAsync(correlationId, stream, payload, status);
            await broker.WaitForIdleAsync();

            Assert.Equal(invokesHandler ? 1 : 0, invocations);
            if (!invokesHandler)
            {
                // The tombstone ignores the repeat, except that it answers a re-issued Canceled again.
                List<string?> expected = replyStream == null ? [] : replyStatus == "499" ? [replyStream, replyStream] : [replyStream];
                Assert.Equal(expected, tap.Streams(TapResponses));
                Assert.All(tap.Messages, m => Assert.Equal(replyStatus, Property(m, AkriSystemProperties.Status)));
                Assert.All(tap.Messages, m => Assert.Null(Property(m, AkriSystemProperties.Timestamp)));
            }
        }

        [Fact]
        public async Task ExecutorDiscardsAMessageWithoutResponseTopicOrCorrelation()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "clients/#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();

            await tap.PublishRequestAsync(Guid.NewGuid(), "c:0:first:10", responseTopic: null);
            await tap.PublishRequestAsync(Guid.NewGuid(), "c:0:first:10", edit: m => m.CorrelationData = [1, 2, 3]);
            await broker.WaitForIdleAsync();

            Assert.Empty(tap.Messages);
        }

        // A message without __stream is not a streaming message, unless it carries the correlation of an exchange this side runs.
        [Fact]
        public async Task MissingStreamIsAViolationOnlyWithinAnExchange()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, TapResponses);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();
            Action<MqttApplicationMessage> removeStream = m => m.UserProperties!.RemoveAll(p => p.Name == AkriSystemProperties.Stream);

            await tap.PublishRequestAsync(Guid.NewGuid(), "d:0", "x", edit: removeStream);
            await tap.PublishRequestAsync(correlationId, "c:0:first:10");
            await tap.PublishRequestAsync(correlationId, "d:0", "x", edit: removeStream);
            await WaitForAsync(() => tap.Messages.Count > 0);
            await broker.WaitForIdleAsync();

            Assert.Equal(["s:0"], tap.Streams(TapResponses));
            Assert.Equal(correlationId.ToByteArray(), tap.Messages[0].CorrelationData);
            Assert.Equal(("400", AkriSystemProperties.Stream), (Property(tap.Messages[0], AkriSystemProperties.Status), Property(tap.Messages[0], "__propName")));
        }

        // A second executor answers the same exchange: the invoker ends it with Conflict, naming both producers.
        [Fact]
        public async Task SecondProducerEndsTheExchangeWithConflict()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutors = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid second = Guid.NewGuid();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            Guid correlationId = exchange.Metadata.CorrelationId;

            await fakeExecutors.PublishResponseAsync(correlationId, "d:0", payload: "one");
            await fakeExecutors.PublishResponseAsync(correlationId, "d:0", payload: "two", producerId: second);

            var (received, error) = await ReadUntilErrorAsync(responses).WaitAsync(Wait);
            Assert.Equal(["one"], received.Select(r => r.Payload));
            StreamConflictException conflict = Assert.IsType<StreamConflictException>(error);
            Assert.False(conflict.IsRemote);
            Assert.Contains(fakeExecutors.ProducerId.ToString(), conflict.Message);
            Assert.Contains(second.ToString(), conflict.Message);
            await WaitForAsync(() => fakeExecutors.Messages.Any(m => Property(m, AkriSystemProperties.Status) == "409"));
        }

        [Fact]
        public async Task InvokerDiscardsUnknownCorrelations()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"));
            await ReadAllAsync(responses).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);
            int sent = tap.Messages.Count;

            MqttApplicationMessage stray = StreamHeaderCodec.Create($"clients/invoker/{Topic}", Guid.NewGuid().ToByteArray(), "s:0", 10);
            stray.AddUserProperty(AkriSystemProperties.Status, "499");
            await tap.Client.PublishAsync(stray);
            await broker.WaitForIdleAsync();

            Assert.Equal(sent, tap.Messages.Count);
        }

        // The executor replies to the response topic of the latest request-direction message.
        [Fact]
        public async Task ExecutorRepliesToTheLatestResponseTopic()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "replies/#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await tap.PublishRequestAsync(correlationId, "c:0:first:10", responseTopic: "replies/first");
            await tap.PublishRequestAsync(correlationId, "d:0", "a", responseTopic: "replies/first");
            await broker.WaitForIdleAsync();
            await WaitForAsync(() => tap.Messages.Count == 1);
            await tap.PublishRequestAsync(correlationId, "c:1:last", responseTopic: "replies/second");
            await WaitForAsync(() => tap.Messages.Count == 2);

            Assert.Equal(["d:0"], tap.Streams("replies/first"));
            Assert.Equal(["c:1:last"], tap.Streams("replies/second"));
        }

        // Disconnection and recovery: after a crash, the shared subscription routes later requests to another executor, which did not
        // start the exchange and ends it.
        [Fact]
        public async Task AnotherExecutorDoesNotTakeOverAnExchange()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient firstClient = await broker.ConnectClientAsync("executor1");
            TaskCompletionSource<uint> firstSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<uint> secondSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using SharedExecutor first = new(new(), firstClient) { OnStreamingCommandReceived = (requests, _) => RecordFirstIndex(requests, firstSaw) };
            await using SharedExecutor second = new(new(), await broker.ConnectClientAsync("executor2")) { OnStreamingCommandReceived = (requests, _) => RecordFirstIndex(requests, secondSaw) };
            await first.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            TaskCompletionSource crashed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("r0", (crashed.Task, "r1")));
            Assert.Equal(0u, await firstSaw.Task.WaitAsync(Wait));
            await firstClient.LoseSessionAsync();
            await second.StartAsync();
            crashed.TrySetResult();

            StreamIncompleteException incomplete = Assert.IsType<StreamIncompleteException>(await FaultOf(exchange.Completion));
            Assert.Equal((1u, true), (incomplete.ActualIndex, incomplete.IsRemote));
            Assert.False(secondSaw.Task.IsCompleted);
        }

        // `no matching subscribers` for first fails the call and leaves nothing behind.
        [Fact]
        public async Task NoExecutorFailsTheInvocation()
        {
            InMemoryMqttBroker broker = new();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            NoAvailableStreamingExecutorException error = await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(
                () => invoker.InvokeStreamingCommandAsync(Requests("a")));

            Assert.Equal((AkriMqttErrorKind.MqttError, false), (error.Kind, error.IsRemote));
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            var (responses, _) = await invoker.InvokeStreamingCommandAsync(Requests("a"));
            Assert.Equal(["echo a"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
        }

        // `no matching subscribers` on a later request ends the invoker's exchange; nothing is sent to the executor.
        [Fact]
        public async Task NoExecutorForALaterRequestEndsTheExchange()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Executor? executorRef = null;
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            executorRef = executor;
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("r0", (stopped.Task, "r1")));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await executorRef.StopAsync();
            stopped.TrySetResult();

            NoAvailableStreamingExecutorException error = Assert.IsType<NoAvailableStreamingExecutorException>(await FaultOf(exchange.Completion));
            Assert.False(error.IsRemote);
            Assert.False(exchange.Completion.IsCanceled);
            await broker.WaitForIdleAsync();
            Assert.False(executorSide.Completion.IsCompleted);
        }

        // `no matching subscribers` on the response topic means the invoker is gone: the executor ends with NoAvailableStreamingInvoker.
        [Fact]
        public async Task NoInvokerEndsTheExecutorsExchange()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource invokerGone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (_, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return RespondAfter(invokerGone.Task);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await invoker.StopAsync();
            invokerGone.TrySetResult();

            NoAvailableStreamingInvokerException error = Assert.IsType<NoAvailableStreamingInvokerException>(await FaultOf(executorSide.Completion));
            Assert.Equal((AkriMqttErrorKind.MqttError, false), (error.Kind, error.IsRemote));
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
        }

        // A lost MQTT session ends every exchange on that client, sending nothing.
        [Theory]
        [InlineData("invoker")]
        [InlineData("executor")]
        public async Task SessionLossEndsTheExchanges(string side)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            InMemoryMqttClient invokerClient = await broker.ConnectClientAsync("invoker");
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), executorClient)
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), invokerClient);
            var (_, invokerSide) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await WaitForAsync(() => tap.Streams($"clients/invoker/{Topic}").Count == 1);
            int sent = tap.Messages.Count;

            await (side == "invoker" ? invokerClient : executorClient).LoseSessionAsync();

            IExchangeHandle lost = side == "invoker" ? invokerSide : executorSide;
            AkriMqttException error = await FaultOf(lost.Completion);
            Assert.Equal((AkriMqttErrorKind.MqttError, false), (error.Kind, error.IsRemote));
            Assert.Contains("session", error.Message, StringComparison.OrdinalIgnoreCase);
            await broker.WaitForIdleAsync();
            Assert.Equal(sent, tap.Messages.Count);
        }

        // After a lost session, a reconnected client has no subscriptions: the invoker subscribes again on its next call, and the
        // executor when it is started again.
        [Theory]
        [InlineData("invoker")]
        [InlineData("executor")]
        public async Task EndpointsWorkAgainAfterALostSession(string side)
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            InMemoryMqttClient invokerClient = await broker.ConnectClientAsync("invoker");
            await using Executor executor = new(new(), executorClient) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), invokerClient);
            await ReadAllAsync(invoker.ExecuteStreamingAsync("before")).WaitAsync(Wait);

            await (side == "invoker" ? invokerClient : executorClient).LoseSessionAsync();
            await executor.StartAsync();

            Assert.Equal(["echo after"], await ReadAllAsync(invoker.ExecuteStreamingAsync("after")).WaitAsync(Wait));
        }

        // A configured token can have a value of several levels, which must not shift the values of the tokens after it.
        [Fact]
        public async Task ExecutorReadsTopicTokensWithSeveralLevels()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<ExchangeMetadata> metadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using TwoTokenExecutor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    metadata.TrySetResult(exchange.Metadata);
                    return Echo(requests);
                },
            };
            executor.TopicTokenMap["site"] = "west/building22";
            await executor.StartAsync();
            await using TwoTokenInvoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            await invoker.InvokeStreamingCommandAsync(Requests("a"), new() { ["site"] = "west/building22", ["machine"] = "7" });

            Dictionary<string, string> tokens = (await metadata.Task.WaitAsync(Wait)).TopicTokens;
            Assert.Equal(("west/building22", "7"), (tokens["site"], tokens["machine"]));
        }

        // Completion waits until the broker accepted this side's last, so the application can then close its MQTT client.
        [Fact]
        public async Task CompletionWaitsForThePubackOfLast()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (_, _) => Responses() };
            await executor.StartAsync();
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), m => Property(m, AkriSystemProperties.Stream)!.Contains(":last:", StringComparison.Ordinal), new());
            await using Invoker invoker = new(new(), client);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"));
            await ReadAllAsync(responses).WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.False(exchange.Completion.IsCompleted);
            client.Release.TrySetResult();

            await exchange.Completion.WaitAsync(Wait);
        }

        // Exchange timeout: each side times out on its own clock and sends nothing; the tombstone outlives it for 2 × T.
        [Fact]
        public async Task ExchangeTimeoutEndsBothSidesSilently()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = time };
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"), exchangeTimeout: TimeSpan.FromSeconds(5));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await WaitForAsync(() => tap.Streams($"clients/invoker/{Topic}").Count == 1);
            int sent = tap.Messages.Count;

            time.Advance(TimeSpan.FromSeconds(5));

            foreach (IExchangeHandle side in new[] { exchange, executorSide })
            {
                AkriMqttException error = await FaultOf(side.Completion);
                Assert.Equal((AkriMqttErrorKind.Timeout, "ExchangeTimeout", TimeSpan.FromSeconds(5)), (error.Kind, error.TimeoutName, error.TimeoutValue));
            }

            var (received, streamError) = await ReadUntilErrorAsync(responses).WaitAsync(Wait);
            Assert.Equal(["echo r0"], received.Select(r => r.Payload));
            Assert.Equal(AkriMqttErrorKind.Timeout, streamError.Kind);
            await broker.WaitForIdleAsync();
            Assert.Equal(sent, tap.Messages.Count);
        }

        [Fact]
        public async Task TombstoneIsForgottenAfterTwiceTheExchangeTimeout()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap tap = await WireTap.CreateAsync(broker, TapResponses);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { TimeProvider = time, OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await tap.PublishRequestAsync(correlationId, "c:1:last");
            await broker.WaitForIdleAsync();
            time.Advance(TimeSpan.FromSeconds(19));
            await tap.PublishRequestAsync(correlationId, "c:1:last");
            await broker.WaitForIdleAsync();
            time.Advance(TimeSpan.FromSeconds(1));
            await tap.PublishRequestAsync(correlationId, "c:1:last");
            await broker.WaitForIdleAsync();

            Assert.Equal(["s:1", "s:1"], tap.Streams(TapResponses));
        }

        // Exchange timeout before the PUBACK of first: the call reports the timeout. The client cancels the pending publish inline before
        // the exchange's own timer callback runs, as MqttSessionClient does while it reconnects.
        [Fact]
        public async Task TimeoutBeforeTheFirstPubackFailsTheCallWithTheTimeout()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            UnackedClient client = new(await broker.ConnectClientAsync("invoker"));
            await using Invoker invoker = new(new(), client) { TimeProvider = time };

            Task call = invoker.InvokeStreamingCommandAsync(Requests("a"), exchangeTimeout: TimeSpan.FromSeconds(10));
            await client.Published.Task.WaitAsync(Wait);
            time.Advance(TimeSpan.FromSeconds(10));

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => call.WaitAsync(Wait));
            Assert.Equal((AkriMqttErrorKind.Timeout, "ExchangeTimeout"), (error.Kind, error.TimeoutName));
        }

        // A call's topic tokens take precedence over the invoker's defaults, and its responses still arrive, also for a value spanning several levels.
        // The response subscription keeps a token with a default concrete and wildcards each level of a token only the call supplies,
        // so it also serves another value with as many levels only in the latter case.
        [Theory]
        [InlineData("default", "call", "other", MqttClientPublishReasonCode.NoMatchingSubscribers)]
        [InlineData("west/building22", "west/building22", "east/b2", MqttClientPublishReasonCode.NoMatchingSubscribers)]
        [InlineData("default", "west/building22", "east/b2", MqttClientPublishReasonCode.NoMatchingSubscribers)]
        [InlineData(null, "call", "other", MqttClientPublishReasonCode.Success)]
        [InlineData(null, "west/building22", "east/b2", MqttClientPublishReasonCode.Success)]
        public async Task CallTopicTokensOverrideTheDefaults(string? defaultValue, string callValue, string sameDepthValue, MqttClientPublishReasonCode sameDepthReach)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "tokens/#");
            await using TokenExecutor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };

            // '+' in the executor's filter matches one level only.
            executor.TopicTokenMap["ex:site"] = callValue;
            await executor.StartAsync();
            await using TokenInvoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            if (defaultValue != null)
            {
                invoker.TopicTokenMap["ex:site"] = defaultValue;
            }

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"), additionalTopicTokenMap: new() { ["ex:site"] = callValue });

            Assert.Equal(["echo a"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.All(tap.Messages, m => Assert.Equal($"tokens/{callValue}", m.Topic));
            Assert.NotEmpty(tap.Messages);

            InMemoryMqttClient probe = await broker.ConnectClientAsync("probe");
            MqttClientPublishResult reach = await probe.PublishAsync(new MqttApplicationMessage($"clients/invoker/tokens/{sameDepthValue}", MqttQualityOfServiceLevel.AtLeastOnce));
            Assert.Equal(sameDepthReach, reach.ReasonCode);
        }

        [Fact]
        public async Task ResponseTopicPatternWithAMissingTokenIsRejected()
        {
            InMemoryMqttBroker broker = new();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { ResponseTopicPattern = "responses/{missing}" };

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invoker.InvokeStreamingCommandAsync(Requests("a")));

            Assert.Equal((AkriMqttErrorKind.ConfigurationInvalid, "missing"), (error.Kind, error.PropertyName));
        }

        // The exchange timeout runs on the monotonic clock: a step of the wall clock neither stops sending nor shortens the exchange.
        [Fact]
        public async Task WallClockStepDoesNotShortenTheExchange()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            SteppedClock clock = new();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = clock };
            TaskCompletionSource stepped = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("a", (stepped.Task, "b")), exchangeTimeout: TimeSpan.FromSeconds(5));
            clock.Step = TimeSpan.FromSeconds(11);
            stepped.TrySetResult();

            Assert.Equal(["echo a", "echo b"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
        }

        // The invoker rejects a timeout above 4,294,967 s, and the executor uses that limit in place of a longer one.
        [Fact]
        public async Task TimeoutsAreLimitedToWhatTimersSupport()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap tap = await WireTap.CreateAsync(broker, TapResponses);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            foreach (TimeSpan invalid in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(4_294_968), TimeSpan.MaxValue, TimeSpan.MinValue })
            {
                AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invoker.InvokeStreamingCommandAsync(Requests("a"), exchangeTimeout: invalid));
                Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, error.Kind);
            }

            await tap.PublishRequestAsync(Guid.NewGuid(), "c:0:first:4294967295");
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            time.Advance(TimeSpan.FromSeconds(4_294_966));
            Assert.False(executorSide.Completion.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(AkriMqttErrorKind.Timeout, (await FaultOf(executorSide.Completion)).Kind);
        }

        // The endpoint lock is never held while an exchange ends: an application TimeProvider that disposes the executor from another
        // thread while a tombstone's timer is created is not blocked.
        [Fact]
        public async Task ExecutorHoldsNoLockWhileAnExchangeEnds()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            HookedClock clock = new();
            Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { TimeProvider = clock, OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            clock.OnFirstTimer = () => Task.Run(() => executor.DisposeAsync().AsTask()).Wait(Wait);

            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:0:last");

            await WaitForAsync(() => clock.HookCompleted != null);
            Assert.True(clock.HookCompleted);
            await executor.DisposeAsync();
        }

        // Unary and streaming endpoints share one client and overlapping topics without taking each other's messages.
        [Fact]
        public async Task UnaryAndStreamingEndpointsShareAClientAndTopic()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            InMemoryMqttClient invokerClient = await broker.ConnectClientAsync("invoker");
            await using UnaryExecutor unaryExecutor = new(new(), executorClient) { OnCommandReceived = (request, _) => Task.FromResult(new ExtendedResponse<string> { Response = $"unary {request.Request}" }) };
            await using Executor streamingExecutor = new(new(), executorClient) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await unaryExecutor.StartAsync();
            await streamingExecutor.StartAsync();
            await using UnaryInvoker unaryInvoker = new(new(), invokerClient);
            await using Invoker streamingInvoker = new(new(), invokerClient);

            var (responses, exchange) = await streamingInvoker.InvokeStreamingCommandAsync(Requests("a", "b"));
            ExtendedResponse<string> unary = await unaryInvoker.InvokeCommandAsync("c").WaitAsync(Wait);

            Assert.Equal("unary c", unary.Response);
            Assert.Equal(["echo a", "echo b"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.DoesNotContain(tap.Messages, m => Property(m, AkriSystemProperties.Stream) != null && Property(m, AkriSystemProperties.Status) != null);
        }

        // An invoker ignores its own requests when an executor on the same client receives them.
        [Fact]
        public async Task InvokerAndExecutorShareAClient()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient client = await broker.ConnectClientAsync("both");
            await using Executor executor = new(new(), client) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), client);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a", "b"));

            Assert.Equal(["echo a", "echo b"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
        }

        // Disposing an endpoint ends its exchanges locally as canceled, sends nothing, and refuses new calls.
        [Theory]
        [InlineData("invoker")]
        [InlineData("executor")]
        public async Task DisposeEndsExchangesLocally(string side)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (responses, invokerSide) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await WaitForAsync(() => tap.Streams($"clients/invoker/{Topic}").Count == 1);
            int sent = tap.Messages.Count;

            await (side == "invoker" ? invoker.DisposeAsync() : executor.DisposeAsync());

            IExchangeHandle disposed = side == "invoker" ? invokerSide : executorSide;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => disposed.Completion.WaitAsync(Wait));
            Assert.True(disposed.Completion.IsCanceled);
            await broker.WaitForIdleAsync();
            Assert.Equal(sent, tap.Messages.Count);
            if (side == "invoker")
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.InvokeStreamingCommandAsync(Requests("a")));
                Assert.Equal(AkriMqttErrorKind.Cancellation, (await ReadUntilErrorAsync(responses).WaitAsync(Wait)).Error.Kind);
            }

            await invoker.DisposeAsync();
            await executor.DisposeAsync();
        }

        // An invoker disposed while a call subscribes fails that call and sends nothing.
        [Fact]
        public async Task DisposeDuringAnInvocationFailsIt()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), _ => false, new()) { SubscribeGate = subscribed.Task };
            Invoker invoker = new(new(), client);

            Task invocation = invoker.InvokeStreamingCommandAsync(Requests("a"));
            await invoker.DisposeAsync();
            subscribed.TrySetResult();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => invocation.WaitAsync(Wait));
            await broker.WaitForIdleAsync();
            Assert.Empty(tap.Messages);
        }

        // A call canceled before it sent anything, or before it was made, fails with Cancellation.
        [Theory]
        [InlineData("before")]
        [InlineData("subscribe")]
        public async Task CallerTokenCancelsTheCall(string stage)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), _ => false, new()) { SubscribeGate = stage == "subscribe" ? new TaskCompletionSource().Task : Task.CompletedTask };
            await using Invoker invoker = new(new(), client);
            using CancellationTokenSource canceled = new();
            if (stage == "before")
            {
                await canceled.CancelAsync();
            }

            Task invocation = invoker.InvokeStreamingCommandAsync(Requests("a"), cancellationToken: canceled.Token);
            await canceled.CancelAsync();

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invocation.WaitAsync(Wait));
            Assert.Equal((AkriMqttErrorKind.Cancellation, false), (error.Kind, error.IsRemote));
            Assert.Empty(tap.Messages);
        }

        // Once first may have reached the executor, canceling the call cancels the exchange on both sides.
        [Fact]
        public async Task CallerTokenDuringThePubackOfFirstCancelsTheExecutor()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), IsFirst, new());
            await using Invoker invoker = new(new(), client);
            using CancellationTokenSource canceled = new();

            Task call = invoker.InvokeStreamingCommandAsync(Requests("a"), exchangeTimeout: TimeSpan.FromHours(1), cancellationToken: canceled.Token);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await canceled.CancelAsync();

            Assert.Equal(AkriMqttErrorKind.Cancellation, (await Assert.ThrowsAsync<AkriMqttException>(() => call.WaitAsync(Wait))).Kind);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            client.Release.TrySetResult();
        }

        // The defaults apply to a call without an exchange timeout, and to the reply for an exchange the executor did not start.
        [Fact]
        public async Task DefaultExchangeTimeoutIsConfigurable()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { DefaultExchangeTimeout = TimeSpan.FromSeconds(20), OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { DefaultExchangeTimeout = TimeSpan.FromSeconds(29.5) };

            await invoker.InvokeStreamingCommandAsync(Requests("a"));
            await tap.PublishRequestAsync(Guid.NewGuid(), "c:1:last");
            await WaitForAsync(() => tap.Streams(TapResponses).Count == 1);

            Assert.Equal("c:0:first:30", tap.Streams(Topic)[0]);
            Assert.Equal(20u, tap.Messages.Single(m => m.Topic == TapResponses).MessageExpiryInterval);
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, Assert.Throws<AkriMqttException>(() => invoker.DefaultExchangeTimeout = TimeSpan.Zero).Kind);
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, Assert.Throws<AkriMqttException>(() => executor.DefaultExchangeTimeout = TimeSpan.MaxValue).Kind);
        }

        // The receive callback never runs application code: a cancellation callback that blocks does not hold up other exchanges.
        [Fact]
        public async Task SlowCancellationCallbackDoesNotBlockTheReceiveLoop()
        {
            InMemoryMqttBroker broker = new();
            using ManualResetEventSlim release = new();
            TaskCompletionSource callbackRunning = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int exchanges = 0;
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    if (Interlocked.Increment(ref exchanges) == 1)
                    {
                        exchange.CancellationToken.Register(() =>
                        {
                            callbackRunning.TrySetResult();
                            release.Wait();
                        });
                    }

                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            try
            {
                // The first exchange ends when its request stream fails: the executor learns it on its receive callback.
                var (_, failed) = await invoker.InvokeStreamingCommandAsync(FailAfterFirst());
                await FaultOf(failed.Completion);
                await callbackRunning.Task.WaitAsync(Wait);

                var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("still flowing"));
                Assert.Equal(["echo still flowing"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
                await exchange.Completion.WaitAsync(Wait);
            }
            finally
            {
                release.Set();
            }
        }

        private static bool IsFirst(MqttApplicationMessage message) => Property(message, AkriSystemProperties.Stream)!.Contains(":first:", StringComparison.Ordinal);

        private static async IAsyncEnumerable<StreamEntry<string>> RecordFirstIndex(IAsyncEnumerable<StreamEntry<string>> requests, TaskCompletionSource<uint> firstIndex)
        {
            await foreach (StreamEntry<string> request in requests)
            {
                firstIndex.TrySetResult(request.Metadata.Index);
            }

            yield break;
        }

        private static async IAsyncEnumerable<StreamEntry<string>> RespondAfter(Task gate)
        {
            yield return new("before");
            await gate;
            yield return new("after");
        }

        private static async IAsyncEnumerable<StreamEntry<string>> ExpiringRequests(Task advanced)
        {
            yield return new("r0");
            await advanced;
            yield return new("r1") { MessageExpiry = TimeSpan.FromSeconds(1.2) };
            yield return new("r2") { MessageExpiry = TimeSpan.FromMinutes(1) };
        }

        private static async IAsyncEnumerable<StreamEntry<string>> BadExpiryRequests()
        {
            yield return new("r0");
            await Task.Yield();
            yield return new("r1") { MessageExpiry = TimeSpan.Zero };
        }

        private static async IAsyncEnumerable<StreamEntry<string>> FailAfterFirst()
        {
            yield return new("r0");
            await Task.Yield();
            throw new InvalidOperationException("request source failed");
        }

        [CommandTopic(Topic)]
        private sealed class UnaryInvoker(ApplicationContext context, IMqttPubSubClient client) : CommandInvoker<string, string>(context, client, "unary", new Utf8JsonSerializer());

        [CommandTopic("tokens/{ex:site}")]
        private sealed class TokenInvoker(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandInvoker<string, string>(context, client, "tokens", Serializer);

        [CommandTopic("tokens/{ex:site}")]
        private sealed class TokenExecutor(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandExecutor<string, string>(context, client, "tokens", Serializer);

        [CommandTopic("tokens/{site}/machines/{machine}")]
        private sealed class TwoTokenInvoker(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandInvoker<string, string>(context, client, "tokens", Serializer);

        [CommandTopic("tokens/{site}/machines/{machine}")]
        private sealed class TwoTokenExecutor(ApplicationContext context, IMqttPubSubClient client) : StreamingCommandExecutor<string, string>(context, client, "tokens", Serializer);

        // The system clock, with a wall clock that can be stepped; its timers and timestamps keep real time.
        private sealed class SteppedClock : TimeProvider
        {
            public TimeSpan Step { get; set; }

            public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Step;
        }

        // The system clock, running a hook the first time a timer is created and recording what it returned.
        private sealed class HookedClock : TimeProvider
        {
            private Func<bool>? _onFirstTimer;

            public Func<bool>? OnFirstTimer
            {
                set => Volatile.Write(ref _onFirstTimer, value);
            }

            public bool? HookCompleted { get; private set; }

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                if (Interlocked.Exchange(ref _onFirstTimer, null) is { } hook)
                {
                    HookCompleted = hook();
                }

                return base.CreateTimer(callback, state, dueTime, period);
            }
        }

        // Never acknowledges a publish, and completes it inline when its token is canceled.
        private sealed class UnackedClient(IMqttPubSubClient inner) : IMqttPubSubClient
        {
            public TaskCompletionSource Published { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync
            {
                add => inner.ApplicationMessageReceivedAsync += value;
                remove => inner.ApplicationMessageReceivedAsync -= value;
            }

            public string? ClientId => inner.ClientId;

            public MqttProtocolVersion ProtocolVersion => inner.ProtocolVersion;

            public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
            {
                TaskCompletionSource<MqttClientPublishResult> puback = new();
                cancellationToken.Register(() => puback.TrySetCanceled(cancellationToken));
                Published.TrySetResult();
                return puback.Task;
            }

            public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default) => inner.SubscribeAsync(options, cancellationToken);

            public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default) => inner.UnsubscribeAsync(options, cancellationToken);

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            public ValueTask DisposeAsync(bool disposing) => ValueTask.CompletedTask;

            public ValueTask DisposeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

            public ValueTask DisposeAsync(bool disposing, CancellationToken cancellationToken) => ValueTask.CompletedTask;
        }

        [CommandTopic(Topic)]
        private sealed class UnaryExecutor(ApplicationContext context, IMqttPubSubClient client) : CommandExecutor<string, string>(context, client, "unary", new Utf8JsonSerializer());
    }
}
