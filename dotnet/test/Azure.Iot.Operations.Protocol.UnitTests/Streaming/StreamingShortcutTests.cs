// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.StreamingKit;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // The invoker's shortcuts end to end: a single request, and batch pull.
    public class StreamingShortcutTests
    {
        [Fact]
        public async Task SingleRequestReturnsThePayloads()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (_, _) => Responses("a", "b", "c") };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            List<string> received = await ReadAllAsync(invoker.ExecuteStreamingAsync("go")).WaitAsync(Wait);

            Assert.Equal(["a", "b", "c"], received);
            await broker.WaitForIdleAsync();
            Assert.Equal(["c:0:first:10", "d:0", "c:1:last"], tap.Streams(Topic));
        }

        // Ending either enumeration early cancels the exchange.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EndingEarlyCancelsTheExchange(bool batched)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            TaskCompletionSource<IExecutorExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (requests, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return ThenWait(AnswerBatches(requests, int.MaxValue));
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            IAsyncEnumerable<string> items = batched ? invoker.ExecuteStreamingBatchedAsync((_, size) => Text(size), 3) : invoker.ExecuteStreamingAsync("3");

            await foreach (string item in items)
            {
                Assert.Equal("item 0", item);
                break;
            }

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.True(executorSide.Completion.IsCanceled);
            await broker.WaitForIdleAsync();
            Assert.Equal("499", Property(tap.Messages[^1], AkriSystemProperties.Status));
        }

        // The caller's token cancels the exchange, and the enumeration ends with a cancellation error.
        [Fact]
        public async Task CallerCancellationEndsWithACancellationError()
        {
            InMemoryMqttBroker broker = new();
            TaskCompletionSource<IExecutorExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                OnStreamingCommandReceived = (_, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return FirstThenWait();
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            using CancellationTokenSource canceled = new();

            await using (IAsyncEnumerator<string> items = invoker.ExecuteStreamingAsync("go", cancellationToken: canceled.Token).GetAsyncEnumerator())
            {
                Assert.True(await items.MoveNextAsync().AsTask().WaitAsync(Wait));
                Task<bool> next = items.MoveNextAsync().AsTask();
                await canceled.CancelAsync();

                AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => next.WaitAsync(Wait));
                Assert.Equal((AkriMqttErrorKind.Cancellation, false), (error.Kind, error.IsRemote));
            }

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
        }

        // Arguments are checked when a shortcut is called, not when it is first enumerated.
        [Fact]
        public async Task ArgumentsAreCheckedWhenCalled()
        {
            InMemoryMqttBroker broker = new();
            Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { StreamBufferLimit = 10 };
            Func<object>[] calls =
            [
                () => invoker.ExecuteStreamingAsync(null!),
                () => invoker.ExecuteStreamingAsync("go", exchangeTimeout: TimeSpan.Zero),
                () => invoker.ExecuteStreamingAsync("go", livenessInterval: TimeSpan.FromSeconds(4_294_968)),
                () => invoker.ExecuteStreamingBatchedAsync(null!, 1),
                () => invoker.ExecuteStreamingBatchedAsync((_, _) => "go", 0),
                () => invoker.ExecuteStreamingBatchedAsync((_, _) => "go", 11),
                () => invoker.ExecuteStreamingBatchedAsync((_, _) => "go", 10, exchangeTimeout: TimeSpan.FromSeconds(-1)),
            ];

            foreach (Func<object> call in calls)
            {
                Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, Assert.Throws<AkriMqttException>(call).Kind);
            }

            await invoker.DisposeAsync();
            Assert.Throws<ObjectDisposedException>(() => invoker.ExecuteStreamingAsync("go"));
            Assert.Throws<ObjectDisposedException>(() => invoker.ExecuteStreamingBatchedAsync((_, _) => "go", 1));
        }

        // Consumer-set pace: the shortcut asks for each next batch only once the caller has taken the previous one, so a buffer of
        // one batch never overflows; the executor's last ends the request stream too.
        [Fact]
        public async Task BatchPullAsksForEachBatchOnceTheCallerTookThePrevious()
        {
            const int BatchSize = 5;
            const int Total = 23;
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => AnswerBatches(requests, Total) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { StreamBufferLimit = BatchSize };
            List<int> requestsWhileHolding = [];
            List<string> received = [];

            await foreach (string item in invoker.ExecuteStreamingBatchedAsync((batch, size) => $"{batch}:{size}", BatchSize))
            {
                received.Add(item);
                if (received.Count % BatchSize == 0)
                {
                    // Holding the last response of a batch: the next batch must not have been asked for yet.
                    await broker.WaitForIdleAsync();
                    requestsWhileHolding.Add(tap.Streams(Topic).Count);
                }
            }

            Assert.Equal(Enumerable.Range(0, Total).Select(i => $"item {i}"), received);
            Assert.Equal([2, 3, 4, 5], requestsWhileHolding);
            await broker.WaitForIdleAsync();
            Assert.Equal(["c:0:first:10", "d:0", "d:1", "d:2", "d:3", "d:4", "c:5:last"], tap.Streams(Topic));
            Assert.Equal(["\"0:5\"", "\"1:5\"", "\"2:5\"", "\"3:5\"", "\"4:5\""], tap.Messages.Skip(1).Take(5).Select(m => Encoding.UTF8.GetString(m.Payload.ToArray())));
        }

        // When the enumeration ends, the invoker's last has been sent, so the caller can dispose the invoker without leaving the
        // executor waiting for it.
        [Fact]
        public async Task EnumerationEndsAfterTheRequestStreamHasClosed()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _) => AnswerBatches(requests, 5) };
            await executor.StartAsync();
            InMemoryMqttClient client = await broker.ConnectClientAsync("invoker");

            for (int i = 1; i <= 100; i++)
            {
                await using (Invoker invoker = new(new(), client))
                {
                    await ReadAllAsync(invoker.ExecuteStreamingBatchedAsync((_, size) => Text(size), 5)).WaitAsync(Wait);
                }

                await broker.WaitForIdleAsync();
                Assert.Equal(i, tap.Streams(Topic).Count(s => s!.Contains(":last", StringComparison.Ordinal)));
            }
        }

        // A shortcut applies the completeness check when the command requires it.
        [Fact]
        public async Task ShortcutAppliesStrictCompleteness()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using StrictInvoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            Task<List<string>> read = ReadAllAsync(invoker.ExecuteStreamingAsync("go"));
            await WaitForAsync(() => fakeExecutor.Messages.Count > 0);
            Guid correlationId = new(fakeExecutor.Messages[0].CorrelationData!);
            await fakeExecutor.PublishResponseAsync(correlationId, "d:1", payload: "late");

            StreamIncompleteException error = await Assert.ThrowsAsync<StreamIncompleteException>(() => read.WaitAsync(Wait));
            Assert.Equal((0u, 1u), (error.ExpectedIndex, error.ActualIndex));
        }

        // Answers each request, which carries a batch size, with that many items, and ends after total items.
        private static async IAsyncEnumerable<StreamEntry<string>> AnswerBatches(IAsyncEnumerable<StreamEntry<string>> requests, int total)
        {
            int next = 0;
            await foreach (StreamEntry<string> request in requests)
            {
                int size = int.Parse(request.Payload.Split(':')[^1], CultureInfo.InvariantCulture);
                for (int i = 0; i < size && next < total; i++)
                {
                    yield return new($"item {next++}");
                }

                if (next == total)
                {
                    yield break;
                }
            }
        }

        // Keeps the response stream open after the request stream ended, so only a cancellation ends the exchange.
        private static async IAsyncEnumerable<StreamEntry<string>> ThenWait(IAsyncEnumerable<StreamEntry<string>> responses, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (StreamEntry<string> response in responses.WithCancellation(cancellationToken))
            {
                yield return response;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        private static async IAsyncEnumerable<StreamEntry<string>> FirstThenWait([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new("first");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
