// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class OutboundStreamPumpTests
    {
        private const string CommandTopic = "cmd/run";
        private const string ResponseTopic = "clients/invoker-1/cmd/run";
        private static readonly TimeSpan Liveness = TimeSpan.FromSeconds(10);

        [Fact]
        public async Task EveryMessageGoesOutInOneSequenceAndLastCountsOnlyHandedOverData()
        {
            ScriptedMqttClient client = new() { Hold = m => StreamValue(m) == "d:0:3600:10" };
            ManualTimeProvider time = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: true, livenessInterval: Liveness);
            List<StreamingExtendedRequest<string>> requests = [new("a"), new("b")];
            CountingSource<StreamingExtendedRequest<string>> source = new(requests);

            Task run = pump.RunAsync(source);
            await WaitUntilAsync(() => pump.HandedOverDataCount == 1);

            time.Advance(Liveness);
            Task<OutboundPublishOutcome> alive = pump.SendHeartbeatIfDueAsync();
            await WaitUntilAsync(() => client.Published.Count == 2);
            Assert.Equal(OutboundPublishOutcome.Accepted, await alive);
            Assert.Equal(1, source.MoveNextCalls);

            client.Release(0);
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(["d:0:3600:10", "c:1:alive:3590:10", "d:1:3590:10", "c:2:last:3590:10"], client.Published.Select(StreamValue));
            Assert.Equal(2u, pump.HandedOverDataCount);
            Assert.True(pump.IsLastHandedOver);

            Assert.Equal([0u, 1u], requests.Select(r => r.Metadata.Index));
            List<HybridLogicalClock> timestamps = client.Published.Select(m => HybridLogicalClock.DecodeFromString("ts", m.UserProperties!.Single(p => p.Name == AkriSystemProperties.Timestamp).Value)).ToList();
            Assert.Equal(timestamps[0], requests[0].Metadata.Timestamp);
            Assert.Equal(timestamps[2], requests[1].Metadata.Timestamp);
            for (int i = 1; i < timestamps.Count; i++)
            {
                Assert.True(timestamps[i].CompareTo(timestamps[i - 1]) > 0);
            }

            Assert.All(client.Published, m =>
            {
                Assert.Equal(ResponseTopic, m.ResponseTopic);
                Assert.Contains(m.UserProperties!, p => p.Name == "$partition" && p.Value == "invoker-1");
            });
        }

        [Fact]
        public async Task DataWaitsForThePreviousPubackWhileControlAndStatusKeepTheirPlace()
        {
            ScriptedMqttClient client = new() { Hold = m => StreamValue(m) is "d:0" or "c:1:alive" };
            ManualTimeProvider time = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: false, livenessInterval: Liveness);

            Task run = pump.RunAsync(Responses("a", "b", "c"));
            await WaitUntilAsync(() => pump.HandedOverDataCount == 1);

            time.Advance(Liveness);
            _ = pump.SendHeartbeatIfDueAsync();
            await WaitUntilAsync(() => client.Published.Count == 2);

            client.Release(0);
            await Task.Delay(100);
            Task<OutboundPublishOutcome> canceled = pump.SendCanceledAsync(new Dictionary<string, string> { ["reason"] = "enough" });
            await Task.Delay(100);
            Assert.Equal(["d:0", "c:1:alive"], client.Published.Select(StreamValue));

            client.Release(1);
            Assert.Equal(OutboundPublishOutcome.Accepted, await canceled.WaitAsync(TimeSpan.FromSeconds(10)));
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(["d:0", "c:1:alive", "d:1", "s:0"], client.Published.Select(StreamValue));
            MqttApplicationMessage status = client.Published[3];
            Assert.Equal("499", UserProperty(status, AkriSystemProperties.Status));
            Assert.Equal("enough", UserProperty(status, "reason"));
            Assert.Null(UserProperty(status, AkriSystemProperties.Timestamp));
            Assert.False(pump.IsLastHandedOver);
        }

        [Fact]
        public async Task ProducerTakesTheNextEntryOnlyAfterThePuback()
        {
            ScriptedMqttClient client = new() { Hold = _ => true };
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: false);
            CountingSource<StreamingExtendedResponse<string>> source = new([new("a"), new("b")]);

            Task run = pump.RunAsync(source);
            await WaitUntilAsync(() => client.Published.Count == 1);
            await Task.Delay(100);
            Assert.Equal(1, source.MoveNextCalls);

            client.Release(0);
            await WaitUntilAsync(() => client.Published.Count == 2);
            Assert.Equal(2, source.MoveNextCalls);

            client.Release(1);
            await WaitUntilAsync(() => client.Published.Count == 3);
            client.Release(2);
            await run.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(["d:0", "d:1", "c:2:last"], client.Published.Select(StreamValue));
        }

        [Fact]
        public async Task NoMatchingSubscribersOnTheFirstRequestEndsWithNoAvailableStreamingExecutor()
        {
            ScriptedMqttClient client = new() { ReasonFor = _ => MqttClientPublishReasonCode.NoMatchingSubscribers };
            List<AkriMqttException> failures = [];
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: true, onFailed: failures.Add);
            CountingSource<StreamingExtendedRequest<string>> source = new([new("a"), new("b")]);

            NoAvailableStreamingExecutorException ex = await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(() => pump.RunAsync(source));

            Assert.Same(ex, Assert.Single(failures));
            Assert.Equal(1, source.MoveNextCalls);
            await Task.Delay(50);
            Assert.Equal(["d:0:3600"], client.Published.Select(StreamValue));
        }

        [Fact]
        public async Task NoMatchingSubscribersOnALaterResponseEndsWithNoAvailableStreamingInvokerAndSendsNothingFurther()
        {
            ScriptedMqttClient client = new() { ReasonFor = m => StreamValue(m) == "d:1" ? MqttClientPublishReasonCode.NoMatchingSubscribers : MqttClientPublishReasonCode.Success };
            List<AkriMqttException> failures = [];
            ManualTimeProvider time = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: false, livenessInterval: Liveness, onFailed: failures.Add);

            await Assert.ThrowsAsync<NoAvailableStreamingInvokerException>(() => pump.RunAsync(Responses("a", "b", "c")));

            time.Advance(Liveness);
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());
            Assert.Equal(OutboundPublishOutcome.NotSent, await pump.SendStatusAsync(new OutboundStatus(StreamStatusCode.Failed)));
            Assert.Single(failures);
            Assert.Equal(["d:0", "d:1"], client.Published.Select(StreamValue));
        }

        [Fact]
        public async Task NoMatchingSubscribersOnCanceledCompletesCancelingBecauseNoPeerIsLeft()
        {
            ScriptedMqttClient client = new() { ReasonFor = m => StreamValue(m) == "s:0" ? MqttClientPublishReasonCode.NoMatchingSubscribers : MqttClientPublishReasonCode.Success };
            List<AkriMqttException> failures = [];
            int noPeer = 0;
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(
                client,
                new ManualTimeProvider(),
                context,
                isRequestDirection: false,
                onFailed: failures.Add,
                onNoPeerAfterCancel: () => Interlocked.Increment(ref noPeer));

            Task run = pump.RunAsync(ResponsesThenWaitForever("a"));
            await WaitUntilAsync(() => pump.HandedOverDataCount == 1);

            Assert.Equal(OutboundPublishOutcome.NoMatchingSubscribers, await pump.SendCanceledAsync().WaitAsync(TimeSpan.FromSeconds(10)));
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, Volatile.Read(ref noPeer));
            Assert.Empty(failures);
            Assert.Null(pump.Failure);
            Assert.Equal(["d:0", "s:0"], client.Published.Select(StreamValue));
        }

        [Fact]
        public async Task RejectedDataPubackFailsTheExchangeAndSendsFailed()
        {
            ScriptedMqttClient client = new() { ReasonFor = m => StreamValue(m) == "d:1" ? MqttClientPublishReasonCode.QuotaExceeded : MqttClientPublishReasonCode.Success };
            List<AkriMqttException> failures = [];
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: false, onFailed: failures.Add);

            AkriMqttException ex = await Assert.ThrowsAsync<AkriMqttException>(() => pump.RunAsync(Responses("a", "b", "c")));

            Assert.Equal(AkriMqttErrorKind.MqttError, ex.Kind);
            Assert.False(ex.IsRemote);
            Assert.Contains("QuotaExceeded", ex.Message);
            Assert.Same(ex, Assert.Single(failures));
            await WaitUntilAsync(() => client.Published.Count == 3);
            Assert.Equal(["d:0", "d:1", "s:0"], client.Published.Select(StreamValue));
            Assert.Equal("500", UserProperty(client.Published[2], AkriSystemProperties.Status));
        }

        [Fact]
        public async Task ApplicationStreamFailureSendsFailedWithTheApplicationError()
        {
            ScriptedMqttClient client = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: false);

            StreamingApplicationException ex = await Assert.ThrowsAsync<StreamingApplicationException>(
                () => pump.RunAsync(ResponsesThenThrow(new StreamingApplicationException("BadContinuationPointInvalid", "{}", "history read failed"), "a")));

            Assert.Equal("BadContinuationPointInvalid", ex.ErrorCode);
            await WaitUntilAsync(() => client.Published.Count == 2);
            Assert.Equal(["d:0", "s:0"], client.Published.Select(StreamValue));
            MqttApplicationMessage failed = client.Published[1];
            Assert.Equal("500", UserProperty(failed, AkriSystemProperties.Status));
            Assert.Equal("BadContinuationPointInvalid", UserProperty(failed, "AppErrCode"));
            Assert.Equal("{}", UserProperty(failed, "AppErrPayload"));
        }

        [Fact]
        public async Task StreamThatWouldExceedTheIndexLimitFailsInsteadOfWrapping()
        {
            ScriptedMqttClient client = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: false, maxDataEntries: 2);

            AkriMqttException ex = await Assert.ThrowsAsync<AkriMqttException>(() => pump.RunAsync(Responses("a", "b", "c")));

            Assert.Equal(AkriMqttErrorKind.UnknownError, ex.Kind);
            await WaitUntilAsync(() => client.Published.Count == 3);
            Assert.Equal(["d:0", "d:1", "s:0"], client.Published.Select(StreamValue));
            Assert.Equal("500", UserProperty(client.Published[2], AkriSystemProperties.Status));
            Assert.Equal(2u, pump.HandedOverDataCount);
        }

        [Fact]
        public async Task ReportedProgressSendsAliveOnlyForNewProgressAndRevertsToRepeatingLastAfterLast()
        {
            ScriptedMqttClient client = new();
            ManualTimeProvider time = new();
            TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: false, livenessInterval: Liveness, livenessMode: LivenessMode.ReportedProgress);

            Task run = pump.RunAsync(ResponsesThenWait(finish.Task, "a"));
            await WaitUntilAsync(() => pump.HandedOverDataCount == 1);

            // The data entry was progress, but sending it cleared the record: no heartbeat without new progress.
            time.Advance(Liveness);
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());

            // Progress reported after L has passed goes out at once.
            pump.ReportProgress();
            await WaitUntilAsync(() => pump.LastOutboundTime == time.GetUtcNow());
            Assert.Equal("c:1:alive", StreamValue(client.Published[1]));

            // Progress reported before L waits for the next due heartbeat.
            pump.ReportProgress();
            time.Advance(Liveness / 2);
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());
            time.Advance(Liveness / 2);
            Assert.Equal(OutboundPublishOutcome.Accepted, await pump.SendHeartbeatIfDueAsync());

            // The alive cleared the progress again: silence.
            time.Advance(Liveness * 2);
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());

            finish.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            // After its own last, the producer repeats last on its timer without any progress.
            time.Advance(Liveness);
            Assert.Equal(OutboundPublishOutcome.Accepted, await pump.SendHeartbeatIfDueAsync());
            pump.ReportProgress();
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());

            Assert.Equal(["d:0", "c:1:alive", "c:1:alive", "c:1:last", "c:1:last"], client.Published.Select(StreamValue));
            Assert.All(client.Published.Skip(1), m => Assert.True(m.Payload.IsEmpty));
        }

        [Fact]
        public async Task AliveCarriesTheLivenessIntervalAsItsExpiryAndRequestFieldsOnTheRequestDirection()
        {
            ScriptedMqttClient client = new();
            ManualTimeProvider time = new();
            TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: true, livenessInterval: Liveness);

            Task run = pump.RunAsync(RequestsThenWait(finish.Task, "a"));
            await WaitUntilAsync(() => pump.HandedOverDataCount == 1);
            time.Advance(TimeSpan.FromSeconds(9));
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(OutboundPublishOutcome.Accepted, await pump.SendHeartbeatIfDueAsync());
            finish.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(["d:0:3600:10", "c:1:alive:3590:10", "c:1:last:3590:10"], client.Published.Select(StreamValue));
            Assert.Equal([3600u, 10u, 3590u], client.Published.Select(m => m.MessageExpiryInterval));
        }

        [Fact]
        public async Task WallClockSteppingBackMoreThanAMinuteNeverFaultsAndStampsStillStrictlyIncrease()
        {
            ScriptedMqttClient client = new();
            ManualTimeProvider time = new();
            TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DateTime ahead = DateTime.UtcNow + TimeSpan.FromMinutes(10);
            await using ApplicationContext context = new(new HybridLogicalClock(ahead));
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: true, livenessInterval: Liveness);

            Task run = pump.RunAsync(RequestsThenWait(finish.Task, "a"));
            await WaitUntilAsync(() => pump.HandedOverDataCount == 1);
            time.Advance(Liveness);
            Assert.Equal(OutboundPublishOutcome.Accepted, await pump.SendHeartbeatIfDueAsync());
            finish.SetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Null(pump.Failure);
            Assert.Equal(["d:0:3600:10", "c:1:alive:3590:10", "c:1:last:3590:10"], client.Published.Select(StreamValue));
            List<HybridLogicalClock> timestamps = client.Published.Select(m => HybridLogicalClock.DecodeFromString("ts", UserProperty(m, AkriSystemProperties.Timestamp)!)).ToList();
            Assert.All(timestamps, t => Assert.True(t.Timestamp >= HybridLogicalClock.FloorToMillisecondPrecision(ahead)));
            for (int i = 1; i < timestamps.Count; i++)
            {
                Assert.True(timestamps[i].CompareTo(timestamps[i - 1]) > 0);
            }
        }

        [Fact]
        public async Task EmptyRequestStreamFailsShallowlyWithoutPublishing()
        {
            ScriptedMqttClient client = new();
            List<AkriMqttException> failures = [];
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: true, onFailed: failures.Add);

            AkriMqttException ex = await Assert.ThrowsAsync<AkriMqttException>(() => pump.RunAsync(new CountingSource<StreamingExtendedRequest<string>>([])));

            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, ex.Kind);
            Assert.True(ex.IsShallow);
            Assert.Equal("requests", ex.PropertyName);
            Assert.Same(ex, Assert.Single(failures));
            await Task.Delay(100);
            Assert.Empty(client.Published);
            Assert.False(pump.IsLastHandedOver);
        }

        [Fact]
        public async Task EmptyResponseStreamPublishesLastAtIndexZero()
        {
            ScriptedMqttClient client = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, new ManualTimeProvider(), context, isRequestDirection: false);

            await pump.RunAsync(Responses()).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Null(pump.Failure);
            Assert.True(pump.IsLastHandedOver);
            Assert.Equal(["c:0:last"], client.Published.Select(StreamValue));
        }

        [Fact]
        public async Task RejectedLastPubackFailsTheStreamWithoutSendingFailedAfterLast()
        {
            ScriptedMqttClient client = new() { ReasonFor = m => StreamValue(m) == "c:2:last" ? MqttClientPublishReasonCode.QuotaExceeded : MqttClientPublishReasonCode.Success };
            List<AkriMqttException> failures = [];
            ManualTimeProvider time = new();
            await using ApplicationContext context = new();
            await using OutboundStreamPump<string> pump = CreatePump(client, time, context, isRequestDirection: false, livenessInterval: Liveness, onFailed: failures.Add);

            AkriMqttException ex = await Assert.ThrowsAsync<AkriMqttException>(() => pump.RunAsync(Responses("a", "b")).WaitAsync(TimeSpan.FromSeconds(10)));

            Assert.Equal(AkriMqttErrorKind.MqttError, ex.Kind);
            Assert.Contains("QuotaExceeded", ex.Message);
            Assert.Same(ex, Assert.Single(failures));
            Assert.Same(ex, pump.Failure);

            // No `Failed` status follows `last`, and no heartbeat repeats it once the stream has failed.
            time.Advance(Liveness);
            Assert.Equal(OutboundPublishOutcome.NotDue, await pump.SendHeartbeatIfDueAsync());
            await Task.Delay(100);
            Assert.Equal(["d:0", "d:1", "c:2:last"], client.Published.Select(StreamValue));
        }

        private static OutboundStreamPump<string> CreatePump(
            ScriptedMqttClient client,
            ManualTimeProvider time,
            ApplicationContext context,
            bool isRequestDirection,
            TimeSpan? livenessInterval = null,
            LivenessMode livenessMode = LivenessMode.Automatic,
            uint maxDataEntries = uint.MaxValue,
            Action<AkriMqttException>? onFailed = null,
            Action? onNoPeerAfterCancel = null)
        {
            return new OutboundStreamPump<string>(new OutboundStreamPumpOptions
            {
                MqttClient = client,
                ApplicationContext = context,
                Serializer = new StringSerializer(),
                Topic = isRequestDirection ? CommandTopic : ResponseTopic,
                CorrelationId = Guid.NewGuid(),
                IsRequestDirection = isRequestDirection,
                ExchangeDeadline = time.GetUtcNow() + TimeSpan.FromHours(1),
                ResponseTopic = isRequestDirection ? ResponseTopic : null,
                Partition = isRequestDirection ? "invoker-1" : null,
                LivenessInterval = livenessInterval,
                LivenessMode = livenessMode,
                TimeProvider = time,
                MaxDataEntries = maxDataEntries,
                OnFailed = onFailed,
                OnNoPeerAfterCancel = onNoPeerAfterCancel,
            });
        }

        private static string? StreamValue(MqttApplicationMessage message) => UserProperty(message, StreamHeaderCodec.StreamPropertyName);

        private static string? UserProperty(MqttApplicationMessage message, string name) =>
            message.UserProperties?.FirstOrDefault(p => p.Name == name)?.Value;

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "The condition was not met in time.");
                await Task.Delay(5);
            }
        }

