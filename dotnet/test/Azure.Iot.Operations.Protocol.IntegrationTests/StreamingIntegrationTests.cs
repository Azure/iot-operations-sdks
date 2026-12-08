// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Azure.Iot.Operations.Mqtt.Session;
using Azure.Iot.Operations.Protocol.Streaming;
using TestEnvoys;

namespace Azure.Iot.Operations.Protocol.IntegrationTests
{
    public partial class StreamingIntegrationTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        // Shared across all tests in this file; each test uses a unique correlation ID.
        private readonly ConcurrentDictionary<Guid, List<ReceivedStreamingExtendedRequest<string>>> _receivedRequests = new();
        private readonly ConcurrentDictionary<Guid, List<StreamingExtendedResponse<string>>> _sentResponses = new();

        [CommandTopic("rpc/streaming/integration/echo")]
        internal sealed class StringStreamingCommandInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "echo", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/integration/echo")]
        internal sealed class EchoStringStreamingCommandExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "echo", new Utf8JsonSerializer());

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task StreamRequestsAndResponsesInSerial(bool multipleRequests, bool multipleResponses)
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            int requestCount = multipleRequests ? 3 : 1;
            int responseCount = multipleResponses ? 3 : 1;

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, metadata, exchange) => SerialHandler(requests, metadata, responseCount, manualAcks: false, exchange.CancellationToken),
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            Guid correlationId = Guid.NewGuid();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(requestCount), correlationId: correlationId);

            List<StreamingExtendedResponse<string>> receivedResponses = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.True(_receivedRequests.TryGetValue(correlationId, out var receivedRequests), "Executor did not receive any requests");
            Assert.Equal(requestCount, receivedRequests.Count);
            for (int i = 0; i < requestCount; i++)
            {
                Assert.Equal($"Message {i}", receivedRequests[i].Payload);
                Assert.Equal((uint)i, receivedRequests[i].Metadata.Index);
            }

            Assert.True(_sentResponses.TryGetValue(correlationId, out var sentResponses), "Executor did not send any responses");
            Assert.Equal(responseCount, receivedResponses.Count);
            Assert.Equal(sentResponses.Count, receivedResponses.Count);
            for (int i = 0; i < receivedResponses.Count; i++)
            {
                Assert.Equal(sentResponses[i].Payload, receivedResponses[i].Payload);
                Assert.Equal((uint)i, receivedResponses[i].Metadata.Index);
            }
        }

        [Fact]
        public async Task InvokerCanCancelWhileStreamingRequests()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return DrainRequests(requests);
                },
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(GetStuckStringRequestStream());

            Dictionary<string, string> cancellationCustomUserProperties = new()
            {
                { "someUserPropertyKey", "someUserPropertyValue" },
            };

            await exchange.CancelAsync(cancellationCustomUserProperties).WaitAsync(Wait);
            Assert.True(exchange.IsCanceled);

            // The executor observes the cancellation through its exchange handle, whether or not its response stream was
            // ever enumerated before the exchange ended.
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.True(executorSide.IsCanceled);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);

            Dictionary<string, string>? receivedUserProperties = executorSide.GetCancellationRequestUserProperties();
            Assert.NotNull(receivedUserProperties);
            Assert.Equal("someUserPropertyValue", receivedUserProperties["someUserPropertyKey"]);
        }

        [Fact]
        public async Task InvokerCanCancelWhileStreamingResponses()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return EndlessResponses(exchange.CancellationToken);
                },
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(1));

            await foreach (var response in responses.Entries)
            {
                Dictionary<string, string> cancellationCustomUserProperties = new()
                {
                    { "someUserPropertyKey", "someUserPropertyValue" },
                };

                await exchange.CancelAsync(cancellationCustomUserProperties).WaitAsync(Wait);
                break;
            }

            Assert.True(exchange.IsCanceled);

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
            Assert.Equal("someUserPropertyValue", executorSide.GetCancellationRequestUserProperties()?["someUserPropertyKey"]);
        }

        [Fact]
        public async Task ExecutorCanCancelWhileStreamingRequests()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = HandlerThatCancelsWhileStreamingRequests,
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStuckStringRequestStream(), exchangeTimeout: TimeSpan.FromMinutes(1));

            AkriMqttException cancellation = await Assert.ThrowsAsync<AkriMqttException>(() => ReadAllAsync(responses.Entries));
            Assert.Equal(AkriMqttErrorKind.Cancellation, cancellation.Kind);
            Assert.True(cancellation.IsRemote);
            Assert.True(exchange.IsCanceled);
            Assert.True(exchange.CancellationToken.IsCancellationRequested);

            Dictionary<string, string>? cancellationRequestUserProperties = exchange.GetCancellationRequestUserProperties();
            Assert.NotNull(cancellationRequestUserProperties);
            Assert.Equal("requestTimedOut", cancellationRequestUserProperties["reason"]);
        }

        [Fact]
        public async Task ExecutorCanCancelWhileStreamingResponses()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = HandlerThatCancelsWhileStreamingResponses,
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(1));

            List<string> received = new();
            AkriMqttException cancellation = await Assert.ThrowsAsync<AkriMqttException>(async () =>
            {
                await foreach (var response in responses.Entries)
                {
                    received.Add(response.Payload);
                }
            });

            Assert.Equal(AkriMqttErrorKind.Cancellation, cancellation.Kind);
            Assert.Equal(3, received.Count);
            Assert.True(exchange.CancellationToken.IsCancellationRequested);
            Assert.Equal("someUserPropertyValue", exchange.GetCancellationRequestUserProperties()?["someUserPropertyKey"]);
        }

        // The executor answers each request with a response, and the invoker sends request n only after it received response n-1.
        [Fact]
        public async Task CanStreamRequestsAndResponsesSimultaneously()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, metadata, _) => ParallelHandlerEchoResponses(requests, metadata),
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            TaskCompletionSource tcs1 = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource tcs2 = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource tcs3 = new(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs1.TrySetResult(); // The first request goes out at once.

            Guid correlationId = Guid.NewGuid();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStreamWithDelay(tcs1, tcs2, tcs3), correlationId: correlationId);

            List<StreamingExtendedResponse<string>> receivedResponses = new();
            await foreach (StreamingExtendedResponse<string> response in responses.Entries)
            {
                receivedResponses.Add(response);

                if (response.Metadata.Index == 0)
                {
                    tcs2.TrySetResult();
                }

                if (response.Metadata.Index == 1)
                {
                    tcs3.TrySetResult();
                }
            }

            await exchange.Completion.WaitAsync(Wait);
            Assert.True(_receivedRequests.TryGetValue(correlationId, out var receivedRequests), "Executor did not receive any requests");

            Assert.Equal(3, receivedResponses.Count);
            Assert.Equal(receivedResponses.Count, receivedRequests.Count);
            for (int i = 0; i < receivedResponses.Count; i++)
            {
                Assert.Equal(receivedRequests[i].Payload, receivedResponses[i].Payload);
            }
        }

        [Fact]
        public async Task CanAddUserPropertiesToSpecificMessagesInRequestAndResponseStreams()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _, _) => EchoUserProperties(requests),
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetRequestStreamWithUserProperties(3));

            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(3, received.Count);
            for (int i = 0; i < received.Count; i++)
            {
                Assert.Equal($"request {i}", received[i].Metadata.UserData["requestProperty"]);
                Assert.Equal($"response {i}", received[i].Metadata.UserData["responseProperty"]);
            }
        }

        // Decision Q6: the invocation's token covers the call until it returns, including the wait for the first request; afterwards
        // the exchange is canceled through its handle (InvokerCanCancelWhileStreamingRequests and ...Responses).
        [Fact]
        public async Task CanCancelFromInvokerSideWithCancellationToken()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return EndlessResponses(exchange.CancellationToken);
                },
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            using CancellationTokenSource cts = new();
            Task invocation = invoker.InvokeStreamingCommandAsync(GetStringRequestStreamAfterDelay(), cancellationToken: cts.Token);
            await cts.CancelAsync();

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invocation.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.Cancellation, error.Kind);
            Assert.False(executorExchange.Task.IsCompleted);
        }

        // In cases where the IAsyncEnumerable isn't sure if a given entry will be the last, users can "escape" by using the keyword
        // "yield break" to signal the IAsyncEnumerable has ended without providing a fully-fledged final entry
        [Fact]
        public async Task InvokerCanCompleteRequestStreamWithYieldBreak()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, metadata, _) => ParallelHandlerEchoResponses(requests, metadata),
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStreamWithYieldBreak());

            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(Enumerable.Range(0, 6).Select(i => $"Message {i}"), received.Select(r => r.Payload));
        }

        // See 'InvokerCanCompleteRequestStreamWithYieldBreak' but on the executor side
        [Fact]
        public async Task ExecutorCanCompleteResponseStreamWithYieldBreak()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) => HandlerWithYieldBreakAfterFirstResponse(requests, exchange.CancellationToken),
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(3));

            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(["Message 0"], received.Select(r => r.Payload));
        }

        [Fact]
        public async Task ExecutorCanDelayAcknowledgements()
        {
            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using EchoStringStreamingCommandExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, metadata, exchange) => SerialHandler(requests, metadata, 3, manualAcks: true, exchange.CancellationToken),
                AutomaticallyAcknowledgeRequests = false,
            };

            await executor.StartAsync();

            await using StringStreamingCommandInvoker invoker = new(new(), invokerMqttClient);

            Guid correlationId = Guid.NewGuid();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(3), correlationId: correlationId);

            // The invoker always auto-acknowledges responses; just consume the stream.
            Assert.Equal(3, (await ReadAllAsync(responses.Entries)).Count);
            await exchange.Completion.WaitAsync(Wait);
            Assert.Equal(3, _receivedRequests[correlationId].Count);
        }

        private static async Task<List<T>> ReadAllAsync<T>(IAsyncEnumerable<T> entries)
        {
            List<T> received = new();
            using CancellationTokenSource timeout = new(Wait);
            await foreach (T entry in entries.WithCancellation(timeout.Token))
            {
                received.Add(entry);
            }

            return received;
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetStringRequestStream(int requestCount)
        {
            for (int i = 0; i < requestCount; i++)
            {
                await Task.Delay(TimeSpan.FromMicroseconds(1)); // Simulate asynchronous work
                yield return new($"Message {i}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetRequestStreamWithUserProperties(int requestCount)
        {
            for (int i = 0; i < requestCount; i++)
            {
                await Task.Yield();
                yield return new($"Message {i}", new StreamMessageMetadata { UserData = new() { ["requestProperty"] = $"request {i}" } });
            }
        }

        // Sends one request after each provided TCS is triggered, for scenarios like "only send a request once a response has been received".
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetStringRequestStreamWithDelay(params TaskCompletionSource[] delays)
        {
            int index = 0;
            foreach (TaskCompletionSource delay in delays)
            {
                await delay.Task.WaitAsync(Wait);
                yield return new($"Message {index++}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> GetStringResponseStream(int responseCount, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (int i = 0; i < responseCount; i++)
            {
                await Task.Delay(TimeSpan.FromMicroseconds(1), cancellationToken); // Simulate asynchronous work
                yield return new($"Message {i}");
            }
        }

        // A request stream that is slow to produce its first entry.
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetStringRequestStreamAfterDelay([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(TimeSpan.FromHours(1), cancellationToken);
            yield return new("Message 0");
        }

        // A request stream whose first entry goes out, after which it is stuck.
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetStuckStringRequestStream([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (int i = 0; i <= 10; i++)
            {
                yield return new($"Message {i}");
                await Task.Delay(TimeSpan.FromHours(1), cancellationToken);
            }
        }

        // Simulates a request stream that decides between entries to close gracefully.
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetStringRequestStreamWithYieldBreak()
        {
            for (int i = 0; true; i++)
            {
                await Task.Delay(TimeSpan.FromMicroseconds(1)); // Simulate asynchronous work

                if (i > 5)
                {
                    yield break;
                }

                yield return new($"Message {i}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EndlessResponses([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            for (int i = 0; ; i++)
            {
                yield return new($"Response {i}");
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
        }

        private async IAsyncEnumerable<StreamingExtendedResponse<string>> SerialHandler(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            RequestStreamMetadata streamMetadata,
            int responseCount,
            bool manualAcks,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await SaveReceivedRequests(requests, streamMetadata, manualAcks, cancellationToken);

            await foreach (var response in GetStringResponseStream(responseCount, cancellationToken))
            {
                _sentResponses.GetOrAdd(streamMetadata.CorrelationId, _ => new()).Add(response);
                yield return response;
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> DrainRequests(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            try
            {
                await foreach (var request in requests)
                {
                }
            }
            catch (AkriMqttException ex) when (ex.Kind == AkriMqttErrorKind.Cancellation)
            {
                // The invoker canceled the exchange while it streamed requests.
            }

            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> HandlerWithYieldBreakAfterFirstResponse(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var request in requests.WithCancellation(cancellationToken))
            {
            }

            await foreach (var response in GetStringResponseStream(3, cancellationToken))
            {
                yield return response;
                yield break; // Break after sending the first response
            }
        }

        private async IAsyncEnumerable<StreamingExtendedResponse<string>> ParallelHandlerEchoResponses(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            RequestStreamMetadata streamMetadata)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                _receivedRequests.GetOrAdd(streamMetadata.CorrelationId, _ => new()).Add(request);
                yield return new(request.Payload);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoUserProperties(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            int index = 0;
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                yield return new(request.Payload, new StreamMessageMetadata
                {
                    UserData = new()
                    {
                        ["requestProperty"] = request.Metadata.UserData["requestProperty"],
                        ["responseProperty"] = $"response {index++}",
                    },
                });
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> HandlerThatCancelsWhileStreamingRequests(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            RequestStreamMetadata streamMetadata,
            IExchangeHandle exchange)
        {
            using CancellationTokenSource requestTimeout = new(TimeSpan.FromSeconds(1));
            await using IAsyncEnumerator<ReceivedStreamingExtendedRequest<string>> enumerator = requests.GetAsyncEnumerator(requestTimeout.Token);

            while (true)
            {
                bool moved;
                try
                {
                    moved = await enumerator.MoveNextAsync();
                }
                catch (OperationCanceledException)
                {
                    // Timing out while waiting for a request, the executor decides to cancel the exchange.
                    moved = false;
                    await exchange.CancelAsync(new Dictionary<string, string> { ["reason"] = "requestTimedOut" });
                }

                if (!moved)
                {
                    yield break;
                }

                yield return new(enumerator.Current.Payload);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> HandlerThatCancelsWhileStreamingResponses(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            RequestStreamMetadata streamMetadata,
            IExchangeHandle exchange)
        {
            await foreach (var request in requests)
            {
            }

            for (int responseCount = 0; responseCount < 5; responseCount++)
            {
                if (responseCount == 3)
                {
                    Dictionary<string, string> cancellationCustomUserProperties = new()
                    {
                        { "someUserPropertyKey", "someUserPropertyValue" },
                    };

                    await exchange.CancelAsync(cancellationCustomUserProperties);
                    yield break;
                }

                yield return new StreamingExtendedResponse<string>("some response");
            }
        }

        private async Task SaveReceivedRequests(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            RequestStreamMetadata streamMetadata,
            bool manualAcks,
            CancellationToken cancellationToken)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(cancellationToken))
            {
                _receivedRequests.GetOrAdd(streamMetadata.CorrelationId, _ => new()).Add(request);

                if (manualAcks)
                {
                    await request.AcknowledgeAsync(cancellationToken);
                }
            }
        }
    }
}
