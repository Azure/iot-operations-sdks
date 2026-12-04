// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;
using Azure.Iot.Operations.Protocol.Streaming;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // End-to-end lifecycle, liveness, cancellation, flow control, and wire-violation tests (ADR 25) of the production
    // StreamingCommandInvoker and StreamingCommandExecutor over the in-memory broker. Timers run on a ManualTimeProvider, so
    // virtual time moves only when a test advances it.
    public class StreamingLifecycleAndFlowTests
    {
        private const string Tenant = "t1";
        private const string RawResponseTopic = "raw/responses";

        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan L = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LongExchange = TimeSpan.FromSeconds(3600);
        private static readonly DateTime RawClockBase = DateTime.UtcNow;

        [CommandTopic("lifecycle/{tenant}/run")]
        private sealed class LcInvoker(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandInvoker<string, string>(context, client, "lifecycle", new TextSerializer());

        [CommandTopic("lifecycle/{tenant}/run")]
        private sealed class LcExecutor(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandExecutor<string, string>(context, client, "lifecycle", new TextSerializer());

        private sealed class UnaryInvoker(ApplicationContext context, IMqttPubSubClient client)
            : CommandInvoker<string, string>(context, client, "unary", new TextSerializer());

        private sealed class UnaryExecutor(ApplicationContext context, IMqttPubSubClient client)
            : CommandExecutor<string, string>(context, client, "unary", new TextSerializer());

        // ---------------------------------------------------------------------------------------------------------------------
        // 1. Full duplex and concurrent exchanges
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task ReactiveRequestSentOnlyAfterEachResponseDoesNotDeadlockTheInvocation()
        {
            const int rounds = 4;
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Echo(requests);
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            ConcurrentQueue<string> log = new();
            using SemaphoreSlim responseReceived = new(0);
            using CancellationTokenSource timeout = new(Wait);

            async IAsyncEnumerable<StreamingExtendedRequest<string>> ReactiveRequests()
            {
                for (int i = 0; i < rounds; i++)
                {
                    log.Enqueue($"send {i}");
                    yield return new StreamingExtendedRequest<string>($"ping {i}");

                    // request[i + 1] is produced only in reaction to response[i].
                    await responseReceived.WaitAsync(timeout.Token);
                }
            }

            // Returns after request[0] is accepted; waiting for the whole request stream here would deadlock.
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(ReactiveRequests(), exchangeTimeout: LongExchange).WaitAsync(Wait);

            await foreach (StreamingExtendedResponse<string> response in responses.Entries.WithCancellation(timeout.Token))
            {
                log.Enqueue($"recv {response.Metadata.Index}:{response.Payload}");
                responseReceived.Release();
            }

            await exchange.Completion.WaitAsync(Wait);
            await (await executorExchange.Task.WaitAsync(Wait)).Completion.WaitAsync(Wait);

            List<string> expected = [];
            for (int i = 0; i < rounds; i++)
            {
                expected.Add($"send {i}");
                expected.Add($"recv {i}:echo ping {i}");
            }

            Assert.Equal(expected, log);
        }

        [Fact]
        public async Task ConcurrentExchangesWithDifferentTopicTokensAndLengthsStayIsolated()
        {
            const int exchanges = 5;
            await using Harness h = await Harness.CreateAsync();
            ConcurrentDictionary<Guid, RequestStreamMetadata> requestMetadata = new();
            ConcurrentDictionary<Guid, ConcurrentQueue<string>> requestTags = new();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, metadata, _) =>
                {
                    requestMetadata[metadata.CorrelationId] = metadata;
                    return TaggedEcho(requests, metadata, requestTags.GetOrAdd(metadata.CorrelationId, _ => new ConcurrentQueue<string>()));
                },
            };
            await executor.StartAsync();

            // No resident tenant token: each invocation supplies its own.
            await using LcInvoker invoker = new(h.Context, h.InvokerClient) { TimeProvider = h.Time };
            Guid[] correlationIds = Enumerable.Range(0, exchanges).Select(_ => Guid.NewGuid()).ToArray();

            async Task<(List<StreamingExtendedResponse<string>> Responses, ResponseStreamMetadata Metadata)> RunAsync(int i)
            {
                (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(
                    TaggedRequests(i, count: i + 1),
                    new Dictionary<string, string> { ["tenant"] = $"t{i}" },
                    exchangeTimeout: LongExchange,
                    correlationId: correlationIds[i]);

                List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
                await exchange.Completion.WaitAsync(Wait);
                return (received, await responses.StreamMetadata.WaitAsync(Wait));
            }

            (List<StreamingExtendedResponse<string>> Responses, ResponseStreamMetadata Metadata)[] results =
                await Task.WhenAll(Enumerable.Range(0, exchanges).Select(RunAsync)).WaitAsync(Wait);

            for (int i = 0; i < exchanges; i++)
            {
                List<StreamingExtendedResponse<string>> responses = results[i].Responses;
                Assert.Equal(Enumerable.Range(0, i + 1).Select(j => $"t{i}:x{i}-{j}"), responses.Select(r => r.Payload));
                Assert.Equal(Enumerable.Range(0, i + 1).Select(j => (uint)j), responses.Select(r => r.Metadata.Index));
                Assert.All(responses, r =>
                {
                    Assert.Equal(i.ToString(CultureInfo.InvariantCulture), r.Metadata.UserData["exchange"]);
                    Assert.Equal($"t{i}", r.Metadata.UserData["tenant"]);
                });
                Assert.Equal(Enumerable.Range(0, i + 1).Select(j => j.ToString(CultureInfo.InvariantCulture)), responses.Select(r => r.Metadata.UserData["seq"]));
                Assert.Equal("text/plain", results[i].Metadata.ContentType);
                Assert.Equal(MqttPayloadFormatIndicator.CharacterData, results[i].Metadata.PayloadFormatIndicator);

                RequestStreamMetadata metadata = requestMetadata[correlationIds[i]];
                Assert.Equal(correlationIds[i], metadata.CorrelationId);
                Assert.Equal($"t{i}", metadata.TopicTokens["tenant"]);
                Assert.Equal("invoker", metadata.InvokerClientId);
                Assert.Equal("invoker", metadata.Partition);
                Assert.Equal("text/plain", metadata.ContentType);
                Assert.Equal(Enumerable.Repeat(i.ToString(CultureInfo.InvariantCulture), i + 1), requestTags[correlationIds[i]]);
            }

            Assert.Equal(exchanges, requestMetadata.Count);
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 2. Liveness
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task AutomaticHeartbeatsKeepALongQuietExchangeAlive()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            TaskCompletionSource resume = NewTcs();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                DefaultLivenessMode = LivenessMode.Automatic,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return ResponsesAfter(resume.Task, "r0", "r1", "r2");
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("go"), exchangeTimeout: LongExchange, livenessInterval: L);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await WaitUntilAsync(() => Count(h.ExecutorClient, s => s.StartsWith("c:1:last:", StringComparison.Ordinal)) == 1, "the request stream closed");

            // 50 s of virtual time, well past 3 x L, with the executor producing nothing.
            for (int k = 1; k <= 5; k++)
            {
                await h.SettleAsync();
                h.Time.Advance(L);
                await WaitUntilAsync(() => Count(h.InvokerClient, "c:0:alive") == k, $"alive #{k} reached the invoker");
                await WaitUntilAsync(() => Count(h.ExecutorClient, s => s.StartsWith("c:1:last:", StringComparison.Ordinal)) == k + 1, $"repeated last #{k} reached the executor");
            }

            Assert.False(exchange.Completion.IsCompleted);
            Assert.False(executorSide.Completion.IsCompleted);

            resume.SetResult();
            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);
            await executorSide.Completion.WaitAsync(Wait);

            Assert.Equal(["r0", "r1", "r2"], received.Select(r => r.Payload));
            Assert.False(exchange.HasTimedOut);
            Assert.False(executorSide.HasTimedOut);
        }

        [Fact]
        public async Task ReportedProgressHangIsDetectedAfterThreeSilentIntervals()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    exchange.LivenessMode = LivenessMode.ReportedProgress;
                    executorExchange.TrySetResult(exchange);
                    return Hang();
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("go"), exchangeTimeout: LongExchange, livenessInterval: L);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            Assert.Equal(LivenessMode.ReportedProgress, executorSide.LivenessMode);
            await WaitUntilAsync(() => CountRequestLasts(h) == 1, "the request stream closed");

            // Progress reported at 10 s and at 20 s: each goes out as an alive at once, since L has passed.
            for (int k = 1; k <= 2; k++)
            {
                await h.SettleAsync();
                h.Time.Advance(L);
                await WaitUntilAsync(() => CountRequestLasts(h) == k + 1, $"repeated last #{k} reached the executor");
                await h.SettleAsync();
                Assert.Equal(k - 1, Count(h.InvokerClient, "c:0:alive"));

                executorSide.ReportProgress();
                await WaitUntilAsync(() => Count(h.InvokerClient, "c:0:alive") == k, $"alive #{k} reached the invoker");
            }

            // The handler hangs: no progress, no heartbeat at 30 s or 40 s.
            for (int k = 3; k <= 4; k++)
            {
                await h.SettleAsync();
                h.Time.Advance(L);
                await WaitUntilAsync(() => CountRequestLasts(h) == k + 1, $"repeated last #{k} reached the executor");
            }

            await h.SettleAsync();
            Assert.Equal(2, Count(h.InvokerClient, "c:0:alive"));
            Assert.False(exchange.Completion.IsCompleted);
            Assert.False(executorSide.Completion.IsCompleted);

            // 30 s (3 x L) after the last alive, the invoker times out and announces it with Unresponsive.
            h.Time.Advance(L);

            AkriMqttException invokerError = await Assert.ThrowsAsync<AkriMqttException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.Timeout, invokerError.Kind);
            Assert.Equal("LivenessInterval", invokerError.TimeoutName);
            Assert.False(invokerError.IsRemote);
            Assert.True(exchange.HasTimedOut);
            await Assert.ThrowsAsync<AkriMqttException>(() => ReadAllAsync(responses.Entries));

            AkriMqttException executorError = await Assert.ThrowsAsync<AkriMqttException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.Equal(AkriMqttErrorKind.Timeout, executorError.Kind);
            Assert.Equal("LivenessInterval", executorError.TimeoutName);
            Assert.True(executorError.IsRemote);
            Assert.True(executorSide.HasTimedOut);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);

            MqttApplicationMessage unresponsive = Assert.Single(h.ExecutorClient.ReceivedMessages, m => StatusOf(m) == "408");
            Assert.StartsWith("s:0:", StreamOf(unresponsive), StringComparison.Ordinal);
        }

        [Fact]
        public async Task ReportProgressSendsAliveAtOnceOnlyWhenTheIntervalHasPassed()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            TaskCompletionSource resume = NewTcs();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                DefaultLivenessMode = LivenessMode.ReportedProgress,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return ResponsesAfter(resume.Task, "done");
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("go"), exchangeTimeout: LongExchange, livenessInterval: L);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            Assert.Equal(LivenessMode.ReportedProgress, executorSide.LivenessMode);
            await WaitUntilAsync(() => CountRequestLasts(h) == 1, "the request stream closed");

            // 15 s without progress: the 10 s heartbeat tick sends nothing.
            await h.SettleAsync();
            h.Time.Advance(TimeSpan.FromSeconds(15));
            await WaitUntilAsync(() => CountRequestLasts(h) == 2, "the invoker's heartbeat reached the executor");
            await h.SettleAsync();
            Assert.Equal(0, Count(h.InvokerClient, "c:0:alive"));

            // L has passed since the last response-stream message: the alive goes out at once, without waiting for a tick.
            executorSide.ReportProgress();
            await WaitUntilAsync(() => Count(h.InvokerClient, "c:0:alive") == 1, "the immediate alive reached the invoker");

            // Less than L since that alive: the progress is only recorded...
            executorSide.ReportProgress();
            await h.SettleAsync();
            Assert.Equal(1, Count(h.InvokerClient, "c:0:alive"));

            // ...and goes out at the next tick.
            h.Time.Advance(L);
            await WaitUntilAsync(() => Count(h.InvokerClient, "c:0:alive") == 2, "the recorded progress went out at the next tick");

            resume.SetResult();
            Assert.Equal(["done"], (await ReadAllAsync(responses.Entries)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
            await executorSide.Completion.WaitAsync(Wait);
        }

        [Fact]
        public async Task LostLastIsRecoveredByThePostLastHeartbeat()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            TaskCompletionSource responsesClosed = NewTcs();
            int droppedLast = 0;
            h.Drop = m => IsResponseTopic(m) && StreamOf(m) == "c:2:last" && Interlocked.CompareExchange(ref droppedLast, 1, 0) == 0;

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Responses("r0", "r1");
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            // The request stream stays open until the response stream closed, so the executor's exchange stays active after its last.
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(
                OpenRequests("go", responsesClosed.Task),
                exchangeTimeout: LongExchange,
                livenessInterval: L);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            Task<List<StreamingExtendedResponse<string>>> reading = ReadAllAsync(responses.Entries);

            await WaitUntilAsync(() => Volatile.Read(ref droppedLast) == 1, "the executor's last was dropped");
            await h.SettleAsync();
            Assert.False(reading.IsCompleted);
            Assert.False(exchange.Completion.IsCompleted);
            Assert.False(executorSide.Completion.IsCompleted);
            Assert.Equal(0, Count(h.InvokerClient, "c:2:last"));

            // The executor's post-last heartbeat repeats c:2:last, which closes the invoker's response stream.
            h.Time.Advance(L);
            List<StreamingExtendedResponse<string>> received = await reading.WaitAsync(Wait);
            responsesClosed.SetResult();

            await exchange.Completion.WaitAsync(Wait);
            await executorSide.Completion.WaitAsync(Wait);
            Assert.Equal(["r0", "r1"], received.Select(r => r.Payload));
            Assert.Equal(1, Count(h.InvokerClient, "c:2:last"));
            Assert.Equal(2, h.CountPublished(m => IsResponseTopic(m) && StreamOf(m) == "c:2:last"));
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 3. Cancellation handshake and tombstones
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task ExecutorCancelsAfterClosingItsResponseStream()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            TaskCompletionSource<bool> requestStreamEnded = NewTcs<bool>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Responses("r0");
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(
                OpenRequests("go", NewTcs().Task, requestStreamEnded),
                exchangeTimeout: LongExchange);

            // The response stream closes gracefully (c:1:last) while the request stream is still open.
            Assert.Equal(["r0"], (await ReadAllAsync(responses.Entries)).Select(r => r.Payload));
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            Assert.False(executorSide.Completion.IsCompleted);
            Assert.False(exchange.Completion.IsCompleted);

            await executorSide.CancelAsync(new Dictionary<string, string> { ["reason"] = "enough-data" }).WaitAsync(Wait);

            Assert.True(executorSide.IsCanceled);
            Assert.True(executorSide.Completion.IsCanceled);
            Assert.Null(executorSide.GetCancellationRequestUserProperties());

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(exchange.IsCanceled);
            Assert.True(exchange.Completion.IsCanceled);
            Assert.True(exchange.CancellationToken.IsCancellationRequested);
            Assert.Equal("enough-data", exchange.GetCancellationRequestUserProperties()?["reason"]);

            // The invoker stopped producing: its request stream was abandoned through its cancellation token, never closed with last.
            Assert.True(await requestStreamEnded.Task.WaitAsync(Wait));
            Assert.Equal(0, CountRequestLasts(h));

            MqttApplicationMessage initiating = Assert.Single(h.InvokerClient.ReceivedMessages, m => StatusOf(m) == "499");
            Assert.Equal("enough-data", Prop(initiating, "reason"));
            MqttApplicationMessage answer = Assert.Single(h.ExecutorClient.ReceivedMessages, m => StatusOf(m) == "499");
            Assert.Null(Prop(answer, "reason"));
        }

        [Fact]
        public async Task LostCanceledAnswerIsRecoveredByTheCancelingHeartbeat()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            int droppedAnswer = 0;
            h.Drop = m => IsResponseTopic(m) && StatusOf(m) == "499" && Interlocked.CompareExchange(ref droppedAnswer, 1, 0) == 0;

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Hang("r0");
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("go"), exchangeTimeout: LongExchange, livenessInterval: L);
            await using (IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator())
            {
                Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            }

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            Task cancel = exchange.CancelAsync(new Dictionary<string, string> { ["reason"] = "stop" });

            // The executor answered (and is canceled), but its answer was lost: the invoker is still canceling.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.True(executorSide.IsCanceled);
            Assert.Equal("stop", executorSide.GetCancellationRequestUserProperties()?["reason"]);
            await WaitUntilAsync(() => Volatile.Read(ref droppedAnswer) == 1, "the executor's answer was dropped");
            await h.SettleAsync();
            Assert.False(cancel.IsCompleted);
            Assert.False(exchange.IsCanceled);

            // The canceling heartbeat re-issues Canceled; the executor's CanceledByPeer tombstone answers it again.
            h.Time.Advance(L);
            await cancel.WaitAsync(Wait);
            Assert.True(exchange.IsCanceled);
            Assert.True(exchange.Completion.IsCanceled);

            // No ping-pong: neither side answers the other's Canceled again.
            for (int i = 0; i < 3; i++)
            {
                await h.SettleAsync();
                h.Time.Advance(L);
            }

            await h.SettleAsync();
            List<MqttApplicationMessage> requestCanceled = h.Published(m => !IsResponseTopic(m) && StatusOf(m) == "499");
            Assert.Equal(2, requestCanceled.Count);
            Assert.All(requestCanceled, m => Assert.Equal("stop", Prop(m, "reason")));
            List<MqttApplicationMessage> responseCanceled = h.Published(m => IsResponseTopic(m) && StatusOf(m) == "499");
            Assert.Equal(2, responseCanceled.Count);
            Assert.All(responseCanceled, m => Assert.Null(Prop(m, "reason")));
            Assert.Single(h.InvokerClient.ReceivedMessages, m => StatusOf(m) == "499");
        }

        [Fact]
        public async Task ReplacementExecutorAnswersCanceledForAnUnknownCorrelationWithoutInvokingTheHandler()
        {
            await using Harness h = await Harness.CreateAsync();
            await using InMemoryMqttClient secondClient = await h.Broker.ConnectClientAsync("executor-2");
            ConcurrentDictionary<string, int> handlerCalls = new();
            TaskCompletionSource<string> primaryName = NewTcs<string>();

            LcExecutor NewGroupExecutor(string name, InMemoryMqttClient client) => new(h.Context, client)
            {
                TimeProvider = h.Time,
                ServiceGroupId = "lifecycle-group",
                OnStreamingCommandReceived = (_, _, _) =>
                {
                    handlerCalls.AddOrUpdate(name, 1, (_, count) => count + 1);
                    primaryName.TrySetResult(name);
                    return Hang("r0");
                },
            };

            await using LcExecutor first = NewGroupExecutor("first", h.ExecutorClient);
            await using LcExecutor second = NewGroupExecutor("second", secondClient);
            await first.StartAsync();
            await second.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            Guid correlationId = Guid.NewGuid();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("go"), exchangeTimeout: LongExchange, correlationId: correlationId);
            await using (IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator())
            {
                Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            }

            string primary = await primaryName.Task.WaitAsync(Wait);
            string replacement = primary == "first" ? "second" : "first";
            InMemoryMqttClient primaryClient = primary == "first" ? h.ExecutorClient : secondClient;
            InMemoryMqttClient replacementClient = primary == "first" ? secondClient : h.ExecutorClient;

            // The executor holding the exchange crashes; the invoker's Canceled is routed to the replacement.
            await primaryClient.CrashAndExpireSessionAsync();
            await exchange.CancelAsync().WaitAsync(Wait);

            Assert.True(exchange.IsCanceled);
            Assert.True(exchange.Completion.IsCanceled);
            Assert.Single(replacementClient.ReceivedMessages, m => StatusOf(m) == "499");
            Assert.Single(h.InvokerClient.ReceivedMessages, m => StatusOf(m) == "499");

            // The replacement kept a CanceledByPeer tombstone: a re-issued Canceled is answered again.
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();
            await raw.PublishAsync(RawMessage(correlationId, "s:0:60", status: "499"));
            await WaitUntilAsync(() => raw.ReceivedMessages.Any(m => StatusOf(m) == "499"), "the tombstone re-answered Canceled");

            await h.SettleAsync();
            Assert.Equal(1, handlerCalls[primary]);
            Assert.False(handlerCalls.ContainsKey(replacement));
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 4. Flow control
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task InvokerBufferOverflowDeliversBufferedEntriesThenFailsBothSides()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);

                    // The response stream stays open, so the executor is still active when the Overflow arrives.
                    return Hang(Enumerable.Range(0, 10).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray());
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker(streamBufferLimit: 3);

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("go"), exchangeTimeout: LongExchange);

            // The slow consumer has not taken anything when the fourth response arrives.
            StreamOverflowException local = await Assert.ThrowsAsync<StreamOverflowException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal(3u, local.Index);
            Assert.False(local.IsRemote);

            List<string> consumed = [];
            StreamOverflowException surfaced = await Assert.ThrowsAsync<StreamOverflowException>(async () =>
            {
                await foreach (StreamingExtendedResponse<string> response in responses.Entries)
                {
                    consumed.Add(response.Payload);
                }
            });
            Assert.Equal(["0", "1", "2"], consumed);
            Assert.Equal(3u, surfaced.Index);
            Assert.False(surfaced.IsRemote);

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            StreamOverflowException remote = await Assert.ThrowsAsync<StreamOverflowException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.Equal(3u, remote.Index);
            Assert.True(remote.IsRemote);

            MqttApplicationMessage overflow = Assert.Single(h.ExecutorClient.ReceivedMessages, m => StatusOf(m) == "429");
            Assert.StartsWith("s:3:", StreamOf(overflow), StringComparison.Ordinal);
        }

        [Fact]
        public async Task ExecutorBufferOverflowDeliversBufferedEntriesThenFailsBothSides()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            TaskCompletionSource consume = NewTcs();
            TaskCompletionSource<(List<string> Consumed, Exception? Error)> handlerOutcome = NewTcs<(List<string>, Exception?)>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                StreamBufferLimit = 3,
                OnStreamingCommandReceived = (requests, metadata, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);

                    // The slow consumer takes requests apart from its response stream, which may never be started once the
                    // exchange has ended.
                    _ = ConsumeLaterAsync(requests, consume.Task, handlerOutcome);
                    return Hang();
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (_, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(
                Requests(Enumerable.Range(0, 10).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray()),
                exchangeTimeout: LongExchange);

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            StreamOverflowException local = await Assert.ThrowsAsync<StreamOverflowException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.Equal(3u, local.Index);
            Assert.False(local.IsRemote);

            StreamOverflowException remote = await Assert.ThrowsAsync<StreamOverflowException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal(3u, remote.Index);
            Assert.True(remote.IsRemote);

            consume.SetResult();
            (List<string> consumed, Exception? error) = await handlerOutcome.Task.WaitAsync(Wait);
            Assert.Equal(["0", "1", "2"], consumed);
            StreamOverflowException surfaced = Assert.IsType<StreamOverflowException>(error);
            Assert.Equal(3u, surfaced.Index);
            Assert.False(surfaced.IsRemote);

            MqttApplicationMessage overflow = Assert.Single(h.InvokerClient.ReceivedMessages, m => StatusOf(m) == "429");
            Assert.Equal("s:3", StreamOf(overflow));
        }

        [Fact]
        public async Task ExecuteStreamingBatchedAsyncPacesASlowConsumerWithoutOverflow()
        {
            const int batchSize = 4;
            const int total = 20;
            await using Harness h = await Harness.CreateAsync();
            ConcurrentQueue<string> batchRequests = new();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return AnswerBatches(requests, total, batchRequests);
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker(streamBufferLimit: batchSize);

            List<string> received = [];
            await foreach (string item in invoker.ExecuteStreamingBatchedAsync((batch, size) => $"{batch}:{size}", batchSize, exchangeTimeout: LongExchange))
            {
                received.Add(item);

                // A consumer slower than the producer: each entry takes a while to process.
                await Task.Delay(2);
            }

            Assert.Equal(Enumerable.Range(0, total).Select(i => $"item {i}"), received);
            Assert.Equal(["0:4", "1:4", "2:4", "3:4", "4:4"], batchRequests);
            await (await executorExchange.Task.WaitAsync(Wait)).Completion.WaitAsync(Wait);
            Assert.DoesNotContain(h.ExecutorClient.ReceivedMessages, m => StatusOf(m) == "429");
            Assert.DoesNotContain(h.InvokerClient.ReceivedMessages, m => StatusOf(m) == "429");
        }

        [Fact]
        public async Task BreakingOutOfExecuteStreamingAsyncCancelsTheExchangeAtTheExecutor()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (_, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return Hang("a", "b", "c");
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            List<string> received = [];
            await foreach (string item in invoker.ExecuteStreamingAsync("go", exchangeTimeout: LongExchange))
            {
                received.Add(item);
                if (received.Count == 2)
                {
                    break;
                }
            }

            Assert.Equal(["a", "b"], received);
            await AssertCanceledByPeerAsync(await executorExchange.Task.WaitAsync(Wait));
        }

        [Fact]
        public async Task BreakingOutOfExecuteStreamingBatchedAsyncCancelsTheExchangeAtTheExecutor()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();

            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return AnswerBatches(requests, int.MaxValue, new ConcurrentQueue<string>(), hangWhenRequestsEnd: true);
                },
            };
            await executor.StartAsync();
            await using LcInvoker invoker = h.NewInvoker(streamBufferLimit: 4);

            List<string> received = [];
            await foreach (string item in invoker.ExecuteStreamingBatchedAsync((batch, size) => $"{batch}:{size}", 4, exchangeTimeout: LongExchange))
            {
                received.Add(item);
                if (received.Count == 2)
                {
                    break;
                }
            }

            Assert.Equal(["item 0", "item 1"], received);
            await AssertCanceledByPeerAsync(await executorExchange.Task.WaitAsync(Wait));
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // 5. Wire protocol violations and coexistence with unary RPC
        // ---------------------------------------------------------------------------------------------------------------------

        [Fact]
        public async Task QoS0RequestIsAnsweredWithBadRequestWithoutInvokingTheHandler()
        {
            await using Harness h = await Harness.CreateAsync();
            int handlerCalls = 0;
            await using LcExecutor executor = h.NewCountingExecutor(() => Interlocked.Increment(ref handlerCalls));
            await executor.StartAsync();
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();

            Guid correlationId = Guid.NewGuid();
            await raw.PublishAsync(RawMessage(correlationId, "d:0:60", payload: "x", qos: MqttQualityOfServiceLevel.AtMostOnce));

            MqttApplicationMessage reply = await WaitForReplyAsync(raw, correlationId);
            Assert.Equal("400", StatusOf(reply));
            Assert.Equal("s:0", StreamOf(reply));
            await h.SettleAsync();
            Assert.Equal(0, Volatile.Read(ref handlerCalls));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("2.0")]
        public async Task MissingOrUnsupportedProtocolVersionIsAnsweredWithVersionNotSupported(string? protocolVersion)
        {
            await using Harness h = await Harness.CreateAsync();
            int handlerCalls = 0;
            await using LcExecutor executor = h.NewCountingExecutor(() => Interlocked.Increment(ref handlerCalls));
            await executor.StartAsync();
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();

            Guid correlationId = Guid.NewGuid();
            await raw.PublishAsync(RawMessage(correlationId, "d:0:60", payload: "x", protocolVersion: protocolVersion));

            MqttApplicationMessage reply = await WaitForReplyAsync(raw, correlationId);
            Assert.Equal("505", StatusOf(reply));
            Assert.Equal("1", Prop(reply, "__supProtMajVer"));
            Assert.Equal(protocolVersion ?? string.Empty, Prop(reply, "__requestProtVer"));
            await h.SettleAsync();
            Assert.Equal(0, Volatile.Read(ref handlerCalls));
        }

        [Fact]
        public async Task UnsupportedContentTypeIsAnsweredWithUnsupportedMediaType()
        {
            await using Harness h = await Harness.CreateAsync();
            int handlerCalls = 0;
            await using LcExecutor executor = h.NewCountingExecutor(() => Interlocked.Increment(ref handlerCalls));
            await executor.StartAsync();
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();

            Guid correlationId = Guid.NewGuid();
            await raw.PublishAsync(RawMessage(correlationId, "d:0:60", payload: "x", contentType: "application/x-unknown"));

            MqttApplicationMessage reply = await WaitForReplyAsync(raw, correlationId);
            Assert.Equal("415", StatusOf(reply));
            Assert.Equal("s:0", StreamOf(reply));
            await h.SettleAsync();
            Assert.Equal(0, Volatile.Read(ref handlerCalls));
        }

        [Fact]
        public async Task NewDataAfterTheRequestStreamsLastIsAnsweredWithBadRequest()
        {
            await using Harness h = await Harness.CreateAsync();
            TaskCompletionSource<IExchangeHandle> executorExchange = NewTcs<IExchangeHandle>();
            await using LcExecutor executor = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, _, exchange) =>
                {
                    executorExchange.TrySetResult(exchange);
                    return DrainThenHang(requests);
                },
            };
            await executor.StartAsync();
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();

            Guid correlationId = Guid.NewGuid();
            await raw.PublishAsync(RawMessage(correlationId, "d:0:60", payload: "x", hlcCounter: 0));
            await raw.PublishAsync(RawMessage(correlationId, "c:1:last:60", hlcCounter: 1));
            await raw.PublishAsync(RawMessage(correlationId, "d:1:60", payload: "y", hlcCounter: 2));

            MqttApplicationMessage reply = await WaitForReplyAsync(raw, correlationId);
            Assert.Equal("400", StatusOf(reply));
            Assert.Equal("s:1", StreamOf(reply));

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.False(error.IsRemote);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
        }

        [Fact]
        public async Task RequestLastAtIndexZeroForAnUnknownCorrelationIsAnsweredWithBadRequestWithoutInvokingTheHandler()
        {
            await using Harness h = await Harness.CreateAsync();
            int handlerCalls = 0;
            await using LcExecutor executor = h.NewCountingExecutor(() => Interlocked.Increment(ref handlerCalls));
            await executor.StartAsync();
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();

            Guid correlationId = Guid.NewGuid();
            await raw.PublishAsync(RawMessage(correlationId, "c:0:last:60"));

            MqttApplicationMessage reply = await WaitForReplyAsync(raw, correlationId);
            Assert.Equal("400", StatusOf(reply));
            Assert.Equal("s:0", StreamOf(reply));
            await h.SettleAsync();
            Assert.Equal(0, Volatile.Read(ref handlerCalls));
        }

        [Fact]
        public async Task TombstoneKeepsTheCorrelationFromBeginningAgainUntilEvictedAfterTwiceTheExchangeTimeout()
        {
            await using Harness h = await Harness.CreateAsync();
            int handlerCalls = 0;
            await using LcExecutor executor = h.NewCountingExecutor(() => Interlocked.Increment(ref handlerCalls));
            await executor.StartAsync();
            await using InMemoryMqttClient raw = await h.ConnectRawClientAsync();

            Guid correlationId = Guid.NewGuid();
            await raw.PublishAsync(RawMessage(correlationId, "d:0:10", payload: "x", hlcCounter: 0));
            await WaitUntilAsync(() => Volatile.Read(ref handlerCalls) == 1, "the handler was invoked");

            // The exchange times out at T, and its tombstone keeps a new first entry from beginning it again.
            h.Time.Advance(TimeSpan.FromSeconds(10));
            await raw.PublishAsync(RawMessage(correlationId, "d:0:10", payload: "x", hlcCounter: 1));
            await h.SettleAsync();
            Assert.Equal(1, Volatile.Read(ref handlerCalls));

            // The tombstone is evicted twice the exchange timeout later, so the correlation is unknown again.
            h.Time.Advance(TimeSpan.FromSeconds(20));
            await raw.PublishAsync(RawMessage(correlationId, "d:0:10", payload: "x", hlcCounter: 2));
            await WaitUntilAsync(() => Volatile.Read(ref handlerCalls) == 2, "the handler was invoked again");
        }

        [Fact]
        public async Task StreamingExecutorOnTheSameClientAndTopicLeavesUnaryRequestsToTheUnaryExecutor()
        {
            await using Harness h = await Harness.CreateAsync();
            int unaryCalls = 0;
            int streamingCalls = 0;

            // A unary request (no __stream) on the streaming executor's own topic and client is left to the unary executor.
            await using LcExecutor streaming = h.NewCountingExecutor(() => Interlocked.Increment(ref streamingCalls));
            await streaming.StartAsync();
            await using UnaryExecutor unary = new(h.Context, h.ExecutorClient)
            {
                RequestTopicPattern = "lifecycle/{tenant}/run",
                OnCommandReceived = (request, _) =>
                {
                    Interlocked.Increment(ref unaryCalls);
                    return Task.FromResult(new ExtendedResponse<string> { Response = $"unary {request.Request}" });
                },
            };
            await unary.StartAsync();

            await using UnaryInvoker unaryInvoker = new(h.Context, h.InvokerClient) { RequestTopicPattern = "lifecycle/{tenant}/run" };
            ExtendedResponse<string> response = await unaryInvoker.InvokeCommandAsync(
                "hello",
                additionalTopicTokenMap: new Dictionary<string, string> { ["tenant"] = Tenant }).WaitAsync(Wait);

            Assert.Equal("unary hello", response.Response);
            await h.SettleAsync();
            Assert.Equal(1, Volatile.Read(ref unaryCalls));
            Assert.Equal(0, Volatile.Read(ref streamingCalls));
            Assert.DoesNotContain(h.InvokerClient.ReceivedMessages, m => Prop(m, "__stream") != null);
        }

        [Fact]
        public async Task UnaryExecutorOnTheSameTopicIgnoresStreamingRequests()
        {
            await using Harness h = await Harness.CreateAsync();
            int unaryCalls = 0;
            await using LcExecutor streaming = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, _, _) => Echo(requests),
            };
            await streaming.StartAsync();
            await using UnaryExecutor unary = new(h.Context, h.ExecutorClient)
            {
                RequestTopicPattern = "lifecycle/{tenant}/run",
                OnCommandReceived = (request, _) =>
                {
                    Interlocked.Increment(ref unaryCalls);
                    return Task.FromResult(new ExtendedResponse<string> { Response = $"unary {request.Request}" });
                },
            };
            await unary.StartAsync();
            await using LcInvoker invoker = h.NewInvoker();

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests("a", "b", "c"), exchangeTimeout: LongExchange);
            List<StreamingExtendedResponse<string>> streamed = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);
            await h.SettleAsync();

            Assert.Equal(["echo a", "echo b", "echo c"], streamed.Select(r => r.Payload));
            Assert.Equal(0, Volatile.Read(ref unaryCalls));
            Assert.All(h.InvokerClient.ReceivedMessages, m => Assert.NotNull(StreamOf(m)));
        }

        [Fact]
        public async Task UnaryAndStreamingCommandsRunConcurrentlyOnSharedClients()
        {
            await using Harness h = await Harness.CreateAsync();
            int unaryCalls = 0;

            await using LcExecutor streaming = new(h.Context, h.ExecutorClient)
            {
                TimeProvider = h.Time,
                OnStreamingCommandReceived = (requests, _, _) => Echo(requests),
            };
            await streaming.StartAsync();
            await using UnaryExecutor unary = new(h.Context, h.ExecutorClient)
            {
                RequestTopicPattern = "unary/{tenant}/run",
                OnCommandReceived = (request, _) =>
                {
                    Interlocked.Increment(ref unaryCalls);
                    return Task.FromResult(new ExtendedResponse<string> { Response = $"unary {request.Request}" });
                },
            };
            await unary.StartAsync();

            await using LcInvoker streamingInvoker = h.NewInvoker();
            await using UnaryInvoker unaryInvoker = new(h.Context, h.InvokerClient) { RequestTopicPattern = "unary/{tenant}/run" };

            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await streamingInvoker.InvokeStreamingCommandAsync(Requests("a", "b", "c"), exchangeTimeout: LongExchange);
            Task<ExtendedResponse<string>[]> unaryResponses = Task.WhenAll(Enumerable.Range(0, 3).Select(i => unaryInvoker.InvokeCommandAsync(
                $"u{i}",
                additionalTopicTokenMap: new Dictionary<string, string> { ["tenant"] = Tenant })));

            List<StreamingExtendedResponse<string>> streamed = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);

            Assert.Equal(["echo a", "echo b", "echo c"], streamed.Select(r => r.Payload));
            Assert.Equal(["unary u0", "unary u1", "unary u2"], (await unaryResponses.WaitAsync(Wait)).Select(r => r.Response));
            Assert.Equal(3, Volatile.Read(ref unaryCalls));
        }

        // ---------------------------------------------------------------------------------------------------------------------
        // Helpers
        // ---------------------------------------------------------------------------------------------------------------------

        private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static TaskCompletionSource<T> NewTcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static async Task AssertCanceledByPeerAsync(IExchangeHandle executorSide)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.True(executorSide.IsCanceled);
            Assert.False(executorSide.HasTimedOut);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
            Assert.Null(executorSide.GetCancellationRequestUserProperties());
        }

        private static async Task WaitUntilAsync(Func<bool> condition, string what)
        {
            DateTime deadline = DateTime.UtcNow + Wait;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException($"Timed out waiting until {what}.");
                }

                await Task.Delay(1);
            }
        }

        private static async Task<MqttApplicationMessage> WaitForReplyAsync(InMemoryMqttClient raw, Guid correlationId)
        {
            MqttApplicationMessage? reply = null;
            await WaitUntilAsync(
                () => (reply = raw.ReceivedMessages.FirstOrDefault(m => StatusOf(m) != null && m.CorrelationData != null && new Guid(m.CorrelationData) == correlationId)) != null,
                "the executor replied with a status");
            return reply!;
        }

        private static string? Prop(MqttApplicationMessage message, string name) =>
            message.UserProperties?.FirstOrDefault(p => p.Name == name)?.Value;

        private static string? StreamOf(MqttApplicationMessage message) => Prop(message, "__stream");

        private static string? StatusOf(MqttApplicationMessage message) => Prop(message, "__stat");

        private static bool IsResponseTopic(MqttApplicationMessage message) => message.Topic.StartsWith("clients/", StringComparison.Ordinal);

        private static int Count(InMemoryMqttClient client, string stream) => Count(client, s => s == stream);

        private static int Count(InMemoryMqttClient client, Func<string, bool> stream) =>
            client.ReceivedMessages.Count(m => StreamOf(m) is string value && stream(value));

        // The request stream's last and its post-last heartbeats, as received by the executor.
        private static int CountRequestLasts(Harness h) => Count(h.ExecutorClient, s => s.StartsWith("c:1:last:", StringComparison.Ordinal));

        private static MqttApplicationMessage RawMessage(
            Guid correlationId,
            string stream,
            string? payload = null,
            string? status = null,
            int hlcCounter = 0,
            MqttQualityOfServiceLevel qos = MqttQualityOfServiceLevel.AtLeastOnce,
            string? protocolVersion = "1.0",
            string contentType = "text/plain")
        {
            MqttApplicationMessage message = new($"lifecycle/{Tenant}/run", qos)
            {
                ResponseTopic = RawResponseTopic,
                CorrelationData = correlationId.ToByteArray(),
                MessageExpiryInterval = 60,
            };

            if (protocolVersion != null)
            {
                message.AddUserProperty("__protVer", protocolVersion);
            }

            message.AddUserProperty("__stream", stream);
            message.AddUserProperty("$partition", "raw");

            if (status != null)
            {
                message.AddUserProperty("__stat", status);
            }
            else
            {
                message.AddUserProperty("__ts", new HybridLogicalClock(RawClockBase, hlcCounter, "raw-node").EncodeToString());
            }

            if (payload != null)
            {
                message.Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload));
                message.ContentType = contentType;
                message.PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData;
            }

            return message;
        }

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

        // Sends one request, then keeps the request stream open until closeWhen completes; reports whether it ended by cancellation.
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> OpenRequests(
            string first,
            Task closeWhen,
            TaskCompletionSource<bool>? ended = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                yield return new StreamingExtendedRequest<string>(first);
                await closeWhen.WaitAsync(cancellationToken);
            }
            finally
            {
                ended?.TrySetResult(cancellationToken.IsCancellationRequested);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> TaggedRequests(int exchange, int count)
        {
            for (int j = 0; j < count; j++)
            {
                await Task.Yield();
                yield return new StreamingExtendedRequest<string>(
                    $"x{exchange}-{j}",
                    new StreamMessageMetadata { UserData = new() { ["exchange"] = exchange.ToString(CultureInfo.InvariantCulture) } });
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Echo(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> TaggedEcho(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            RequestStreamMetadata metadata,
            ConcurrentQueue<string> tags)
        {
            string tenant = metadata.TopicTokens["tenant"];
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                string exchange = request.Metadata.UserData["exchange"];
                tags.Enqueue(exchange);
                await Task.Yield();
                yield return new StreamingExtendedResponse<string>(
                    $"{tenant}:{request.Payload}",
                    new StreamMessageMetadata
                    {
                        UserData = new()
                        {
                            ["exchange"] = exchange,
                            ["tenant"] = tenant,
                            ["seq"] = request.Metadata.Index.ToString(CultureInfo.InvariantCulture),
                        },
                    });
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Responses(params string[] payloads)
        {
            foreach (string payload in payloads)
            {
                await Task.Yield();
                yield return new StreamingExtendedResponse<string>(payload);
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> ResponsesAfter(Task resume, params string[] payloads)
        {
            await resume;
            foreach (string payload in payloads)
            {
                yield return new StreamingExtendedResponse<string>(payload);
            }
        }

        // Sends the given responses, then never completes until production is stopped.
        private static IAsyncEnumerable<StreamingExtendedResponse<string>> Hang(params string[] payloads) => HangCore(payloads);

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> HangCore(
            string[] payloads,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (string payload in payloads)
            {
                yield return new StreamingExtendedResponse<string>(payload);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> DrainThenHang(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> _ in requests.WithCancellation(cancellationToken))
            {
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        // Takes no request until consume completes, then reports what it consumed and the error its request stream ended with.
        private static async Task ConsumeLaterAsync(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            Task consume,
            TaskCompletionSource<(List<string> Consumed, Exception? Error)> outcome)
        {
            await consume;
            List<string> consumed = [];
            try
            {
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
                {
                    consumed.Add(request.Payload);
                }

                outcome.TrySetResult((consumed, null));
            }
            catch (Exception ex)
            {
                outcome.TrySetResult((consumed, ex));
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> AnswerBatches(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            int total,
            ConcurrentQueue<string> batchRequests,
            bool hangWhenRequestsEnd = false,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            int next = 0;
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(cancellationToken))
            {
                batchRequests.Enqueue(request.Payload);
                int size = int.Parse(request.Payload.Split(':')[1], CultureInfo.InvariantCulture);
                for (int i = 0; i < size && next < total; i++)
                {
                    yield return new StreamingExtendedResponse<string>($"item {next++}");
                }

                if (next >= total)
                {
                    yield break;
                }
            }

            if (hangWhenRequestsEnd)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
        }

        private sealed class Harness : IAsyncDisposable
        {
            private readonly List<MqttApplicationMessage> _published = [];

            private Harness(InMemoryMqttBroker broker, InMemoryMqttClient invokerClient, InMemoryMqttClient executorClient)
            {
                Broker = broker;
                InvokerClient = invokerClient;
                ExecutorClient = executorClient;

                // Records every publish that has a subscriber, and drops the ones a test asks to lose.
                Broker.ShouldDropPublish = message =>
                {
                    _published.Add(message);
                    return Drop?.Invoke(message) == true;
                };
            }

            public InMemoryMqttBroker Broker { get; }

            public ApplicationContext Context { get; } = new();

            public ManualTimeProvider Time { get; } = new();

            public InMemoryMqttClient InvokerClient { get; }

            public InMemoryMqttClient ExecutorClient { get; }

            public Func<MqttApplicationMessage, bool>? Drop { get; set; }

            public static async Task<Harness> CreateAsync()
            {
                InMemoryMqttBroker broker = new();
                return new Harness(broker, await broker.ConnectClientAsync("invoker"), await broker.ConnectClientAsync("executor"));
            }

            public LcInvoker NewInvoker(int streamBufferLimit = 1000)
            {
                LcInvoker invoker = new(Context, InvokerClient) { TimeProvider = Time, StreamBufferLimit = streamBufferLimit };
                invoker.TopicTokenMap["tenant"] = Tenant;
                return invoker;
            }

            public LcExecutor NewCountingExecutor(Action onHandler) => new(Context, ExecutorClient)
            {
                TimeProvider = Time,
                OnStreamingCommandReceived = (requests, _, _) =>
                {
                    onHandler();
                    return DrainThenHang(requests);
                },
            };

            public async Task<InMemoryMqttClient> ConnectRawClientAsync()
            {
                InMemoryMqttClient raw = await Broker.ConnectClientAsync("raw");
                await raw.SubscribeAsync(new MqttClientSubscribeOptions(RawResponseTopic, MqttQualityOfServiceLevel.AtLeastOnce));
                return raw;
            }

            public List<MqttApplicationMessage> Published(Func<MqttApplicationMessage, bool> predicate)
            {
                lock (Broker.SyncRoot)
                {
                    return _published.Where(predicate).ToList();
                }
            }

            public int CountPublished(Func<MqttApplicationMessage, bool> predicate) => Published(predicate).Count;

            // Lets every in-flight message, handler, and background hand-over finish before virtual time moves again.
            public async Task SettleAsync()
            {
                await Broker.WaitForIdleAsync(Wait);
                await Task.Delay(20);
                await Broker.WaitForIdleAsync(Wait);
            }

            public async ValueTask DisposeAsync()
            {
                await InvokerClient.DisposeAsync();
                await ExecutorClient.DisposeAsync();
                await Context.DisposeAsync();
            }
        }

        private sealed class TextSerializer : IPayloadSerializer
        {
            private const string ContentType = "text/plain";

            public SerializedPayloadContext ToBytes<T>(T? payload)
                where T : class =>
                new(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(payload as string ?? string.Empty)), ContentType, MqttPayloadFormatIndicator.CharacterData);

            public T FromBytes<T>(ReadOnlySequence<byte> payload, string? contentType, MqttPayloadFormatIndicator payloadFormatIndicator)
                where T : class
            {
                if (contentType != null && contentType != ContentType)
                {
                    throw new AkriMqttException($"Content type {contentType} is not supported; only {ContentType} is accepted.")
                    {
                        Kind = AkriMqttErrorKind.HeaderInvalid,
                        HeaderName = "Content Type",
                        HeaderValue = contentType,
                        IsShallow = false,
                        IsRemote = false,
                    };
                }

                return (T)(object)Encoding.UTF8.GetString(payload.ToArray());
            }
        }
    }
}