#pragma warning disable CS1998 // Async iterators without awaits are intentional test sources.
        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Responses(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                yield return new StreamingExtendedResponse<string>(payload);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> ResponsesThenThrow(Exception error, params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                yield return new StreamingExtendedResponse<string>(payload);
            }

            throw error;
        }
#pragma warning restore CS1998

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> ResponsesThenWaitForever(string payload, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new StreamingExtendedResponse<string>(payload);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> ResponsesThenWait(Task finish, string payload)
        {
            yield return new StreamingExtendedResponse<string>(payload);
            await finish;
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> RequestsThenWait(Task finish, string payload)
        {
            yield return new StreamingExtendedRequest<string>(payload);
            await finish;
        }

        private sealed class CountingSource<T>(IReadOnlyList<T> items) : IAsyncEnumerable<T>
        {
            private int _moveNextCalls;

            public int MoveNextCalls => Volatile.Read(ref _moveNextCalls);

            public async IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            {
                foreach (T item in items)
                {
                    Interlocked.Increment(ref _moveNextCalls);
                    await Task.Yield();
                    yield return item;
                }

                Interlocked.Increment(ref _moveNextCalls);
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

        private sealed class ManualTimeProvider : TimeProvider
        {
            private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            public override DateTimeOffset GetUtcNow() => _now;

            public void Advance(TimeSpan delta) => _now += delta;
        }

        // Records every publish in call order; a held publish completes only when released.
        private sealed class ScriptedMqttClient : IMqttPubSubClient
        {
            private readonly object _lock = new();
            private readonly List<MqttApplicationMessage> _published = [];
            private readonly List<TaskCompletionSource<MqttClientPublishResult>> _pubacks = [];
            private readonly List<MqttClientPublishResult> _results = [];

            public Func<MqttApplicationMessage, bool>? Hold { get; init; }

            public Func<MqttApplicationMessage, MqttClientPublishReasonCode>? ReasonFor { get; init; }

            public event Func<MqttApplicationMessageReceivedEventArgs, Task>? ApplicationMessageReceivedAsync
            {
                add { }
                remove { }
            }

            public string? ClientId => "test-client";

            public MqttProtocolVersion ProtocolVersion => MqttProtocolVersion.V500;

            public IReadOnlyList<MqttApplicationMessage> Published
            {
                get
                {
                    lock (_lock)
                    {
                        return [.. _published];
                    }
                }
            }

            public Task<MqttClientPublishResult> PublishAsync(MqttApplicationMessage applicationMessage, CancellationToken cancellationToken = default)
            {
                MqttClientPublishResult result = new(null, ReasonFor?.Invoke(applicationMessage) ?? MqttClientPublishReasonCode.Success, string.Empty, []);
                TaskCompletionSource<MqttClientPublishResult> puback = new(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_lock)
                {
                    _published.Add(applicationMessage);
                    _pubacks.Add(puback);
                    _results.Add(result);
                }

                if (Hold?.Invoke(applicationMessage) != true)
                {
                    puback.TrySetResult(result);
                }

                return puback.Task.WaitAsync(cancellationToken);
            }

            public void Release(int index)
            {
                lock (_lock)
                {
                    _pubacks[index].TrySetResult(_results[index]);
                }
            }

            public Task<MqttClientSubscribeResult> SubscribeAsync(MqttClientSubscribeOptions options, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<MqttClientUnsubscribeResult> UnsubscribeAsync(MqttClientUnsubscribeOptions options, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;

            public ValueTask DisposeAsync(bool disposing) => ValueTask.CompletedTask;

            public ValueTask DisposeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

            public ValueTask DisposeAsync(bool disposing, CancellationToken cancellationToken) => ValueTask.CompletedTask;

        }
    }
}
