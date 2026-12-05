// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // End-to-end smoke tests of the production StreamingCommandInvoker and StreamingCommandExecutor over the in-memory broker.
    public class StreamingEndToEndSmokeTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

        [CommandTopic("smoke/{executorId}/echo")]
        private sealed class EchoInvoker(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandInvoker<string, string>(context, client, "echo", new StringSerializer());

        [CommandTopic("smoke/{executorId}/echo")]
        private sealed class EchoExecutor(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandExecutor<string, string>(context, client, "echo", new StringSerializer());

        [CommandTopic("smoke/backfill")]
        [CompleteDelivery]
        private sealed class BackfillInvoker(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandInvoker<string, string>(context, client, "backfill", new StringSerializer());

        [CommandTopic("smoke/backfill")]
        [CompleteDelivery]
        private sealed class BackfillExecutor(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandExecutor<string, string>(context, client, "backfill", new StringSerializer());

        [Fact]
        public async Task BidirectionalStreamsFlowBothWaysAndCompleteGracefully()
        {
            await using Harness harness = await Harness.CreateAsync();
            TaskCompletionSource<RequestStreamMetadata> requestMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
            List<uint> requestIndexes = [];

            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, metadata, _) =>
                {
                    requestMetadata.TrySetResult(metadata);
                    return Echo(requests, requestIndexes);
                },
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            Guid correlationId = Guid.NewGuid();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(
                Requests("a", "b", "c"),
                new Dictionary<string, string> { ["executorId"] = "exec-1" },
                correlationId: correlationId);

            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(["echo a", "echo b", "echo c"], received.Select(r => r.Payload));
            Assert.Equal([0u, 1u, 2u], received.Select(r => r.Metadata.Index));
            Assert.All(received, r => Assert.NotNull(r.Metadata.Timestamp));

            // The stamps come from the application clock, which sending them advanced.
            Assert.All(received, r => Assert.True(harness.Context.ApplicationHlc.CompareTo(r.Metadata.Timestamp!) >= 0));
            Assert.Equal([0u, 1u, 2u], requestIndexes);

            ResponseStreamMetadata responseMetadata = await responses.StreamMetadata.WaitAsync(Wait);
            Assert.Equal("text/plain", responseMetadata.ContentType);
            Assert.Equal(MqttPayloadFormatIndicator.CharacterData, responseMetadata.PayloadFormatIndicator);

            RequestStreamMetadata metadata = await requestMetadata.Task.WaitAsync(Wait);
            Assert.Equal(correlationId, metadata.CorrelationId);
            Assert.Equal("invoker", metadata.InvokerClientId);
            Assert.Equal("invoker", metadata.Partition);
            Assert.Equal("exec-1", metadata.TopicTokens["executorId"]);
            Assert.Equal("text/plain", metadata.ContentType);

            Assert.False(exchange.IsCanceled);
            Assert.False(exchange.HasTimedOut);
            Assert.False(exchange.CancellationToken.IsCancellationRequested);
        }

        [Fact]
        public async Task ConcurrentExchangesOnOneInvokerAndExecutorStayIndependent()
        {
            await using Harness harness = await Harness.CreateAsync();
            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => Echo(requests, null),
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "exec-1";

            IEnumerable<Task<List<string>>> runs = Enumerable.Range(0, 5).Select(async i =>
            {
                (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                    await invoker.InvokeStreamingCommandAsync(Requests($"{i}-x", $"{i}-y"));
                List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
                await exchange.Completion.WaitAsync(Wait);
                return received.Select(r => r.Payload).ToList();
            });

            List<string>[] results = await Task.WhenAll(runs);
            for (int i = 0; i < results.Length; i++)
            {
                Assert.Equal([$"echo {i}-x", $"echo {i}-y"], results[i]);
            }
        }

        [Fact]
        public async Task EmptyResponseStreamCompletesWithoutContentType()
        {
            await using Harness harness = await Harness.CreateAsync();
            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => NoResponses(requests),
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "exec-1";
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(Requests("range"));

            Assert.Empty(await ReadAllAsync(responses.Entries));
            await exchange.Completion.WaitAsync(Wait);

            ResponseStreamMetadata metadata = await responses.StreamMetadata.WaitAsync(Wait);
            Assert.Null(metadata.ContentType);
            Assert.Equal(MqttPayloadFormatIndicator.Unspecified, metadata.PayloadFormatIndicator);
        }

        [Fact]
        public async Task CompleteDeliveryRequiresCompleteStreamsOnBothSides()
        {
            await using Harness harness = await Harness.CreateAsync();

            AkriMqttException invokerError = Assert.Throws<AkriMqttException>(() => new BackfillInvoker(harness.Context, harness.InvokerClient) { RequireCompleteStream = false });
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, invokerError.Kind);
            Assert.True(invokerError.IsShallow);
            Assert.Equal(nameof(StreamingCommandInvoker<string, string>.RequireCompleteStream), invokerError.PropertyName);

            AkriMqttException executorError = Assert.Throws<AkriMqttException>(() => new BackfillExecutor(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => NoResponses(requests),
                RequireCompleteStream = false,
            });
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, executorError.Kind);
            Assert.True(executorError.IsShallow);

            await using BackfillExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => Records(requests, 5),
            };
            Assert.True(executor.RequireCompleteStream);
            await executor.StartAsync();

            await using BackfillInvoker invoker = new(harness.Context, harness.InvokerClient);
            Assert.True(invoker.RequireCompleteStream);

            List<string> received = [];
            await foreach (string record in invoker.ExecuteStreamingAsync("boiler-7"))
            {
                received.Add(record);
            }

            Assert.Equal(Enumerable.Range(0, 5).Select(i => $"record {i}"), received);
        }

        [Fact]
        public async Task InvokerCancellationEndsBothSidesAndCarriesTheReason()
        {
            await using Harness harness = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Ticks(exchange.CancellationToken);
                },
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "exec-1";
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(Requests("go"));

            await using (IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator())
            {
                Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            }

            await exchange.CancelAsync(new Dictionary<string, string> { ["reason"] = "enough" }).WaitAsync(Wait);

            Assert.True(exchange.IsCanceled);
            Assert.True(exchange.CancellationToken.IsCancellationRequested);
            Assert.True(exchange.Completion.IsCanceled);

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.True(executorSide.IsCanceled);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
            Assert.Equal("enough", executorSide.GetCancellationRequestUserProperties()?["reason"]);
        }

        [Fact]
        public async Task CancelRejectsReservedUserPropertyNames()
        {
            await using Harness harness = await Harness.CreateAsync();
            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (_, _, exchange) => Ticks(exchange.CancellationToken),
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "exec-1";
            (_, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(Requests("go"));

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => exchange.CancelAsync(new Dictionary<string, string> { ["__stat"] = "x" }));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, error.Kind);
            Assert.False(exchange.IsCanceled);
            Assert.Throws<InvalidOperationException>(() => exchange.LivenessMode = LivenessMode.ReportedProgress);

            await exchange.CancelAsync().WaitAsync(Wait);
        }

        [Fact]
        public async Task ExecuteStreamingAsyncReturnsThePayloadsOfASingleRequest()
        {
            await using Harness harness = await Harness.CreateAsync();
            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => Records(requests, 4),
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "exec-1";

            List<string> received = [];
            await foreach (string item in invoker.ExecuteStreamingAsync("tag"))
            {
                received.Add(item);
            }

            Assert.Equal(["record 0", "record 1", "record 2", "record 3"], received);
        }

        [Fact]
        public async Task ExecuteStreamingBatchedAsyncPullsBatchesWithoutOverflow()
        {
            const int batchSize = 3;
            const int total = 10;
            await using Harness harness = await Harness.CreateAsync();
            List<string> batchRequests = [];

            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => AnswerBatches(requests, total, batchRequests),
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient) { StreamBufferLimit = batchSize };
            invoker.TopicTokenMap["executorId"] = "exec-1";

            List<string> received = [];
            await foreach (string item in invoker.ExecuteStreamingBatchedAsync((batch, size) => $"{batch}:{size}", batchSize))
            {
                received.Add(item);
                await Task.Delay(5);
            }

            Assert.Equal(Enumerable.Range(0, total).Select(i => $"item {i}"), received);
            Assert.Equal(["0:3", "1:3", "2:3", "3:3"], batchRequests.Take(4));

            // An invalid batch size fails the call itself, before anything is enumerated.
            Assert.Throws<AkriMqttException>(() => invoker.ExecuteStreamingBatchedAsync((batch, size) => $"{batch}:{size}", batchSize + 1));
        }

        [Fact]
        public async Task InvocationWithoutAnExecutorFailsWithNoAvailableStreamingExecutor()
        {
            await using Harness harness = await Harness.CreateAsync();
            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "nobody";

            await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(() => invoker.InvokeStreamingCommandAsync(Requests("hello")));

            AkriMqttException empty = await Assert.ThrowsAsync<AkriMqttException>(() => invoker.InvokeStreamingCommandAsync(Requests()));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, empty.Kind);
            Assert.True(empty.IsShallow);
        }

        [Fact]
        public async Task ExecutorAtItsExchangeLimitAnswersBusy()
        {
            await using Harness harness = await Harness.CreateAsync();
            TaskCompletionSource releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int handlerCalls = 0;

            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                MaxConcurrentExchanges = 1,
                OnStreamingCommandReceived = (requests, _, _) =>
                    Interlocked.Increment(ref handlerCalls) == 1 ? EchoAfter(releaseFirst.Task, requests) : Echo(requests, null),
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient);
            invoker.TopicTokenMap["executorId"] = "exec-1";
            (IResponseStream<StreamingExtendedResponse<string>> first, IExchangeHandle firstExchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"));

            // The executor already runs one exchange, so it refuses the next one without invoking its handler.
            NoAvailableStreamingExecutorException busy = await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(async () =>
            {
                (IResponseStream<StreamingExtendedResponse<string>> second, _) = await invoker.InvokeStreamingCommandAsync(Requests("b"));
                await ReadAllAsync(second.Entries);
            });
            Assert.True(busy.IsRemote);

            // Once the first exchange ends, it no longer counts against the limit.
            releaseFirst.SetResult();
            Assert.Equal(["echo a"], (await ReadAllAsync(first.Entries)).Select(r => r.Payload));
            await firstExchange.Completion.WaitAsync(Wait);
            (IResponseStream<StreamingExtendedResponse<string>> third, _) = await invoker.InvokeStreamingCommandAsync(Requests("c"));
            Assert.Equal(["echo c"], (await ReadAllAsync(third.Entries)).Select(r => r.Payload));
            Assert.Equal(2, Volatile.Read(ref handlerCalls));
        }

        [Fact]
        public async Task MaximumExchangeTimeoutAndLivenessIntervalWorkOnBothSides()
        {
            TimeSpan max = TimeSpan.FromSeconds(StreamHeaderCodec.MaxIntervalSeconds);
            ManualTimeProvider time = new();
            await using Harness harness = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using EchoExecutor executor = new(harness.Context, harness.ExecutorClient)
            {
                TimeProvider = time,
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests, null);
                },
            };
            executor.TopicTokenMap["executorId"] = "exec-1";
            await executor.StartAsync();

            await using EchoInvoker invoker = new(harness.Context, harness.InvokerClient) { TimeProvider = time };
            invoker.TopicTokenMap["executorId"] = "exec-1";
            AkriMqttException tooLong = await Assert.ThrowsAsync<AkriMqttException>(
                () => invoker.InvokeStreamingCommandAsync(Requests("a"), exchangeTimeout: max + TimeSpan.FromSeconds(1)));
            Assert.True(tooLong.IsShallow);

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("a", "b"), exchangeTimeout: max, livenessInterval: max);

            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await executorSide.Completion.WaitAsync(Wait);

            Assert.Equal(["echo a", "echo b"], received.Select(r => r.Payload));
            Assert.False(exchange.HasTimedOut);
            Assert.False(executorSide.HasTimedOut);

            // Both tombstones are evicted and every timer is released.
            time.Advance((max * 2) + TimeSpan.FromSeconds(1));
            using CancellationTokenSource timeout = new(Wait);
            while (time.LiveTimerCount > 0)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        [Fact]
        public async Task DisposeRacingTheExchangeTimeoutAlwaysEndsTheExchange()
        {
            await using Harness harness = await Harness.CreateAsync();
            ManualTimeProvider time = new();
            TimeSpan exchangeTimeout = TimeSpan.FromSeconds(10);

            ExchangeHandle<string, string, StreamingExtendedResponse<string>> timedOut = NewInvokerHandle(harness, exchangeTimeout, time);
            time.Advance(exchangeTimeout);
            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => timedOut.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.Timeout, error.Kind);
            Assert.True(timedOut.HasTimedOut);
            Assert.True(timedOut.CancellationToken.IsCancellationRequested);
            timedOut.Dispose();

            // Whichever of the timeout and the disposal ends the exchange, Completion resolves with an error and the token fires.
            for (int i = 0; i < 50; i++)
            {
                ExchangeHandle<string, string, StreamingExtendedResponse<string>> racingHandle = NewInvokerHandle(harness, exchangeTimeout, time);
                _ = racingHandle.CancellationToken.Register(() => Thread.SpinWait(1000));

                Task advance = Task.Run(() => time.Advance(exchangeTimeout));
                Task dispose = Task.Run(racingHandle.Dispose);

                await Task.WhenAll(advance, dispose).WaitAsync(Wait);
                await Assert.ThrowsAsync<AkriMqttException>(() => racingHandle.Completion.WaitAsync(Wait));
                Assert.True(racingHandle.CancellationToken.IsCancellationRequested);
            }
        }

        [Fact]
        public async Task EndingAnExchangeDoesNotWaitForApplicationCancellationCallbacks()
        {
            await using Harness harness = await Harness.CreateAsync();
            ExchangeHandle<string, string, StreamingExtendedResponse<string>> handle = NewInvokerHandle(harness, TimeSpan.FromSeconds(10), TimeProvider.System);
            using ManualResetEventSlim release = new();
            TaskCompletionSource callbackStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = handle.CancellationToken.Register(() =>
            {
                callbackStarted.TrySetResult();
                release.Wait(Wait);
            });

            try
            {
                // A protocol violation ends the exchange on the thread that received the message: in production, the MQTT
                // client's receive loop, which a slow callback must not hold up.
                Task receive = Task.Run(() => handle.ReceiveViolation(new StreamProtocolViolation(StreamStatusCode.BadRequest, 0, "test violation")));

                await receive.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(handle.CancellationToken.IsCancellationRequested);
                await callbackStarted.Task.WaitAsync(Wait);
            }
            finally
            {
                release.Set();
                handle.Dispose();
            }
        }

        private static ExchangeHandle<string, string, StreamingExtendedResponse<string>> NewInvokerHandle(Harness harness, TimeSpan exchangeTimeout, TimeProvider time) =>
            new(
                new ExchangeHandleOptions
                {
                    MqttClient = harness.InvokerClient,
                    ApplicationContext = harness.Context,
                    Serializer = new StringSerializer(),
                    CommandName = "race",
                    IsExecutor = false,
                    Route = new StreamRoute("smoke/race", Guid.NewGuid(), "clients/invoker/smoke/race", Partition: "invoker", SourceId: "invoker"),
                    ExchangeTimeout = exchangeTimeout,
                    StreamBufferLimit = 10,
                    TimeProvider = time,
                },
                static (payload, metadata, _) => new StreamingExtendedResponse<string>(payload, metadata),
                static _ => { });

        private static async Task<List<T>> ReadAllAsync<T>(IAsyncEnumerable<T> entries)
        {
            List<T> received = [];
            using CancellationTokenSource timeout = new(Wait);
            await foreach (T entry in entries.WithCancellation(timeout.Token))
            {
                received.Add(entry);
            }

            return received;
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> Requests(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                await Task.Yield();
                yield return new StreamingExtendedRequest<string>(payload);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Echo(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests, List<uint>? indexes)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                indexes?.Add(request.Metadata.Index);
                yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoAfter(Task gate, IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            await gate;
            await foreach (StreamingExtendedResponse<string> response in Echo(requests, null))
            {
                yield return response;
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> NoResponses(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> _ in requests)
            {
            }

            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Records(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests, int count)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> _ in requests)
            {
            }

            for (int i = 0; i < count; i++)
            {
                yield return new StreamingExtendedResponse<string>($"record {i}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Ticks([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (int i = 0; ; i++)
            {
                yield return new StreamingExtendedResponse<string>($"tick {i}");
                await Task.Delay(20, cancellationToken);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> AnswerBatches(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            int total,
            List<string> batchRequests)
        {
            int next = 0;
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                batchRequests.Add(request.Payload);
                int size = int.Parse(request.Payload.Split(':')[1]);
                for (int i = 0; i < size && next < total; i++)
                {
                    yield return new StreamingExtendedResponse<string>($"item {next++}");
                }

                if (next >= total)
                {
                    yield break;
                }
            }
        }

        private sealed class Harness : IAsyncDisposable
        {
            private Harness(ApplicationContext context, InMemoryMqttClient invokerClient, InMemoryMqttClient executorClient)
            {
                Context = context;
                InvokerClient = invokerClient;
                ExecutorClient = executorClient;
            }

            public ApplicationContext Context { get; }

            public InMemoryMqttClient InvokerClient { get; }

            public InMemoryMqttClient ExecutorClient { get; }

            public static async Task<Harness> CreateAsync()
            {
                InMemoryMqttBroker broker = new();
                return new Harness(new ApplicationContext(), await broker.ConnectClientAsync("invoker"), await broker.ConnectClientAsync("executor"));
            }

            public async ValueTask DisposeAsync()
            {
                await InvokerClient.DisposeAsync();
                await ExecutorClient.DisposeAsync();
                await Context.DisposeAsync();
            }
        }

        private sealed class StringSerializer : IPayloadSerializer
        {
            public SerializedPayloadContext ToBytes<T>(T? payload)
                where T : class =>
                new(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload as string ?? string.Empty)), "text/plain", MqttPayloadFormatIndicator.CharacterData);

            public T FromBytes<T>(ReadOnlySequence<byte> payload, string? contentType, MqttPayloadFormatIndicator payloadFormatIndicator)
                where T : class =>
                (T)(object)Encoding.UTF8.GetString(payload.ToArray());
        }
    }
}
