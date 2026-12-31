// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.StreamingKit;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // End-to-end exchanges through the public API on the in-memory broker.
    public class StreamingExchangeTests
    {
        [Fact]
        public async Task RequestsAndResponsesFlowWithIndexTimestampsAndMetadata()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<ExchangeMetadata> executorMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorMetadata.TrySetResult(exchange.Metadata);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(UserDataRequests("a", "b", "c"));
            List<StreamEntry<string>> received = await ReadAllAsync(responses).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(["echo a", "echo b", "echo c"], received.Select(r => r.Payload));
            Assert.Equal([0u, 1u, 2u], received.Select(r => r.Metadata.Index));
            Assert.Equal(["a", "b", "c"], received.Select(r => r.Metadata.UserData["key"]));
            for (int i = 1; i < received.Count; i++)
            {
                Assert.True(received[i].Metadata.Timestamp!.CompareTo(received[i - 1].Metadata.Timestamp!) > 0);
            }

            Assert.All(received, r => Assert.Equal(("application/json", MqttPayloadFormatIndicator.CharacterData), (r.Metadata.ContentType, r.Metadata.PayloadFormatIndicator)));
            foreach (ExchangeMetadata metadata in new[] { exchange.Metadata, await executorMetadata.Task })
            {
                Assert.Equal(exchange.Metadata.CorrelationId, metadata.CorrelationId);
                Assert.Equal("invoker", metadata.InvokerClientId);
                Assert.Equal("invoker", metadata.Partition);
            }

            Assert.False(exchange.CancellationToken.IsCancellationRequested);
        }

        // Each next request can react to a response.
        [Fact]
        public async Task RequestsCanReactToResponses()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("ping 0", (first.Task, "ping 1"), (second.Task, "ping 2")));
            List<string> received = [];
            await foreach (StreamEntry<string> response in responses.WithCancellation(CancellationToken.None))
            {
                received.Add(response.Payload);
                (received.Count == 1 ? first : second).TrySetResult();
            }

            await exchange.Completion.WaitAsync(Wait);
            Assert.Equal(["echo ping 0", "echo ping 1", "echo ping 2"], received);
        }

        // The call returns once the broker accepted first, without waiting for a request, and the executor can respond by then.
        [Fact]
        public async Task InvocationDoesNotWaitForARequest()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (_, _) => Responses("early") };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            using ManualResetEventSlim produced = new();

            try
            {
                var (responses, _) = await invoker.InvokeStreamingCommandAsync(SlowRequest(produced)).WaitAsync(Wait);
                Assert.Equal(["early"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
            }
            finally
            {
                produced.Set();
            }
        }

        [Fact]
        public async Task ConcurrentExchangesStayIndependent()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            List<string>[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
            {
                var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests($"{i}.0", $"{i}.1", $"{i}.2"));
                List<StreamEntry<string>> received = await ReadAllAsync(responses);
                await exchange.Completion;
                return received.Select(r => r.Payload).ToList();
            })).WaitAsync(Wait);

            for (int i = 0; i < results.Length; i++)
            {
                Assert.Equal([$"echo {i}.0", $"echo {i}.1", $"echo {i}.2"], results[i]);
            }
        }

        // Executor behavior: beyond its limit an executor answers Busy and keeps a tombstone, so the exchange's later messages are
        // ignored; the slot is free again as soon as the running exchange has ended.
        [Fact]
        public async Task BusyExecutorAnswersWithBusyAndFreesTheSlotWhenAnExchangeEnds()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, $"clients/tap/{Topic}");
            int invocations = 0;
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                MaxConcurrentExchanges = 1,
                OnStreamingCommandReceived = (requests, _) =>
                {
                    Interlocked.Increment(ref invocations);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (running, first) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            await using IAsyncEnumerator<StreamEntry<string>> runningEntries = running.GetAsyncEnumerator();
            Assert.True(await runningEntries.MoveNextAsync().AsTask().WaitAsync(Wait));

            var (_, busy) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));

            NoAvailableStreamingExecutorException error = Assert.IsType<NoAvailableStreamingExecutorException>(await FaultOf(busy.Completion));
            Assert.Equal((AkriMqttErrorKind.MqttError, true), (error.Kind, error.IsRemote));
            await first.CancelAsync().WaitAsync(Wait);
            await tap.PublishRequestAsync(busy.Metadata.CorrelationId, "d:1", "late");
            var (responses, again) = await invoker.InvokeStreamingCommandAsync(Requests("again"));
            Assert.Equal(["echo again"], (await ReadAllAsync(responses).WaitAsync(Wait)).Select(r => r.Payload));
            await again.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.Equal(2, invocations);
            Assert.Empty(tap.Messages);
        }

        // Neither stream needs an entry.
        [Fact]
        public async Task EmptyStreamsComplete()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (_, _) => Responses() };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests());

            Assert.Empty(await ReadAllAsync(responses).WaitAsync(Wait));
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.Equal(["c:0:first:10", "c:0:last"], tap.Streams(Topic));
            Assert.Equal(["c:0:last"], tap.Streams($"clients/invoker/{Topic}"));
        }

        // Stream failure: a request stream that throws ends the exchange with Failed, after the entries already sent.
        [Fact]
        public async Task RequestStreamFailureReachesTheExecutor()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<(List<StreamEntry<string>>, AkriMqttException)> executorSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, _) => Record(requests, executorSaw),
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(FailingRequests("upload closed"));

            AkriMqttException local = await FaultOf(exchange.Completion);
            Assert.Equal((AkriMqttErrorKind.ExecutionException, false, "upload closed"), (local.Kind, local.IsRemote, local.Message));
            var (requests, remote) = await executorSaw.Task.WaitAsync(Wait);
            Assert.Equal(["r0"], requests.Select(r => r.Payload));
            Assert.Equal((AkriMqttErrorKind.ExecutionException, true, "upload closed"), (remote.Kind, remote.IsRemote, remote.Message));
        }

        // Stream failure from the executor: a handler that throws, a response stream that throws, and an application error.
        [Theory]
        [InlineData("handler", 0)]
        [InlineData("stream", 2)]
        [InlineData("application", 2)]
        public async Task ResponseStreamFailureReachesTheInvoker(string failure, int entriesBefore)
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<IExecutorExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (_, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return failure == "handler" ? throw new InvalidOperationException("no handler") : FailingResponses(entriesBefore, failure == "application");
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("go"));
            var (received, error) = await ReadUntilErrorAsync(responses).WaitAsync(Wait);

            Assert.Equal(entriesBefore, received.Count);
            Assert.True(error.IsRemote);
            Assert.Same(error, await FaultOf(exchange.Completion));
            Assert.True(exchange.CancellationToken.IsCancellationRequested);
            if (failure == "application")
            {
                StreamingApplicationException application = Assert.IsType<StreamingApplicationException>(error);
                Assert.Equal(("sourceOffline", "{\"tag\":7}", "historian lost"), (application.ErrorCode, application.ErrorPayload, application.Message));
            }
            else
            {
                Assert.Equal(AkriMqttErrorKind.ExecutionException, error.Kind);
                Assert.Equal(failure == "handler" ? "no handler" : "page failed", error.Message);
            }

            AkriMqttException executorError = await FaultOf((await executorExchange.Task).Completion);
            Assert.False(executorError.IsRemote);
        }

        // Flow control: the invoker's buffer holds two responses; the third ends the exchange with Overflow, and the caller still
        // reads the two buffered ones first.
        [Fact]
        public async Task InvokerBufferOverflowEndsTheExchange()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<IExecutorExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (_, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Responses("0", "1", "2", "3");
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { StreamBufferLimit = 2 };

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("go"));
            StreamOverflowException remote = Assert.IsType<StreamOverflowException>(await FaultOf((await executorExchange.Task.WaitAsync(Wait)).Completion));
            var (received, error) = await ReadUntilErrorAsync(responses).WaitAsync(Wait);

            Assert.Equal((2u, true), (remote.Index, remote.IsRemote));
            Assert.Equal(["0", "1"], received.Select(r => r.Payload));
            StreamOverflowException local = Assert.IsType<StreamOverflowException>(error);
            Assert.Equal((2u, false), (local.Index, local.IsRemote));
            Assert.Same(local, await FaultOf(exchange.Completion));
        }

        [Fact]
        public async Task ExecutorBufferOverflowEndsTheExchange()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<(List<StreamEntry<string>>, AkriMqttException)> executorSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                StreamBufferLimit = 1,
                OnStreamingCommandReceived = (requests, exchange) => ReadAfterEnd(requests, exchange, executorSaw),
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("r0", "r1", "r2"));

            StreamOverflowException remote = Assert.IsType<StreamOverflowException>(await FaultOf(exchange.Completion));
            Assert.Equal((1u, true), (remote.Index, remote.IsRemote));
            var (requests, local) = await executorSaw.Task.WaitAsync(Wait);
            Assert.Equal(["r0"], requests.Select(r => r.Payload));
            Assert.Equal((1u, false), (Assert.IsType<StreamOverflowException>(local).Index, local.IsRemote));
        }

        // Producer pacing: the SDK takes the next response from the handler's stream only after the broker accepted the previous one.
        [Fact]
        public async Task ProducerTakesTheNextEntryOnlyAfterThePuback()
        {
            InMemoryMqttBroker broker = new();
            ConcurrentQueue<string> log = new();
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            executorClient.BeforePuback = async (message, _) =>
            {
                if (WithoutProducer(Property(message, AkriSystemProperties.Stream)) == "d:0")
                {
                    await release.Task;
                    log.Enqueue("accepted d:0");
                }
            };
            await using Executor executor = new(new(), executorClient) { OnStreamingCommandReceived = (_, _) => LoggedResponses(3, log) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("go"));
            await using IAsyncEnumerator<StreamEntry<string>> entries = responses.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            await broker.WaitForIdleAsync();
            release.TrySetResult();
            while (await entries.MoveNextAsync().AsTask().WaitAsync(Wait))
            {
            }

            await exchange.Completion.WaitAsync(Wait);
            Assert.Equal(["pulled 0", "accepted d:0", "pulled 1", "pulled 2"], log);
        }

        // A message the broker rejects ends the exchange, with a best-effort Failed sent to the peer.
        [Fact]
        public async Task RejectedPublishFailsTheExchange()
        {
            InMemoryMqttBroker broker = new()
            {
                PublishReasonOverride = m => Property(m, AkriSystemProperties.Stream)?.StartsWith("d:1:", StringComparison.Ordinal) == true ? MqttClientPublishReasonCode.NotAuthorized : null,
            };
            TaskCompletionSource<(List<StreamEntry<string>>, AkriMqttException)> executorSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => Record(requests, executorSaw) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("r0", "r1"));

            AkriMqttException local = await FaultOf(exchange.Completion);
            Assert.Equal((AkriMqttErrorKind.MqttError, false), (local.Kind, local.IsRemote));
            Assert.Contains("NotAuthorized", local.Message);
            var (_, remote) = await executorSaw.Task.WaitAsync(Wait);
            Assert.Equal((AkriMqttErrorKind.ExecutionException, true, local.Message), (remote.Kind, remote.IsRemote, remote.Message));
        }

        private static async IAsyncEnumerable<StreamEntry<string>> UserDataRequests(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                await Task.Yield();
                yield return new(payload, new StreamMessageMetadata { UserData = new() { ["key"] = payload } });
            }
        }

        private static async IAsyncEnumerable<StreamEntry<string>> FailingRequests(string message)
        {
            yield return new("r0");
            await Task.Yield();
            throw new InvalidOperationException(message);
        }

        private static async IAsyncEnumerable<StreamEntry<string>> FailingResponses(int count, bool applicationError)
        {
            for (int i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return new($"record {i}");
            }

            throw applicationError ? new StreamingApplicationException("sourceOffline", "{\"tag\":7}", "historian lost") : new InvalidOperationException("page failed");
        }

        private static async IAsyncEnumerable<StreamEntry<string>> Record(
            IAsyncEnumerable<StreamEntry<string>> requests,
            TaskCompletionSource<(List<StreamEntry<string>>, AkriMqttException)> saw)
        {
            saw.TrySetResult(await ReadUntilErrorAsync(requests));
            yield break;
        }

        // Reads the request stream only after the exchange ended, so every request after the first overflows the buffer.
        private static async IAsyncEnumerable<StreamEntry<string>> ReadAfterEnd(
            IAsyncEnumerable<StreamEntry<string>> requests,
            IExchangeHandle exchange,
            TaskCompletionSource<(List<StreamEntry<string>>, AkriMqttException)> saw)
        {
            await Assert.ThrowsAnyAsync<AkriMqttException>(() => exchange.Completion);
            saw.TrySetResult(await ReadUntilErrorAsync(requests));
            yield break;
        }

        private static async IAsyncEnumerable<StreamEntry<string>> LoggedResponses(int count, ConcurrentQueue<string> log)
        {
            for (int i = 0; i < count; i++)
            {
                log.Enqueue($"pulled {i}");
                yield return new($"{i}");
                await Task.Yield();
            }
        }

        private static async IAsyncEnumerable<StreamEntry<string>> SlowRequest(ManualResetEventSlim produced)
        {
            produced.Wait();
            yield return new("r0");
            await Task.CompletedTask;
        }
    }
}
