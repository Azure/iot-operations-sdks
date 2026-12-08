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
            TaskCompletionSource<RequestStreamMetadata> requestMetadata = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, metadata, _) =>
                {
                    requestMetadata.TrySetResult(metadata);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(UserDataRequests("a", "b", "c"), correlationId: correlationId);
            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(["echo a", "echo b", "echo c"], received.Select(r => r.Payload));
            Assert.Equal([0u, 1u, 2u], received.Select(r => r.Metadata.Index));
            Assert.Equal(["a", "b", "c"], received.Select(r => r.Metadata.UserData["key"]));
            for (int i = 1; i < received.Count; i++)
            {
                Assert.True(received[i].Metadata.Timestamp!.CompareTo(received[i - 1].Metadata.Timestamp!) > 0);
            }

            ResponseStreamMetadata responseMetadata = await responses.StreamMetadata;
            Assert.Equal("application/json", responseMetadata.ContentType);
            Assert.Equal(MqttPayloadFormatIndicator.CharacterData, responseMetadata.PayloadFormatIndicator);
            RequestStreamMetadata metadata = await requestMetadata.Task;
            Assert.Equal(correlationId, metadata.CorrelationId);
            Assert.Equal("invoker", metadata.InvokerClientId);
            Assert.Equal("invoker", metadata.Partition);
            Assert.Equal("application/json", metadata.ContentType);
            Assert.False(exchange.CancellationToken.IsCancellationRequested);
        }

        // An executor with nothing to return sends only last at index 0.
        [Fact]
        public async Task EmptyResponseStreamCompletes()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, _, _) => DrainThenRespond(requests),
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("history"));

            Assert.Empty(await ReadAllAsync(responses.Entries).WaitAsync(Wait));
            await exchange.Completion.WaitAsync(Wait);
            Assert.Null((await responses.StreamMetadata).ContentType);
        }

        // The invocation returns after the first request, so each next request can react to a response.
        [Fact]
        public async Task RequestsCanReactToResponses()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GatedRequests("ping 0", (first.Task, "ping 1"), (second.Task, "ping 2")));
            List<string> received = [];
            await foreach (StreamingExtendedResponse<string> response in responses.Entries.WithCancellation(CancellationToken.None))
            {
                received.Add(response.Payload);
                (received.Count == 1 ? first : second).TrySetResult();
            }

            await exchange.Completion.WaitAsync(Wait);
            Assert.Equal(["echo ping 0", "echo ping 1", "echo ping 2"], received);
        }

        // The call returns once the first request was accepted, even when the request stream is slow to produce the second.
        [Fact]
        public async Task InvocationDoesNotWaitForTheNextRequest()
        {
            InMemoryMqttBroker broker = new();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            using ManualResetEventSlim produced = new();

            try
            {
                Task call = Task.Run(() => invoker.InvokeStreamingCommandAsync(SlowSecondRequest(produced)));
                Assert.Same(call, await Task.WhenAny(call, Task.Delay(Wait)));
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
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            List<string>[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
            {
                var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests($"{i}.0", $"{i}.1", $"{i}.2"));
                List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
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
                OnStreamingCommandReceived = (requests, _, _) =>
                {
                    Interlocked.Increment(ref invocations);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (running, first) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            await using IAsyncEnumerator<StreamingExtendedResponse<string>> runningEntries = running.Entries.GetAsyncEnumerator();
            Assert.True(await runningEntries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Guid busyId = Guid.NewGuid();

            var (_, busy) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"), correlationId: busyId);

            NoAvailableStreamingExecutorException error = Assert.IsType<NoAvailableStreamingExecutorException>(await FaultOf(busy.Completion));
            Assert.Equal((AkriMqttErrorKind.MqttError, true), (error.Kind, error.IsRemote));
            await first.CancelAsync().WaitAsync(Wait);
            await tap.PublishRequestAsync(busyId, "d:1:10", "late", ts: 1);
            var (responses, again) = await invoker.InvokeStreamingCommandAsync(Requests("again"));
            Assert.Equal(["echo again"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
            await again.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.Equal(2, invocations);
            Assert.Empty(tap.Messages);
        }

        [Fact]
        public async Task EmptyRequestStreamFailsTheInvocationLocally()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invoker.InvokeStreamingCommandAsync(Requests(), correlationId: correlationId));

            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, error.Kind);
            Assert.Empty(tap.Messages);

            // Nothing was left behind: the same correlation can be used again.
            var (responses, _) = await invoker.InvokeStreamingCommandAsync(Requests("x"), correlationId: correlationId);
            Assert.NotNull(responses);
        }

        // Stream failure: a request stream that throws ends the exchange with Failed, after the entries already sent.
        [Fact]
        public async Task RequestStreamFailureReachesTheExecutor()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<(List<ReceivedStreamingExtendedRequest<string>>, AkriMqttException)> executorSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, _, _) => Record(requests, executorSaw),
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
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return failure == "handler" ? throw new InvalidOperationException("no handler") : FailingResponses(entriesBefore, failure == "application");
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("go"));
            var (received, error) = await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait);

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
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Responses("0", "1", "2", "3");
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { StreamBufferLimit = 2 };

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("go"));
            StreamOverflowException remote = Assert.IsType<StreamOverflowException>(await FaultOf((await executorExchange.Task.WaitAsync(Wait)).Completion));
            var (received, error) = await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait);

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
            TaskCompletionSource<(List<ReceivedStreamingExtendedRequest<string>>, AkriMqttException)> executorSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                StreamBufferLimit = 1,
                OnStreamingCommandReceived = (requests, _, exchange) => ReadAfterEnd(requests, exchange, executorSaw),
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
            HeldClient executorClient = new(await broker.ConnectClientAsync("executor"), m => Property(m, AkriSystemProperties.Stream) == "d:0", log);
            await using Executor executor = new(new(), executorClient) { OnStreamingCommandReceived = (_, _, _) => LoggedResponses(3, log) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("go"));
            await using IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            await broker.WaitForIdleAsync();
            executorClient.Release.TrySetResult();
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
            TaskCompletionSource<(List<ReceivedStreamingExtendedRequest<string>>, AkriMqttException)> executorSaw = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Record(requests, executorSaw) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("r0", "r1"));

            AkriMqttException local = await FaultOf(exchange.Completion);
            Assert.Equal((AkriMqttErrorKind.MqttError, false), (local.Kind, local.IsRemote));
            Assert.Contains("NotAuthorized", local.Message);
            var (_, remote) = await executorSaw.Task.WaitAsync(Wait);
            Assert.Equal((AkriMqttErrorKind.ExecutionException, true, local.Message), (remote.Kind, remote.IsRemote, remote.Message));
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> UserDataRequests(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                await Task.Yield();
                yield return new(payload, new StreamMessageMetadata { UserData = new() { ["key"] = payload } });
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> FailingRequests(string message)
        {
            yield return new("r0");
            await Task.Yield();
            throw new InvalidOperationException(message);
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> DrainThenRespond(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            await ReadAllAsync(requests);
            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> FailingResponses(int count, bool applicationError)
        {
            for (int i = 0; i < count; i++)
            {
                await Task.Yield();
                yield return new($"record {i}");
            }

            throw applicationError ? new StreamingApplicationException("sourceOffline", "{\"tag\":7}", "historian lost") : new InvalidOperationException("page failed");
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Record(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            TaskCompletionSource<(List<ReceivedStreamingExtendedRequest<string>>, AkriMqttException)> saw)
        {
            saw.TrySetResult(await ReadUntilErrorAsync(requests));
            yield break;
        }

        // Reads the request stream only after the exchange ended, so every request after the first overflows the buffer.
        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> ReadAfterEnd(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            IExchangeHandle exchange,
            TaskCompletionSource<(List<ReceivedStreamingExtendedRequest<string>>, AkriMqttException)> saw)
        {
            await Assert.ThrowsAnyAsync<AkriMqttException>(() => exchange.Completion);
            saw.TrySetResult(await ReadUntilErrorAsync(requests));
            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> LoggedResponses(int count, ConcurrentQueue<string> log)
        {
            for (int i = 0; i < count; i++)
            {
                log.Enqueue($"pulled {i}");
                yield return new($"{i}");
                await Task.Yield();
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> SlowSecondRequest(ManualResetEventSlim produced)
        {
            yield return new("r0");
            produced.Wait();
            yield return new("r1");
            await Task.CompletedTask;
        }
    }
}
