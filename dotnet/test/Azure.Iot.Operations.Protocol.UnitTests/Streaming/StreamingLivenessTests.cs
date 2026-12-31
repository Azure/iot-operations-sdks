// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using static Azure.Iot.Operations.Protocol.UnitTests.Streaming.StreamingKit;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // Liveness end to end: heartbeats by state, the 3 × L silence timeout, and the reported-progress mode. Time moves only by
    // ManualTimeProvider; a test that needs a heartbeat and the silence timer apart shifts the heartbeat by half a second.
    public class StreamingLivenessTests
    {
        private const string InvokerResponses = $"clients/invoker/{Topic}";
        private const string TapResponses = $"clients/tap/{Topic}";
        private static readonly TimeSpan Half = TimeSpan.FromSeconds(0.5);
        private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

        // Heartbeats: a quiet exchange stays alive on alive messages from both sides; after its own last a side repeats it.
        [Fact]
        public async Task HeartbeatsKeepAQuietExchangeAlive()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap tap = await WireTap.CreateAsync(broker, "#");
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return EndAfter(release.Task);
                },
            };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = time };
            var (_, exchange) = await invoker.InvokeStreamingCommandAsync(OpenRequests("r0"), exchangeTimeout: TimeSpan.FromSeconds(60), livenessInterval: Second);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await WaitForAsync(() => tap.Streams(Topic).Count == 2);
            await broker.WaitForIdleAsync();

            for (int i = 1; i <= 4; i++)
            {
                time.Advance(Second);
                await WaitForAsync(() => tap.Streams(Topic).Count == 2 + i && tap.Streams(InvokerResponses).Count == i);

                // Both sides must have heard each other's alive before time moves on.
                await broker.WaitForIdleAsync();
            }

            release.TrySetResult();
            await WaitForAsync(() => tap.Streams(InvokerResponses).Count == 5);
            await broker.WaitForIdleAsync();
            time.Advance(Second);
            await WaitForAsync(() => tap.Streams(Topic).Count == 7 && tap.Streams(InvokerResponses).Count == 6);

            Assert.False(exchange.Completion.IsCompleted);
            Assert.False(executorSide.Completion.IsCompleted);
            Assert.Equal(["c:0:first:60:1", "d:0", "c:1:alive", "c:1:alive", "c:1:alive", "c:1:alive", "c:1:alive"], tap.Streams(Topic));
            Assert.Equal(["c:0:alive", "c:0:alive", "c:0:alive", "c:0:alive", "c:0:last", "c:0:last"], tap.Streams(InvokerResponses));
            foreach (MqttApplicationMessage alive in tap.Messages.Where(m => Property(m, AkriSystemProperties.Stream)!.Contains(":alive", StringComparison.Ordinal)))
            {
                Assert.Equal(1u, alive.MessageExpiryInterval);
                Assert.NotNull(Property(alive, AkriSystemProperties.Timestamp));
                Assert.True(alive.Payload.IsEmpty);
            }
        }

        // Liveness timeout: an invoker that hears nothing for 3 × L sends Unresponsive and reports a liveness timeout.
        [Fact]
        public async Task SilentExecutorEndsTheExchangeWithUnresponsive()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeExecutor = await WireTap.CreateAsync(broker, Topic);
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker")) { TimeProvider = time };
            TaskCompletionSource second = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(SecondThenOpen(second.Task), exchangeTimeout: TimeSpan.FromSeconds(60), livenessInterval: Second);
            await WaitForAsync(() => fakeExecutor.Messages.Count == 2);
            await broker.WaitForIdleAsync();
            time.Advance(Half);
            second.TrySetResult();
            await WaitForAsync(() => fakeExecutor.Messages.Count == 3);

            time.Advance(Second);
            time.Advance(Second);
            time.Advance(Half);

            AkriMqttException error = await FaultOf(exchange.Completion);
            Assert.Equal((AkriMqttErrorKind.Timeout, TimeSpan.FromSeconds(1), false), (error.Kind, error.TimeoutValue, error.IsRemote));
            Assert.True(exchange.HasTimedOut);
            Assert.Equal(AkriMqttErrorKind.Timeout, (await ReadUntilErrorAsync(responses.Entries).WaitAsync(Wait)).Error.Kind);
            await WaitForAsync(() => fakeExecutor.Messages.Count == 6);
            Assert.Equal(["c:0:first:60:1", "d:0", "d:1", "c:2:alive", "c:2:alive", "s:0"], fakeExecutor.Streams(Topic));
            Assert.Equal("408", Property(fakeExecutor.Messages[5], AkriSystemProperties.Status));
            Assert.NotNull(Property(fakeExecutor.Messages[5], AkriSystemProperties.StatusMessage));
        }

        // The same for an executor, which learns L from first; its handler sees the exchange end.
        [Fact]
        public async Task SilentInvokerEndsTheExchangeWithUnresponsive()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            TaskCompletionSource respond = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return RespondThenWait(respond.Task);
                },
            };
            await executor.StartAsync();
            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:0:first:60:1");
            IExchangeHandle exchange = await executorExchange.Task.WaitAsync(Wait);
            time.Advance(Half);
            respond.TrySetResult();
            await WaitForAsync(() => fakeInvoker.Messages.Count == 1);

            time.Advance(Second);
            time.Advance(Second);
            time.Advance(Half);

            AkriMqttException error = await FaultOf(exchange.Completion);
            Assert.Equal(AkriMqttErrorKind.Timeout, error.Kind);
            Assert.True(exchange.HasTimedOut);
            Assert.True(exchange.CancellationToken.IsCancellationRequested);
            await WaitForAsync(() => fakeInvoker.Messages.Count == 4);
            Assert.Equal(["d:0", "c:1:alive", "c:1:alive", "s:0"], fakeInvoker.Streams(TapResponses));
            Assert.Equal("408", Property(fakeInvoker.Messages[3], AkriSystemProperties.Status));
        }

        // Reported progress: a due alive waits for progress, goes out at once when it is reported, and switching back to automatic
        // sends a held one.
        [Fact]
        public async Task ReportedProgressHoldsHeartbeatsUntilProgress()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                DefaultLivenessMode = LivenessMode.ReportedProgress,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return EndAfter(Task.Delay(Timeout.Infinite, exchange.CancellationToken));
                },
            };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();
            await fakeInvoker.PublishRequestAsync(correlationId, "c:0:first:60:2");
            IExchangeHandle exchange = await executorExchange.Task.WaitAsync(Wait);
            Assert.Equal(LivenessMode.ReportedProgress, exchange.LivenessMode);

            time.Advance(TimeSpan.FromSeconds(2));
            await broker.WaitForIdleAsync();
            Assert.Empty(fakeInvoker.Messages);
            exchange.ReportProgress();
            await WaitForAsync(() => fakeInvoker.Messages.Count == 1);

            time.Advance(Second);
            exchange.ReportProgress();
            await broker.WaitForIdleAsync();
            Assert.Single(fakeInvoker.Messages);
            time.Advance(Second);
            await WaitForAsync(() => fakeInvoker.Messages.Count == 2);

            await fakeInvoker.PublishRequestAsync(correlationId, "c:0:alive");
            await broker.WaitForIdleAsync();
            time.Advance(TimeSpan.FromSeconds(2));
            await broker.WaitForIdleAsync();
            Assert.Equal(2, fakeInvoker.Messages.Count);
            exchange.LivenessMode = LivenessMode.Automatic;
            await WaitForAsync(() => fakeInvoker.Messages.Count == 3);

            Assert.Equal(["c:0:alive", "c:0:alive", "c:0:alive"], fakeInvoker.Streams(TapResponses));
            Assert.False(exchange.Completion.IsCompleted);
        }

        // After its own last, a side repeats it as its heartbeat, even in reported-progress mode.
        [Fact]
        public async Task HeartbeatAfterOwnLastRepeatsItInEitherMode()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                DefaultLivenessMode = LivenessMode.ReportedProgress,
                OnStreamingCommandReceived = (_, _, _) => Responses(),
            };
            await executor.StartAsync();
            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:0:first:60:1");
            await WaitForAsync(() => fakeInvoker.Messages.Count == 1);

            time.Advance(Second);
            await WaitForAsync(() => fakeInvoker.Messages.Count == 2);
            time.Advance(Second);
            await WaitForAsync(() => fakeInvoker.Messages.Count == 3);

            Assert.Equal(["c:0:last", "c:0:last", "c:0:last"], fakeInvoker.Streams(TapResponses));
        }

        // While canceling, the heartbeat re-issues Canceled; silence then ends the exchange as canceled, with no Unresponsive.
        [Fact]
        public async Task CancelingReissuesCanceledAndEndsWithoutUnresponsive()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor"))
            {
                TimeProvider = time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return EndAfter(Task.Delay(Timeout.Infinite, exchange.CancellationToken));
                },
            };
            await executor.StartAsync();
            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:0:first:60:1");
            IExchangeHandle exchange = await executorExchange.Task.WaitAsync(Wait);
            time.Advance(Half);
            Task cancel = exchange.CancelAsync(new() { ["reason"] = "stop" });
            await WaitForAsync(() => fakeInvoker.Messages.Count == 1);

            time.Advance(Second);
            await WaitForAsync(() => fakeInvoker.Messages.Count == 2);
            time.Advance(Second);
            await WaitForAsync(() => fakeInvoker.Messages.Count == 3);
            time.Advance(Half);

            await cancel.WaitAsync(Wait);
            Assert.True(exchange.IsCanceled);
            Assert.False(exchange.HasTimedOut);
            await broker.WaitForIdleAsync();
            Assert.Equal(3, fakeInvoker.Messages.Count);
            Assert.All(fakeInvoker.Messages, m => Assert.Equal(("499", "stop"), (Property(m, AkriSystemProperties.Status), Property(m, "reason"))));
        }

        // Completeness check: an alive redelivered after a newer data entry carries a stale count and is
        // ignored, so a healthy stream still completes.
        [Fact]
        public async Task RedeliveredAliveDoesNotFailAStrictStream()
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            await using StrictExecutor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await fakeInvoker.PublishRequestAsync(correlationId, "c:0:first:10:1");
            await fakeInvoker.PublishRequestAsync(correlationId, "d:0", "a");
            await fakeInvoker.PublishRequestAsync(correlationId, "c:1:alive");
            await fakeInvoker.PublishRequestAsync(correlationId, "d:1", "b");
            await fakeInvoker.PublishRequestAsync(correlationId, "c:1:alive");
            await fakeInvoker.PublishRequestAsync(correlationId, "c:2:last");
            await WaitForAsync(() => fakeInvoker.Messages.Count == 3);

            Assert.Equal(["d:0", "d:1", "c:2:last"], fakeInvoker.Streams(TapResponses));
        }

        // An ended exchange keeps only its deadline and its 2 × T timers; its liveness timers stop, and a tombstone that
        // never ran gets none.
        [Fact]
        public async Task EndedExchangesKeepNoLivenessTimers()
        {
            InMemoryMqttBroker broker = new();
            ManualTimeProvider time = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { TimeProvider = time, OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            Guid completed = Guid.NewGuid();

            await fakeInvoker.PublishRequestAsync(completed, "c:0:first:10:1");
            await fakeInvoker.PublishRequestAsync(completed, "d:0", "a");
            await fakeInvoker.PublishRequestAsync(completed, "c:1:last");
            await fakeInvoker.PublishRequestAsync(Guid.NewGuid(), "c:2:last");
            await WaitForAsync(() => fakeInvoker.Messages.Count == 3);
            await broker.WaitForIdleAsync();

            Assert.Equal(["c:1:last", "d:0", "s:2"], fakeInvoker.Streams(TapResponses).Order());
            Assert.Equal(4, time.LiveTimerCount);
        }

        [Fact]
        public async Task LivenessSettingsAreValidated()
        {
            InMemoryMqttBroker broker = new();
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            await using Invoker invoker = new(new(), await broker.ConnectClientAsync("invoker"));

            foreach (TimeSpan invalid in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromSeconds(4_294_968) })
            {
                AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => invoker.InvokeStreamingCommandAsync(Requests("a"), livenessInterval: invalid));
                Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, error.Kind);
            }

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(Requests("a"), livenessInterval: TimeSpan.FromSeconds(4_294_967));
            Assert.Equal(LivenessMode.Automatic, exchange.LivenessMode);
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, Assert.Throws<AkriMqttException>(() => exchange.LivenessMode = LivenessMode.ReportedProgress).Kind);
            await ReadAllAsync(responses.Entries).WaitAsync(Wait);
            await exchange.Completion.WaitAsync(Wait);
        }

        // An executor limits a received liveness interval, and 3 × L, to what its timers support.
        [Theory]
        [InlineData(4_294_967_295u)]
        [InlineData(2_000_000u)]
        public async Task ExecutorLimitsALongLivenessInterval(uint seconds)
        {
            InMemoryMqttBroker broker = new();
            WireTap fakeInvoker = await WireTap.CreateAsync(broker, TapResponses);
            await using Executor executor = new(new(), await broker.ConnectClientAsync("executor")) { OnStreamingCommandReceived = (requests, _, _) => Echo(requests) };
            await executor.StartAsync();
            Guid correlationId = Guid.NewGuid();

            await fakeInvoker.PublishRequestAsync(correlationId, $"c:0:first:10:{seconds}");
            await fakeInvoker.PublishRequestAsync(correlationId, "d:0", "a");
            await fakeInvoker.PublishRequestAsync(correlationId, "c:1:last");
            await WaitForAsync(() => fakeInvoker.Messages.Count == 2);

            Assert.Equal(["d:0", "c:1:last"], fakeInvoker.Streams(TapResponses));
        }

        private static async IAsyncEnumerable<StreamEntry<string>> EndAfter(Task gate)
        {
            try
            {
                await gate;
            }
            catch (OperationCanceledException)
            {
            }

            yield break;
        }

        private static async IAsyncEnumerable<StreamEntry<string>> SecondThenOpen(Task second, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new("r0");
            await second;
            yield return new("r1");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        private static async IAsyncEnumerable<StreamEntry<string>> RespondThenWait(Task respond, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await respond;
            yield return new("first");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
