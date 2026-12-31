// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.StreamingKit;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // Cancellation support end to end: the handshake, its user properties, and the recovery of a lost Canceled.
    public class StreamingCancellationTests
    {
        private const string InvokerResponses = $"clients/invoker/{Topic}";
        private const string TapResponses = $"clients/tap/{Topic}";

        // Either side cancels with a reason; the peer answers without one, and both end canceled.
        [Theory]
        [InlineData("invoker")]
        [InlineData("executor")]
        public async Task EitherSideCancelsWithAReason(string canceler)
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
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
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (responses, invokerSide) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            var (cancelerSide, peer) = canceler == "invoker" ? (invokerSide, executorSide) : (executorSide, invokerSide);

            await cancelerSide.CancelAsync(new() { ["reason"] = "no longer needed" }).WaitAsync(Wait);

            foreach (IExchangeHandle side in new[] { invokerSide, executorSide })
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => side.Completion.WaitAsync(Wait));
                Assert.True(side.IsCanceled);
                Assert.True(side.CancellationToken.IsCancellationRequested);
            }

            Assert.Equal(new Dictionary<string, string> { ["reason"] = "no longer needed" }, peer.GetCancellationRequestUserProperties());
            Assert.Null(cancelerSide.GetCancellationRequestUserProperties());
            AkriMqttException streamError = (await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait)).Error;
            Assert.Equal((AkriMqttErrorKind.Cancellation, canceler == "executor"), (streamError.Kind, streamError.IsRemote));
            await broker.WaitForIdleAsync();
            List<MqttApplicationMessage> canceled = [.. tap.Messages.Where(m => Property(m, AkriSystemProperties.Status) == "499")];
            Assert.Equal(new[] { "s:0", "s:0" }, canceled.Select(m => Property(m, AkriSystemProperties.Stream)));
            Assert.Equal(new[] { "no longer needed", null }, canceled.Select(m => Property(m, "reason")));
        }

        // A lost answer: the invoker re-issues its Canceled, with its original reason, and the executor's tombstone answers again.
        [Fact]
        public async Task LostAnswerIsRecoveredByReissuing()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, Topic);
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
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            int answers = 0;
            broker.ShouldDropPublish = m => m.Topic == InvokerResponses && Property(m, AkriSystemProperties.Status) == "499" && Interlocked.Increment(ref answers) == 1;

            Task first = exchange.CancelAsync(new() { ["reason"] = "done" });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            await broker.WaitForIdleAsync();
            Assert.False(first.IsCompleted);
            await exchange.CancelAsync().WaitAsync(Wait);

            await first.WaitAsync(Wait);
            Assert.True(exchange.IsCanceled);
            Assert.Equal(2, answers);
            await broker.WaitForIdleAsync();
            List<MqttApplicationMessage> issued = [.. tap.Messages.Where(m => Property(m, AkriSystemProperties.Status) == "499")];
            Assert.Equal(new[] { "done", "done" }, issued.Select(m => Property(m, "reason")));
        }

        // The token stops only the wait: the cancellation goes on and ends with the peer's answer.
        [Fact]
        public async Task CancellationTokenStopsOnlyTheWait()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"), correlationId: correlationId);
            await WaitForAsync(() => fakeExecutor.Messages.Count == 2);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exchange.CancelAsync(cancellationToken: new CancellationToken(canceled: true)));
            await WaitForAsync(() => fakeExecutor.Messages.Count == 3);
            Assert.False(exchange.Completion.IsCompleted);
            await fakeExecutor.PublishResponseAsync(correlationId, "s:0", status: 499);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal("499", Property(fakeExecutor.Messages[2], AkriSystemProperties.Status));
        }

        [Fact]
        public async Task CancelingAnEndedExchangeSendsNothing()
        {
            InMemoryMqttBroker broker = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"));
            await ReadAllAsync(responses.Entries).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);
            await broker.WaitForIdleAsync();
            int sent = tap.Messages.Count;

            await exchange.CancelAsync().WaitAsync(Wait);

            await broker.WaitForIdleAsync();
            Assert.Equal(sent, tap.Messages.Count);
            Assert.False(exchange.IsCanceled);
        }

        [Fact]
        public async Task ReservedReasonIsRejected()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            await WaitForAsync(() => fakeExecutor.Messages.Count == 2);

            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => exchange.CancelAsync(new() { ["$reason"] = "x" }));

            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, error.Kind);
            await broker.WaitForIdleAsync();
            Assert.Equal(["c:0:first:10", "d:0"], fakeExecutor.Streams(Topic));
            Assert.False(exchange.Completion.IsCompleted);
        }

        // Sending a cancellation: `no matching subscribers` for the Canceled leaves no peer to answer, so it ends at once.
        [Fact]
        public async Task NoSubscriberForCanceledEndsTheExchangeAtOnce()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"));
            await executor.StopAsync();

            await exchange.CancelAsync().WaitAsync(Wait);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(exchange.IsCanceled);
        }

        // Canceling after its own last, the invoker receives the executor's last: the executor has completed and will not answer, so
        // the wait ends, and the invoker is canceled.
        [Fact]
        public async Task PeerLastAfterOwnLastEndsTheWaitForAnAnswer()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"), correlationId: correlationId);
            await WaitForAsync(() => fakeExecutor.Messages.Count == 3);

            Task cancel = exchange.CancelAsync();
            await fakeExecutor.PublishResponseAsync(correlationId, "c:0:last");

            await cancel.WaitAsync(Wait);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(exchange.IsCanceled);
        }

        // A canceling side ignores data that was already on its way.
        [Fact]
        public async Task CancelingSideIgnoresData()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"), correlationId: correlationId);
            await fakeExecutor.PublishResponseAsync(correlationId, "d:0", payload: "before");
            await broker.WaitForIdleAsync();

            Task cancel = exchange.CancelAsync();
            await fakeExecutor.PublishResponseAsync(correlationId, "d:1", payload: "after");
            await fakeExecutor.PublishResponseAsync(correlationId, "s:0", status: 499);

            await cancel.WaitAsync(Wait);
            var (received, error) = await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait);
            Assert.Equal(["before"], received.Select(r => r.Payload));
            Assert.Equal(AkriMqttErrorKind.Cancellation, error.Kind);
        }

        // Both sides canceled at once, so the executor's Canceled ends the invoker without an answer,
        // and the invoker ignores the executor's re-issues rather than answering them.
        [Fact]
        public async Task SimultaneousCancellationIsNotAnswered()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));
            Guid correlationId = Guid.NewGuid();
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"), correlationId: correlationId);
            await WaitForAsync(() => fakeExecutor.Messages.Count == 2);

            Task cancel = exchange.CancelAsync();
            await fakeExecutor.PublishResponseAsync(correlationId, "s:0", status: 499);
            await cancel.WaitAsync(Wait);
            await fakeExecutor.PublishResponseAsync(correlationId, "s:0", status: 499);
            await broker.WaitForIdleAsync();

            Assert.True(exchange.IsCanceled);
            Assert.Equal(["c:0:first:10", "d:0", "s:0"], fakeExecutor.Streams(Topic));
        }

        // The executor's Canceled was never answered and its re-issues are ignored, so the exchange timeout
        // ends it as canceled, not timed out.
        [Fact]
        public async Task UnansweredCancellationEndsCanceledAtTheExchangeTimeout()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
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
            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:0:first:10");
            IExchangeHandle exchange = await executorExchange.Task.WaitAsync(Wait);

            Task cancel = exchange.CancelAsync();
            Task reissue = exchange.CancelAsync();
            await WaitForAsync(() => fakeInvoker.Messages.Count(m => Property(m, AkriSystemProperties.Status) == "499") == 2);
            Assert.False(cancel.IsCompleted);
            time.Advance(TimeSpan.FromSeconds(10));

            await Task.WhenAll(cancel, reissue).WaitAsync(Wait);
            Assert.True(exchange.IsCanceled);
            Assert.False(exchange.HasTimedOut);
        }
    }
}
