// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Threading.Channels;
using Azure.Iot.Operations.Protocol.Streaming;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.StreamingKit;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // Stream entry acknowledgement end to end: the executor's manual mode, redeliveries, and the end of the exchange.
    public class StreamingAcknowledgementTests
    {
        // A held entry's MQTT acknowledgement waits for the handler; one the handler never acknowledges goes out when the exchange
        // ends.
        [Fact]
        public async Task ManualAcknowledgementWaitsForTheHandler()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            Channel<ReceivedStreamingExtendedRequest<string>> seen = Channel.CreateUnbounded<ReceivedStreamingExtendedRequest<string>>();
            await using Executor executor = new(new(), executorClient)
            {
                AutomaticallyAcknowledgeRequests = false,
                OnStreamingCommandReceived = (requests, _, _) => Collect(requests, seen.Writer),
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource end = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(TwoRequests(second.Task, end.Task));
            ReceivedStreamingExtendedRequest<string> first = await seen.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            Assert.Equal(1, executorClient.InflightCount);
            await first.AcknowledgeAsync().WaitAsync(Wait);
            await WaitForAsync(() => executorClient.InflightCount == 0);

            second.TrySetResult();
            Assert.Equal("r1", (await seen.Reader.ReadAsync().AsTask().WaitAsync(Wait)).Payload);
            await broker.WaitForIdleAsync();
            Assert.Equal(1, executorClient.InflightCount);
            end.TrySetResult();

            await exchange.Completion.WaitAsync(Wait);
            await WaitForAsync(() => executorClient.InflightCount == 0);
        }

        // Redelivery: an entry redelivered after a reconnect is not surfaced again, and is acknowledged with its original.
        [Fact]
        public async Task RedeliveryOfAHeldEntryIsAcknowledgedWithIt()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient executorClient = await broker.ConnectClientAsync("executor");
            Channel<ReceivedStreamingExtendedRequest<string>> seen = Channel.CreateUnbounded<ReceivedStreamingExtendedRequest<string>>();
            await using Executor executor = new(new(), executorClient)
            {
                AutomaticallyAcknowledgeRequests = false,
                OnStreamingCommandReceived = (requests, _, _) => Collect(requests, seen.Writer),
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            ReceivedStreamingExtendedRequest<string> first = await seen.Reader.ReadAsync().AsTask().WaitAsync(Wait);

            await executorClient.DisconnectAndReconnectPersistentAsync();
            await broker.WaitForIdleAsync();
            Assert.Equal(2, executorClient.ReceivedMessages.Count);
            Assert.Equal(1, executorClient.InflightCount);
            await first.AcknowledgeAsync().WaitAsync(Wait);

            await WaitForAsync(() => executorClient.InflightCount == 0);
            Assert.False(seen.Reader.TryRead(out _));
        }

        // TLA+ repro 4: the first executor holds r0 unacknowledged and crashes after r1 went to a replacement that joined the group;
        // the broker reclaims r0 to the replacement, which delivers it once although it arrives after a later entry.
        [Fact]
        public async Task ReclaimedEntryReachesTheTakeoverExecutorOnce()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient firstClient = await broker.ConnectClientAsync("executor1");
            Channel<ReceivedStreamingExtendedRequest<string>> firstSaw = Channel.CreateUnbounded<ReceivedStreamingExtendedRequest<string>>();
            Channel<ReceivedStreamingExtendedRequest<string>> replacementSaw = Channel.CreateUnbounded<ReceivedStreamingExtendedRequest<string>>();
            await using SharedExecutor first = new(new(), firstClient)
            {
                AutomaticallyAcknowledgeRequests = false,
                OnStreamingCommandReceived = (requests, _, _) => Collect(requests, firstSaw.Writer),
            };
            await using SharedExecutor replacement = new(new(), await broker.ConnectClientAsync("executor2"))
            {
                OnStreamingCommandReceived = (requests, _, _) => EchoAndCollect(requests, replacementSaw.Writer),
            };
            await first.StartAsync();

            // With two members, this invoker's partition routes to the one that joined second.
            string invokerId = Enumerable.Range(0, 100).Select(i => $"invoker{i}").First(id => InMemoryMqttBroker.ComputePartitionIndex(id, 2) == 1);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync(invokerId));
            TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource end = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(TwoRequests(second.Task, end.Task));
            Assert.Equal("r0", (await firstSaw.Reader.ReadAsync().AsTask().WaitAsync(Wait)).Payload);

            await replacement.StartAsync();
            second.TrySetResult();
            Assert.Equal("r1", (await replacementSaw.Reader.ReadAsync().AsTask().WaitAsync(Wait)).Payload);
            await firstClient.CrashAndExpireSessionAsync(reclaimUnackedToSharedGroup: true);
            Assert.Equal("r0", (await replacementSaw.Reader.ReadAsync().AsTask().WaitAsync(Wait)).Payload);
            end.TrySetResult();

            Assert.Equal(["echo r1", "echo r0"], (await ReadAllAsync(responses.Entries).WaitAsync(Wait)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
            Assert.False(replacementSaw.Reader.TryRead(out _));
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> TwoRequests(Task second, Task end)
        {
            yield return new("r0");
            await second;
            yield return new("r1");
            await end;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Collect(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests, ChannelWriter<ReceivedStreamingExtendedRequest<string>> seen)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                seen.TryWrite(request);
            }

            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoAndCollect(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests, ChannelWriter<ReceivedStreamingExtendedRequest<string>> seen)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                seen.TryWrite(request);
                yield return new($"echo {request.Payload}");
            }
        }
    }
}
