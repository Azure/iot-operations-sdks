// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Azure.Iot.Operations.Mqtt.Session;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using TestEnvoys;

namespace Azure.Iot.Operations.Protocol.IntegrationTests
{
    // Live-broker coverage of ADR 25 liveness, exchange timeout, and complete delivery. Every test resolves a unique {testId}
    // topic token so concurrent runs against the same broker never share a topic or a shared-subscription group.
    public partial class StreamingIntegrationTests
    {
        [CommandTopic("rpc/streaming/it/liveness/{testId}")]
        internal sealed class LivenessItInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "livenessIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/liveness/{testId}")]
        internal sealed class LivenessItExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "livenessIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/timeout/{testId}")]
        internal sealed class TimeoutItInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "timeoutIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/timeout/{testId}")]
        internal sealed class TimeoutItExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "timeoutIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/complete/{testId}")]
        [CompleteDelivery]
        internal sealed class CompleteDeliveryItInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "completeIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/complete/{testId}")]
        [CompleteDelivery]
        internal sealed class CompleteDeliveryItExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "completeIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/failover-strict/{testId}")]
        [CompleteDelivery]
        internal sealed class StrictFailoverItInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "failoverStrictIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/failover-strict/{testId}")]
        [CompleteDelivery]
        [ServiceGroupId("failover-strict")]
        internal sealed class StrictFailoverItExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "failoverStrictIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/failover-permissive/{testId}")]
        internal sealed class PermissiveFailoverItInvoker(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandInvoker<string, string>(applicationContext, mqttClient, "failoverPermissiveIt", new Utf8JsonSerializer());

        [CommandTopic("rpc/streaming/it/failover-permissive/{testId}")]
        [ServiceGroupId("failover-permissive")]
        internal sealed class PermissiveFailoverItExecutor(ApplicationContext applicationContext, IMqttPubSubClient mqttClient)
            : StreamingCommandExecutor<string, string>(applicationContext, mqttClient, "failoverPermissiveIt", new Utf8JsonSerializer());

        // An executor in automatic liveness mode stays silent for longer than 3x the liveness interval before producing; only
        // its SDK-generated c:0:alive heartbeats, relayed by the broker, keep the invoker's liveness timer from firing.
        [Fact]
        public async Task Liveness_AutomaticHeartbeatsKeepQuietExchangeAlive()
        {
            string testId = Guid.NewGuid().ToString("N");
            TimeSpan livenessInterval = TimeSpan.FromSeconds(1);
            TimeSpan quietPeriod = TimeSpan.FromMilliseconds(3800);

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using WireTap responseTap = await WireTap.CreateAsync($"clients/{invokerMqttClient.ClientId}/rpc/streaming/it/liveness/{testId}");

            await using LivenessItExecutor executor = new(new(), executorMqttClient)
            {
                DefaultLivenessMode = LivenessMode.Automatic,
                OnStreamingCommandReceived = (_, _, exchange) => QuietThenRespond(quietPeriod, 3, exchange.CancellationToken),
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            await using LivenessItInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            Stopwatch elapsed = Stopwatch.StartNew();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
                GetStringRequestStream(1),
                exchangeTimeout: TimeSpan.FromSeconds(20),
                livenessInterval: livenessInterval);

            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);
            elapsed.Stop();

            Assert.True(elapsed.Elapsed >= quietPeriod - TimeSpan.FromMilliseconds(200), $"The exchange completed after only {elapsed.Elapsed}.");
            Assert.False(exchange.HasTimedOut);
            Assert.Equal(["Response 0", "Response 1", "Response 2"], received.Select(r => r.Payload));
            for (int i = 0; i < received.Count; i++)
            {
                Assert.Equal((uint)i, received[i].Metadata.Index);
                Assert.NotNull(received[i].Metadata.Timestamp);
                if (i > 0)
                {
                    Assert.True(
                        received[i].Metadata.Timestamp!.CompareTo(received[i - 1].Metadata.Timestamp!) > 0,
                        $"Response {i}'s HLC timestamp does not follow response {i - 1}'s.");
                }
            }

            // At least two heartbeats are needed to bridge a 3.8 s silence with a 3 s liveness window.
            Assert.True(
                await responseTap.WaitForCountAsync(m => m.Stream == "c:0:alive", 2),
                $"Expected at least 2 c:0:alive heartbeats over the broker, saw {responseTap.Count(m => m.Stream == "c:0:alive")}.");
            Assert.DoesNotContain(responseTap.Snapshot(), m => m.Status != null);
        }

        // The executor's handler reports progress once and then hangs: its heartbeats stop, the invoker's liveness timer fires,
        // and the invoker announces Unresponsive (408), which the executor receives over the broker as a remote liveness timeout.
        [Fact]
        public async Task Liveness_ReportedProgressDetectsHungExecutorAndAnnouncesUnresponsive()
        {
            string testId = Guid.NewGuid().ToString("N");

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using WireTap requestTap = await WireTap.CreateAsync($"rpc/streaming/it/liveness/{testId}");
            await using WireTap responseTap = await WireTap.CreateAsync($"clients/{invokerMqttClient.ClientId}/rpc/streaming/it/liveness/{testId}");

            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using LivenessItExecutor executor = new(new(), executorMqttClient)
            {
                DefaultLivenessMode = LivenessMode.Automatic,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    exchange.LivenessMode = LivenessMode.ReportedProgress;
                    executorExchange.TrySetResult(exchange);
                    return RespondOnceReportProgressThenHang(exchange);
                },
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            await using LivenessItInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
                GetStringRequestStream(1),
                exchangeTimeout: TimeSpan.FromSeconds(25),
                livenessInterval: TimeSpan.FromSeconds(1));

            var (received, error) = await CollectUntilFaultAsync(responses.Entries);
            TimeSpan silence = error.ElapsedSinceLastEntry;

            Assert.Equal(["d0"], received.Select(r => r.Payload));
            Assert.Equal(0u, received[0].Metadata.Index);

            AkriMqttException invokerError = Assert.IsType<AkriMqttException>(error.Exception);
            Assert.Equal(AkriMqttErrorKind.Timeout, invokerError.Kind);
            Assert.Equal("LivenessInterval", invokerError.TimeoutName);
            Assert.False(invokerError.IsRemote);
            Assert.True(silence >= TimeSpan.FromMilliseconds(2500), $"The invoker gave up after only {silence} of silence.");
            Assert.True(silence < TimeSpan.FromSeconds(10), $"The invoker took {silence} to detect the hung executor.");

            AkriMqttException invokerCompletion = await Assert.ThrowsAsync<AkriMqttException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal("LivenessInterval", invokerCompletion.TimeoutName);
            Assert.True(exchange.HasTimedOut);

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            AkriMqttException executorError = await Assert.ThrowsAsync<AkriMqttException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.Timeout, executorError.Kind);
            Assert.Equal("LivenessInterval", executorError.TimeoutName);
            Assert.True(executorError.IsRemote);
            Assert.True(executorSide.HasTimedOut);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);

            // On the wire: exactly one progress-driven heartbeat after d:0, then the invoker's Unresponsive announcement.
            Assert.True(
                await requestTap.WaitForCountAsync(m => m.Status == "408" && m.Stream != null && m.Stream.StartsWith("s:0:", StringComparison.Ordinal)),
                "Expected the invoker's 408 Unresponsive status (s:0) on the command topic.");
            Assert.Equal(1, responseTap.Count(m => m.Stream == "c:1:alive"));
        }

        // Without liveness, neither side tells the other about a timeout: each reaches its own exchange timeout locally.
        [Fact]
        public async Task ExchangeTimeout_TerminatesBothSidesIndependentlyWithoutWireStatus()
        {
            string testId = Guid.NewGuid().ToString("N");

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using WireTap requestTap = await WireTap.CreateAsync($"rpc/streaming/it/timeout/{testId}");
            await using WireTap responseTap = await WireTap.CreateAsync($"clients/{invokerMqttClient.ClientId}/rpc/streaming/it/timeout/{testId}");

            TaskCompletionSource<IExchangeHandle> executorExchange = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await using TimeoutItExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return RespondOnceThenStall(exchange.CancellationToken);
                },
            };
            executor.TopicTokenMap["testId"] = testId;
            await executor.StartAsync();

            await using TimeoutItInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            Stopwatch elapsed = Stopwatch.StartNew();
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(1), exchangeTimeout: TimeSpan.FromSeconds(2));

            var (received, error) = await CollectUntilFaultAsync(responses.Entries);
            elapsed.Stop();

            Assert.Equal(["d0"], received.Select(r => r.Payload));

            AkriMqttException invokerError = Assert.IsType<AkriMqttException>(error.Exception);
            Assert.Equal(AkriMqttErrorKind.Timeout, invokerError.Kind);
            Assert.Equal("ExchangeTimeout", invokerError.TimeoutName);
            Assert.False(invokerError.IsRemote);
            Assert.True(exchange.HasTimedOut);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(1500), $"The invoker timed out after only {elapsed.Elapsed}.");

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            AkriMqttException executorError = await Assert.ThrowsAsync<AkriMqttException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.Timeout, executorError.Kind);
            Assert.Equal("ExchangeTimeout", executorError.TimeoutName);
            Assert.False(executorError.IsRemote);
            Assert.True(executorSide.HasTimedOut);

            // Give any (non-conforming) post-timeout status time to cross the broker before checking that none was sent.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.DoesNotContain(requestTap.Snapshot(), m => m.Status != null);
            Assert.DoesNotContain(responseTap.Snapshot(), m => m.Status != null);
        }

        [Fact]
        public async Task CompleteDelivery_FullExchangeAndEmptyResponseStreamMetadata()
        {
            string testId = Guid.NewGuid().ToString("N");

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executorMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            await using CompleteDeliveryItExecutor executor = new(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) => EchoUnlessEmptyRequested(requests, exchange.CancellationToken),
            };
            executor.TopicTokenMap["testId"] = testId;
            Assert.True(executor.RequireCompleteStream);
            await executor.StartAsync();

            await using CompleteDeliveryItInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;
            Assert.True(invoker.RequireCompleteStream);

            // (a) A multi-entry exchange completes under strict completeness on both sides.
            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(GetStringRequestStream(3), exchangeTimeout: TimeSpan.FromSeconds(20));
            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(["echo Message 0", "echo Message 1", "echo Message 2"], received.Select(r => r.Payload));
            Assert.Equal([0u, 1u, 2u], received.Select(r => r.Metadata.Index));
            ResponseStreamMetadata metadata = await responses.StreamMetadata.WaitAsync(Wait);
            Assert.Equal("application/json", metadata.ContentType);
            Assert.Equal(MqttPayloadFormatIndicator.CharacterData, metadata.PayloadFormatIndicator);

            // (b) An empty response stream (c:0:last only) completes normally, and its stream metadata has no content type.
            var (emptyResponses, emptyExchange) = await invoker.InvokeStreamingCommandAsync(
                GetSingleRequest(EmptyResponseRequest),
                exchangeTimeout: TimeSpan.FromSeconds(20));
            List<StreamingExtendedResponse<string>> emptyReceived = await ReadAllAsync(emptyResponses.Entries);
            await emptyExchange.Completion.WaitAsync(Wait);

            Assert.Empty(emptyReceived);
            ResponseStreamMetadata emptyMetadata = await emptyResponses.StreamMetadata.WaitAsync(Wait);
            Assert.Null(emptyMetadata.ContentType);

            // (c) Strict completeness cannot be turned off for a complete-delivery command, on either side.
            AkriMqttException invokerConfigError = Assert.Throws<AkriMqttException>(() => new CompleteDeliveryItInvoker(new(), invokerMqttClient) { RequireCompleteStream = false });
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, invokerConfigError.Kind);
            Assert.True(invokerConfigError.IsShallow);
            Assert.False(invokerConfigError.IsRemote);

            AkriMqttException executorConfigError = Assert.Throws<AkriMqttException>(() => new CompleteDeliveryItExecutor(new(), executorMqttClient)
            {
                OnStreamingCommandReceived = (_, _, _) => throw new InvalidOperationException("never invoked"),
                RequireCompleteStream = false,
            });
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, executorConfigError.Kind);
            Assert.True(executorConfigError.IsShallow);
            Assert.False(executorConfigError.IsRemote);
        }

        // Executor 1 receives request[0] and leaves the $share group before Executor 2 joins it; request[1] then reaches
        // Executor 2, which, under complete delivery, rejects the takeover with Incomplete without invoking its handler.
        [Fact]
        public async Task CompleteDelivery_SequentialExecutorFailoverRejectedWithIncomplete()
        {
            string testId = Guid.NewGuid().ToString("N");

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executor1MqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executor2MqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using WireTap responseTap = await WireTap.CreateAsync($"clients/{invokerMqttClient.ClientId}/rpc/streaming/it/failover-strict/{testId}");

            TaskCompletionSource<string> executor1FirstRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource releaseSecondRequest = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int executor2Invocations = 0;

            await using StrictFailoverItExecutor executor1 = new(new(), executor1MqttClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) => TakeFirstRequestThenStall(requests, executor1FirstRequest, exchange.CancellationToken),
            };
            executor1.TopicTokenMap["testId"] = testId;

            await using StrictFailoverItExecutor executor2 = new(new(), executor2MqttClient)
            {
                OnStreamingCommandReceived = (_, _, _) =>
                {
                    Interlocked.Increment(ref executor2Invocations);
                    return GetStringResponseStream(1);
                },
            };
            executor2.TopicTokenMap["testId"] = testId;

            await executor1.StartAsync();

            await using StrictFailoverItInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
                GetTwoRequestsSecondGated(releaseSecondRequest),
                exchangeTimeout: TimeSpan.FromSeconds(20));

            Assert.Equal("request 0", await executor1FirstRequest.Task.WaitAsync(Wait));

            // Sequential membership: Executor 1 leaves the group before Executor 2 joins it, so the broker cannot round-robin.
            await executor1.StopAsync();
            await executor2.StartAsync();
            releaseSecondRequest.TrySetResult();

            var (received, error) = await CollectUntilFaultAsync(responses.Entries);

            Assert.Empty(received);
            StreamIncompleteException incomplete = Assert.IsType<StreamIncompleteException>(error.Exception);
            Assert.True(incomplete.IsRemote);
            Assert.Equal(1u, incomplete.ActualIndex);
            await Assert.ThrowsAsync<StreamIncompleteException>(() => exchange.Completion.WaitAsync(Wait));

            Assert.Equal(0, Volatile.Read(ref executor2Invocations));
            Assert.True(await responseTap.WaitForCountAsync(m => m.Status == "412" && m.Stream == "s:1"), "Expected Executor 2's 412 Incomplete status (s:1).");
        }

        // TLA+ Fix 2: in permissive mode the invoker's request stream is already closed (d:0, c:1:last) when its executor
        // crashes. Its post-last liveness heartbeat repeats c:1:last, which the broker routes to the replacement; the
        // replacement holds nothing for the correlation and must answer Incomplete rather than let the invoker wait or
        // complete with no responses.
        [Fact]
        public async Task PermissiveMode_OrphanedPostLastHeartbeatToReplacementExecutorReturnsIncomplete()
        {
            string testId = Guid.NewGuid().ToString("N");
            string requestTopic = $"rpc/streaming/it/failover-permissive/{testId}";

            await using MqttSessionClient invokerMqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executor1MqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();
            await using MqttSessionClient executor2MqttClient = await ClientFactory.CreateSessionClientFromEnvAsync();

            // A plain (non-shared) subscriber on the command topic: it records the invoker's heartbeats, and it keeps the
            // broker from answering a heartbeat published between Executor 1 leaving and Executor 2 joining with
            // `no matching subscribers`.
            await using WireTap requestTap = await WireTap.CreateAsync(requestTopic);
            await using WireTap responseTap = await WireTap.CreateAsync($"clients/{invokerMqttClient.ClientId}/{requestTopic}");

            TaskCompletionSource<int> executor1RequestStreamClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int executor2Invocations = 0;

            await using PermissiveFailoverItExecutor executor1 = new(new(), executor1MqttClient)
            {
                OnStreamingCommandReceived = (requests, _, exchange) => DrainRequestsThenStall(requests, executor1RequestStreamClosed, exchange.CancellationToken),
            };
            executor1.TopicTokenMap["testId"] = testId;
            Assert.False(executor1.RequireCompleteStream);

            await using PermissiveFailoverItExecutor executor2 = new(new(), executor2MqttClient)
            {
                OnStreamingCommandReceived = (_, _, _) =>
                {
                    Interlocked.Increment(ref executor2Invocations);
                    return GetStringResponseStream(1);
                },
            };
            executor2.TopicTokenMap["testId"] = testId;

            await executor1.StartAsync();

            await using PermissiveFailoverItInvoker invoker = new(new(), invokerMqttClient);
            invoker.TopicTokenMap["testId"] = testId;
            Assert.False(invoker.RequireCompleteStream);

            var (responses, exchange) = await invoker.InvokeStreamingCommandAsync(
                GetStringRequestStream(1),
                exchangeTimeout: TimeSpan.FromSeconds(20),
                livenessInterval: TimeSpan.FromSeconds(1));

            // Executor 1 received d:0 and c:1:last, and then crashes without responding. Disconnecting its client keeps its
            // still-active exchange (and its 3 * L liveness timer) from emitting a 408 that would race Executor 2's 412.
            Assert.Equal(1, await executor1RequestStreamClosed.Task.WaitAsync(Wait));
            await executor1.StopAsync();
            await executor1MqttClient.DisconnectAsync();
            await executor2.StartAsync();
            Stopwatch sinceReplacement = Stopwatch.StartNew();

            var (received, error) = await CollectUntilFaultAsync(responses.Entries);
            sinceReplacement.Stop();

            Assert.Empty(received);
            StreamIncompleteException incomplete = Assert.IsType<StreamIncompleteException>(error.Exception);
            Assert.True(incomplete.IsRemote);
            Assert.Equal(1u, incomplete.ActualIndex);
            await Assert.ThrowsAsync<StreamIncompleteException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(sinceReplacement.Elapsed < TimeSpan.FromSeconds(3), $"The replacement answered only after {sinceReplacement.Elapsed}.");

            Assert.Equal(0, Volatile.Read(ref executor2Invocations));
            Assert.True(
                await requestTap.WaitForCountAsync(m => m.Stream != null && m.Stream.StartsWith("c:1:last:", StringComparison.Ordinal), 2),
                "Expected the original c:1:last and at least one repeated c:1:last heartbeat on the command topic.");
            Assert.True(await responseTap.WaitForCountAsync(m => m.Status == "412" && m.Stream == "s:1"), "Expected Executor 2's 412 Incomplete status (s:1).");
        }

        private const string EmptyResponseRequest = "empty";

        private static readonly TimeSpan TapWait = TimeSpan.FromSeconds(5);

        private sealed record TappedMessage(string Topic, string? Stream, string? Status);

        private sealed record StreamFault(Exception? Exception, TimeSpan ElapsedSinceLastEntry);

        // A passive MQTT subscriber that records the __stream and __stat properties of every message on a topic filter.
        private sealed class WireTap : IAsyncDisposable
        {
            private readonly MqttSessionClient _client;
            private readonly ConcurrentQueue<TappedMessage> _messages = new();

            private WireTap(MqttSessionClient client)
            {
                _client = client;
                _client.ApplicationMessageReceivedAsync += OnMessageAsync;
            }

            public static async Task<WireTap> CreateAsync(string topicFilter)
            {
                WireTap tap = new(await ClientFactory.CreateSessionClientFromEnvAsync());
                await tap._client.SubscribeAsync(new MqttClientSubscribeOptions(new MqttTopicFilter(topicFilter, MqttQualityOfServiceLevel.AtLeastOnce)));
                return tap;
            }

            public IReadOnlyList<TappedMessage> Snapshot() => [.. _messages];

            public int Count(Func<TappedMessage, bool> predicate) => _messages.Count(predicate);

            // The tap is a separate subscriber, so a message the envoys have already acted on may not have reached it yet.
            public async Task<bool> WaitForCountAsync(Func<TappedMessage, bool> predicate, int minimumCount = 1)
            {
                Stopwatch elapsed = Stopwatch.StartNew();
                while (Count(predicate) < minimumCount)
                {
                    if (elapsed.Elapsed > TapWait)
                    {
                        return false;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(20));
                }

                return true;
            }

            public async ValueTask DisposeAsync()
            {
                _client.ApplicationMessageReceivedAsync -= OnMessageAsync;
                await _client.DisposeAsync();
            }

            private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
            {
                MqttApplicationMessage message = args.ApplicationMessage;
                _messages.Enqueue(new TappedMessage(
                    message.Topic,
                    message.UserProperties?.FirstOrDefault(p => p.Name == "__stream")?.Value,
                    message.UserProperties?.FirstOrDefault(p => p.Name == "__stat")?.Value));
                return Task.CompletedTask;
            }
        }

        // Collects entries until the stream ends; returns the error it ended with (if any) and how long after the last entry.
        private static async Task<(List<T> Entries, StreamFault Fault)> CollectUntilFaultAsync<T>(IAsyncEnumerable<T> entries)
        {
            List<T> received = new();
            Stopwatch sinceLastEntry = Stopwatch.StartNew();
            using CancellationTokenSource timeout = new(Wait);
            try
            {
                await foreach (T entry in entries.WithCancellation(timeout.Token))
                {
                    received.Add(entry);
                    sinceLastEntry.Restart();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !timeout.IsCancellationRequested)
            {
                return (received, new StreamFault(ex, sinceLastEntry.Elapsed));
            }

            return (received, new StreamFault(null, sinceLastEntry.Elapsed));
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetSingleRequest(string payload)
        {
            await Task.Yield();
            yield return new(payload);
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> GetTwoRequestsSecondGated(TaskCompletionSource gate)
        {
            yield return new("request 0");
            await gate.Task.WaitAsync(Wait);
            yield return new("request 1");
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> QuietThenRespond(
            TimeSpan quietPeriod,
            int responseCount,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Delay(quietPeriod, cancellationToken);
            for (int i = 0; i < responseCount; i++)
            {
                yield return new($"Response {i}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> RespondOnceReportProgressThenHang(IExchangeHandle exchange)
        {
            yield return new("d0");
            await Task.Delay(TimeSpan.FromMilliseconds(800), exchange.CancellationToken);
            exchange.ReportProgress();

            // Hung: no further progress is reported until the exchange ends.
            await Task.Delay(Timeout.Infinite, exchange.CancellationToken);
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> RespondOnceThenStall([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new("d0");
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoUnlessEmptyRequested(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            List<string> payloads = new();
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(cancellationToken))
            {
                payloads.Add(request.Payload);
            }

            if (payloads is [EmptyResponseRequest])
            {
                yield break;
            }

            foreach (string payload in payloads)
            {
                yield return new($"echo {payload}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> TakeFirstRequestThenStall(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            TaskCompletionSource<string> firstRequest,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await using (IAsyncEnumerator<ReceivedStreamingExtendedRequest<string>> enumerator = requests.GetAsyncEnumerator(cancellationToken))
            {
                if (await enumerator.MoveNextAsync())
                {
                    firstRequest.TrySetResult(enumerator.Current.Payload);
                }
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> DrainRequestsThenStall(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            TaskCompletionSource<int> requestStreamClosed,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int count = 0;
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(cancellationToken))
            {
                count++;
            }

            requestStreamClosed.TrySetResult(count);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }
}
