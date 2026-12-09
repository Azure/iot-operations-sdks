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
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a", "b"), exchangeTimeout: TimeSpan.FromSeconds(30));
            await ReadAllAsync(responses.Entries).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();

            string responseTopic = $"clients/invoker/{Topic}";
            Assert.Equal(["d:0:30", "d:1:30", "c:2:last:30"], tap.Streams(Topic));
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

        // timeout_length and the default message expiry count down with the exchange; a manual expiry is capped at what remains.
        [Fact]
        public async Task TimeoutAndExpiryCountDown()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = time };
            TaskCompletionSource advanced = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(ExpiringRequests(advanced.Task), exchangeTimeout: TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(3.5));
            advanced.TrySetResult();
            await broker.WaitForIdleAsync();
            await WaitForAsync(() => tap.Messages.Count == 4);

            Assert.Equal(["d:0:10", "d:1:7", "d:2:7", "c:3:last:7"], tap.Streams(Topic));
            Assert.Equal([10u, 2u, 7u, 7u], tap.Messages.Select(m => m.MessageExpiryInterval));
        }

        [Fact]
        public async Task NonPositiveMessageExpiryFailsTheStream()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(BadExpiryRequests());

            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, (await FaultOf(exchange.Completion)).Kind);
            await WaitForAsync(() => tap.Messages.Count == 2);
            Assert.Equal(["d:0:10", "s:0:10"], tap.Streams(Topic));
            Assert.Equal("500", Property(tap.Messages[1], AkriSystemProperties.Status));
            Assert.Null(Property(tap.Messages[1], AkriSystemProperties.Timestamp));
        }

        // Exchange lifetime, unknown correlation: what an executor does with a message for no exchange it holds.
        [Theory]
        [InlineData("c:0:last:10", null, null, "s:0", "400", false)]
        [InlineData("c:2:last:10", null, null, "s:2", "412", false)]
        [InlineData("c:0:alive:10", null, null, null, null, false)]
        [InlineData("s:0:10", null, 500, null, null, false)]
        [InlineData("s:0:10", null, 499, "s:0", "499", false)]
        [InlineData("d:0", "x", null, "s:0", "400", false)]
        [InlineData("x:0:10", "x", null, "s:0", "400", false)]
        [InlineData("d:0:0", "x", null, "s:0", "400", false)]
        [InlineData("d:0:10", "x", null, null, null, true)]
        [InlineData("d:3:10", "x", null, null, null, true)]
        public async Task ExecutorAnswersUnknownCorrelations(string stream, string? payload, int? status, string? replyStream, string? replyStatus, bool invokesHandler)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, TapResponses);
            int invocations = 0;
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, _, _) =>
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
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();

            await tap.PublishRequestAsync(Guid.NewGuid(), "d:0:10", "x", responseTopic: null);
            await tap.PublishRequestAsync(Guid.NewGuid(), "d:0:10", "x", edit: m => m.CorrelationData = [1, 2, 3]);
            await broker.WaitForIdleAsync();

            Assert.Empty(tap.Messages);
        }

        [Fact]
        public async Task InvokerDiscardsUnknownCorrelations()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"));
            await ReadAllAsync(responses.Entries).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);
            int sent = tap.Messages.Count;

            MqttApplicationMessage stray = StreamHeaderCodec.Create($"clients/invoker/{Topic}", Guid.NewGuid().ToByteArray(), "s:0", 10);
            stray.AddUserProperty(AkriSystemProperties.Status, "499");
            await tap.Client.PublishAsync(stray);
            await broker.WaitForIdleAsync();

            Assert.Equal(sent, tap.Messages.Count);
        }

        // Decision 7: the executor replies to the response topic of the latest request-direction message.
        [Fact]
        public async Task ExecutorRepliesToTheLatestResponseTopic()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "replies/#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await tap.PublishRequestAsync(correlationId, "d:0:10", "a", responseTopic: "replies/first", ts: 1);
            await broker.WaitForIdleAsync();
            await WaitForAsync(() => tap.Messages.Count == 1);
            await tap.PublishRequestAsync(correlationId, "c:1:last:10", responseTopic: "replies/second", ts: 2);
            await WaitForAsync(() => tap.Messages.Count == 2);

            Assert.Equal(["d:0"], tap.Streams("replies/first"));
            Assert.Equal(["c:1:last"], tap.Streams("replies/second"));
        }

        // Disconnection and recovery: after a crash, the shared subscription routes later requests to a replacement executor, which
        // takes the exchange over at the index it receives; under complete delivery it rejects the takeover instead.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReplacementExecutorTakesOverOrRejects(bool strict)
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient firstClient = await broker.ConnectClientAsync("executor1");
            TaskCompletionSource<uint> firstSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<uint> replacementSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using StreamingCommandExecutor<string, string> first = SharedExecutorFor(strict, firstClient, firstSaw);
            await using StreamingCommandExecutor<string, string> replacement = SharedExecutorFor(strict, await broker.ConnectClientAsync("executor2"), replacementSaw);
            await first.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            TaskCompletionSource crashed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("r0", (crashed.Task, "r1")));
            Assert.Equal(0u, await firstSaw.Task.WaitAsync(Wait));
            await firstClient.CrashAndExpireSessionAsync();
            await replacement.StartAsync();
            crashed.TrySetResult();

            if (strict)
            {
                StreamIncompleteException incomplete = Assert.IsType<StreamIncompleteException>(await FaultOf(exchange.Completion));
                Assert.Equal((1u, true), (incomplete.ActualIndex, incomplete.IsRemote));
                Assert.False(replacementSaw.Task.IsCompleted);
            }
            else
            {
                Assert.Equal(1u, await replacementSaw.Task.WaitAsync(Wait));
            }
        }

        // TLA+ repro 2 end to end: the invoker's request stream had closed when its executor crashed; its repeated last reaches a
        // replacement, which answers Incomplete rather than starting a handler with no requests.
        [Fact]
        public async Task OrphanedLastIsAnsweredWithIncomplete()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, TapResponses);
            int invocations = 0;
            await using SharedExecutor replacement = new(new(), await broker.ConnectClientAsync("executor2"))
            {
                OnStreamingCommandReceived = (requests, _, _) =>
                {
                    Interlocked.Increment(ref invocations);
                    return Echo(requests);
                },
            };
            await replacement.StartAsync();

            await tap.PublishRequestAsync(Guid.NewGuid(), "c:1:last:10", ts: 5);
            await broker.WaitForIdleAsync();

            Assert.Equal(0, invocations);
            Assert.Equal(["s:1"], tap.Streams(TapResponses));
            Assert.Equal("412", Property(tap.Messages[0], AkriSystemProperties.Status));
        }

        // `no matching subscribers` on the first request fails the call and leaves nothing behind.
        [Fact]
        public async Task NoExecutorFailsTheFirstRequest()
        {
            InMemoryMqttBroker broker = new();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();

            NoAvailableStreamingExecutorException error = await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(
                () => invoker.InvokeStreamingCommandAsync(Requests("a"), correlationId: correlationId));

            Assert.Equal((AkriMqttErrorKind.MqttError, false), (error.Kind, error.IsRemote));
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            var (responses, _) = await invoker.InvokeStreamingCommandAsync(Requests("a"), correlationId: correlationId);
            Assert.Equal(["echo a"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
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
                OnStreamingCommandReceived = (requests, _, exchange) =>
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
            Assert.False(exchange.IsCanceled);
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
                OnStreamingCommandReceived = (_, _, exchange) =>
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
                OnStreamingCommandReceived = (requests, _, exchange) =>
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

            await (side == "invoker" ? invokerClient : executorClient).TriggerSessionLostAsync();

            IExchangeHandle lost = side == "invoker" ? invokerSide : executorSide;
            AkriMqttException error = await FaultOf(lost.Completion);
            Assert.Equal((AkriMqttErrorKind.MqttError, false), (error.Kind, error.IsRemote));
            Assert.Contains("session", error.Message, StringComparison.OrdinalIgnoreCase);
            await broker.WaitForIdleAsync();
            Assert.Equal(sent, tap.Messages.Count);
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
                OnStreamingCommandReceived = (requests, _, exchange) =>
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
                Assert.True(side.HasTimedOut);
            }

            var (received, streamError) = await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait);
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
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { TimeProvider = time, OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await tap.PublishRequestAsync(correlationId, "c:1:last:10", ts: 1);
            await broker.WaitForIdleAsync();
            time.Advance(TimeSpan.FromSeconds(19));
            await tap.PublishRequestAsync(correlationId, "c:1:last:10", ts: 2);
            await broker.WaitForIdleAsync();
            time.Advance(TimeSpan.FromSeconds(1));
            await tap.PublishRequestAsync(correlationId, "c:1:last:10", ts: 3);
            await broker.WaitForIdleAsync();

            Assert.Equal(["s:1", "s:1"], tap.Streams(TapResponses));
        }

        // Exchange timeout before the first PUBACK: the call reports the timeout. The client cancels the pending publish inline before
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
            await using TokenExecutor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };

            // '+' in the executor's filter matches one level only.
            executor.TopicTokenMap["ex:site"] = callValue;
            await executor.StartAsync();
            await using TokenInvoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            if (defaultValue != null)
            {
                invoker.TopicTokenMap["ex:site"] = defaultValue;
            }

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"), additionalTopicTokenMap: new() { ["ex:site"] = callValue });

            Assert.Equal(["echo a"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.All(tap.Messages, m => Assert.Equal($"tokens/{callValue}", m.Topic));
            Assert.NotEmpty(tap.Messages);

            InMemoryMqttClient probe = await broker.ConnectClientAsync("probe");
            MqttClientPublishResult reach = await probe.PublishAsync(new MqttApplicationMessage($"clients/invoker/tokens/{sameDepthValue}", MqttQualityOfServiceLevel.AtLeastOnce));
            Assert.Equal(sameDepthReach, reach.ReasonCode);
        }

        // The exchange timeout runs on the monotonic clock: a step of the wall clock neither stops sending nor shortens the exchange.
        [Fact]
        public async Task WallClockStepDoesNotShortenTheExchange()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            SteppedClock clock = new();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = clock };
            TaskCompletionSource stepped = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("a", (stepped.Task, "b")), exchangeTimeout: TimeSpan.FromSeconds(5));
            clock.Step = TimeSpan.FromSeconds(11);
            stepped.TrySetResult();

            Assert.Equal(["echo a", "echo b"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
        }

        // Decision 3: the invoker rejects a timeout above 4,294,967 s, and the executor uses that limit in place of a longer one.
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
                OnStreamingCommandReceived = (requests, _, exchange) =>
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

            await tap.PublishRequestAsync(Guid.NewGuid(), "d:0:4294967295", "a", ts: 1);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            time.Advance(TimeSpan.FromSeconds(4_294_966));
            Assert.False(executorSide.Completion.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(executorSide.HasTimedOut);
        }

        // The endpoint lock is never held while an exchange ends: an application TimeProvider that disposes the executor from another
        // thread while a tombstone's timer is created is not blocked.
        [Fact]
        public async Task ExecutorHoldsNoLockWhileAnExchangeEnds()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            HookedClock clock = new();
            Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { TimeProvider = clock, OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            clock.OnFirstTimer = () => Task.Run(() => executor.DisposeAsync().AsTask()).Wait(Wait);

            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:0:last:10", ts: 1);

            await WaitForAsync(() => clock.HookCompleted != null);
            Assert.True(clock.HookCompleted);
            await executor.DisposeAsync();
        }

        // Decision 8: unary and streaming endpoints share one client and overlapping topics without taking each other's messages.
        [Fact]
        public async Task UnaryAndStreamingEndpointsShareAClientAndTopic()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            InMemoryMqttClient invokerClient = await broker.ConnectClientAsync("invoker");
            await using UnaryExecutor unaryExecutor = new(new(), executorClient) { OnCommandReceived = (request, _) => Task.FromResult(new ExtendedResponse<string> { Response = $"unary {request.Request}" }) };
            await using Executor streamingExecutor = new(new(), executorClient) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await unaryExecutor.StartAsync();
            await streamingExecutor.StartAsync();
            await using UnaryInvoker unaryInvoker = new(new(), invokerClient);
            await using Invoker streamingInvoker = new(new(), invokerClient);

            var (responses, exchange) = await streamingInvoker.InvokeStreamingCommandAsync(Requests("a", "b"));
            ExtendedResponse<string> unary = await unaryInvoker.InvokeCommandAsync("c").WaitAsync(Wait);

            Assert.Equal("unary c", unary.Response);
            Assert.Equal(["echo a", "echo b"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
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
            await using Executor executor = new(new(), client) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), client);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a", "b"));

            Assert.Equal(["echo a", "echo b"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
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
                OnStreamingCommandReceived = (requests, _, exchange) =>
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
            Assert.True(disposed.IsCanceled);
            await broker.WaitForIdleAsync();
            Assert.Equal(sent, tap.Messages.Count);
            if (side == "invoker")
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() => invoker.InvokeStreamingCommandAsync(Requests("a")));
                Assert.Equal(AkriMqttErrorKind.Cancellation, (await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait)).Error.Kind);
            }

            await invoker.DisposeAsync();
            await executor.DisposeAsync();
        }

        // Dispose racing an invocation: disposed while it subscribes, the call fails as disposed; disposed after the exchange was
        // registered, it fails as canceled. Either way nothing is sent.
        [Theory]
        [InlineData("subscribe")]
        [InlineData("first request")]
        public async Task DisposeDuringAnInvocationFailsIt(string stage)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            TaskCompletionSource subscribed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), _ => false, new()) { SubscribeGate = stage == "subscribe" ? subscribed.Task : Task.CompletedTask };
            Invoker invoker = new(new(), client);

            Task invocation = invoker.InvokeStreamingCommandAsync(FirstRequestAfter(disposed.Task));
            await invoker.DisposeAsync();
            subscribed.TrySetResult();
            disposed.TrySetResult();

            if (stage == "subscribe")
            {
                await Assert.ThrowsAsync<ObjectDisposedException>(() => invocation.WaitAsync(Wait));
            }
            else
            {
                Assert.Equal(AkriMqttErrorKind.Cancellation, (await Assert.ThrowsAsync<AkriMqttException>(() => invocation.WaitAsync(Wait))).Kind);
            }

            await broker.WaitForIdleAsync();
            Assert.Empty(tap.Messages);
        }

        // Decision Q6: the caller's token covers the call, both while it subscribes and while it waits for the first request; the
        // call then fails with Cancellation (decision 2), as it does for a token canceled before the call.
        [Theory]
        [InlineData("before")]
        [InlineData("subscribe")]
        [InlineData("first request")]
        public async Task CallerTokenCancelsTheCall(string stage)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), _ => false, new()) { SubscribeGate = stage == "subscribe" ? new TaskCompletionSource().Task : Task.CompletedTask };
            await using Invoker invoker = new(new(), client);
            using CancellationTokenSource canceled = new();
            Guid correlationId = Guid.NewGuid();
            if (stage == "before")
            {
                await canceled.CancelAsync();
            }

            Task invocation = invoker.InvokeStreamingCommandAsync(stage == "first request" ? NoFirstRequest() : Requests("a"), correlationId: correlationId, cancellationToken: canceled.Token);
            await canceled.CancelAsync();

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invocation.WaitAsync(Wait));
            Assert.Equal((AkriMqttErrorKind.Cancellation, false), (error.Kind, error.IsRemote));
            Assert.Empty(tap.Messages);
        }

        // Once the first request may have reached the executor, cancelling the call cancels the exchange on both sides.
        [Fact]
        public async Task CallerTokenDuringTheFirstPubackCancelsTheExecutor()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            HeldClient client = new(await broker.ConnectClientAsync("invoker"), m => Property(m, AkriSystemProperties.Stream)!.StartsWith("d:0", StringComparison.Ordinal), new());
            await using Invoker invoker = new(new(), client);
            using CancellationTokenSource canceled = new();

            Task call = invoker.InvokeStreamingCommandAsync(Requests("a"), exchangeTimeout: TimeSpan.FromHours(1), cancellationToken: canceled.Token);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await canceled.CancelAsync();

            Assert.Equal(AkriMqttErrorKind.Cancellation, (await Assert.ThrowsAsync<AkriMqttException>(() => call.WaitAsync(Wait))).Kind);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            client.Release.TrySetResult();
        }

        // Once the first request has been waited for, nothing of the canceled call is left behind: its correlation can be used again.
        [Fact]
        public async Task CanceledCallLeavesNothingBehind()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            using CancellationTokenSource canceled = new();
            Guid correlationId = Guid.NewGuid();

            Task invocation = invoker.InvokeStreamingCommandAsync(NoFirstRequest(), correlationId: correlationId, cancellationToken: canceled.Token);
            await canceled.CancelAsync();
            await Assert.ThrowsAsync<AkriMqttException>(() => invocation.WaitAsync(Wait));

            await invoker.InvokeStreamingCommandAsync(Requests("a"), correlationId: correlationId).WaitAsync(Wait);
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
                OnStreamingCommandReceived = (requests, _, exchange) =>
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
                Assert.Equal(["echo still flowing"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
                await exchange.Completion.WaitAsync(Wait);
            }
            finally
            {
                release.Set();
            }
        }

        private static StreamingCommandExecutor<string, string> SharedExecutorFor(bool strict, IMqttPubSubClient client, TaskCompletionSource<uint> firstIndex)
        {
            Func<IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>>, RequestStreamMetadata, IExchangeHandle, IAsyncEnumerable<StreamingExtendedResponse<string>>> handler =
                (requests, _, _) => RecordFirstIndex(requests, firstIndex);
            return strict
                ? new SharedStrictExecutor(new(), client) { OnStreamingCommandReceived = handler }
                : new SharedExecutor(new(), client) { OnStreamingCommandReceived = handler };
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> RecordFirstIndex(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests, TaskCompletionSource<uint> firstIndex)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                firstIndex.TrySetResult(request.Metadata.Index);
            }

            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> RespondAfter(Task gate)
        {
            yield return new("before");
            await gate;
            yield return new("after");
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> ExpiringRequests(Task advanced)
        {
            yield return new("r0");
            await advanced;
            yield return new("r1") { MessageExpiry = TimeSpan.FromSeconds(1.2) };
            yield return new("r2") { MessageExpiry = TimeSpan.FromMinutes(1) };
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> BadExpiryRequests()
        {
            yield return new("r0");
            await Task.Yield();
            yield return new("r1") { MessageExpiry = TimeSpan.Zero };
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> FirstRequestAfter(Task gate)
        {
            await gate;
            yield return new("r0");
        }

        // Waits for its first request until the exchange token is canceled.
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> NoFirstRequest([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return new("never");
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> FailAfterFirst()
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
