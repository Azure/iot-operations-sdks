// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // End-to-end regressions of the ADR 25 TLA+ counterexample traces (Repro_1 .. Repro_5b) and of disconnection, failover,
    // manual acknowledgement, and session-loss recovery, run with the production StreamingCommandInvoker and StreamingCommandExecutor
    // over the in-memory broker. Every participant has its own ApplicationContext, so each one stamps with its own HLC node ID.
    public class StreamingTlaAndRecoveryTests
    {
        private const string RunTopic = "tla/run";
        private const string CompleteTopic = "tla/complete";
        private const string Group = "tla";

        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan L = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan T = TimeSpan.FromSeconds(10);

        [CommandTopic(RunTopic)]
        private sealed class RunInvoker(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandInvoker<string, string>(context, client, "run", new StringSerializer());

        [CommandTopic(RunTopic)]
        private sealed class RunExecutor(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandExecutor<string, string>(context, client, "run", new StringSerializer());

        [CommandTopic(CompleteTopic)]
        [CompleteDelivery]
        private sealed class CompleteInvoker(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandInvoker<string, string>(context, client, "complete", new StringSerializer());

        [CommandTopic(CompleteTopic)]
        [CompleteDelivery]
        private sealed class CompleteExecutor(ApplicationContext context, IMqttPubSubClient client)
            : StreamingCommandExecutor<string, string>(context, client, "complete", new StringSerializer());

        // Repro_1_AliveReconnect: a QoS 1 redelivery of c:0:alive after d:0 must not fail a healthy [CompleteDelivery] exchange (Fix 1).
        [Fact]
        public async Task Trace1_RedeliveredAliveAfterPersistentReconnectCompletesCompleteDelivery()
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            TaskCompletionSource requestsConsumed = NewSignal();
            TaskCompletionSource sendFirst = NewSignal();
            TaskCompletionSource sendSecond = NewSignal();

            await using CompleteExecutor executor = new(executorPeer.Context, executorPeer.Client)
            {
                TimeProvider = world.Time,
                OnStreamingCommandReceived = (requests, _, _) => Respond(requests),
            };
            await executor.StartAsync();

            async IAsyncEnumerable<StreamingExtendedResponse<string>> Respond(
                IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                await foreach (ReceivedStreamingExtendedRequest<string> _ in requests.WithCancellation(ct))
                {
                }

                requestsConsumed.TrySetResult();
                await sendFirst.Task.WaitAsync(ct);
                yield return new StreamingExtendedResponse<string>("r0");
                await sendSecond.Task.WaitAsync(ct);
                yield return new StreamingExtendedResponse<string>("r1");
            }

            // The invoker's PUBACKs stay in transit, so the reconnect below redelivers everything it received.
            invokerPeer.Client.AutoFlushAcks = false;
            await using CompleteInvoker invoker = new(invokerPeer.Context, invokerPeer.Client) { TimeProvider = world.Time };
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0"]), livenessInterval: L);
            await requestsConsumed.Task.WaitAsync(Wait);

            // The executor has sent nothing for L: its heartbeat is c:0:alive, then it yields d:0.
            world.Time.Advance(L);
            await WaitUntilAsync(() => Received(invokerPeer.Client).Contains("c:0:alive"));
            sendFirst.SetResult();

            await using IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.Equal("r0", entries.Current.Payload);
            await invokerPeer.Client.WaitForIdleAsync();
            Assert.Equal(["c:0:alive", "d:0"], Received(invokerPeer.Client));
            Assert.Equal(2, invokerPeer.Client.InflightCount);
            Assert.Empty(invokerPeer.Client.AcknowledgedMessages);

            invokerPeer.Client.AutoFlushAcks = true;
            await invokerPeer.Client.DisconnectAndReconnectPersistentAsync();
            await WaitUntilAsync(() => invokerPeer.Client.ReceivedMessages.Count(m => m.Dup) == 2);
            await invokerPeer.Client.WaitForIdleAsync();
            Assert.Equal(["c:0:alive", "d:0"], invokerPeer.Client.ReceivedMessages.Where(m => m.Dup).Select(Describe));
            Assert.False(exchange.Completion.IsCompleted);

            sendSecond.SetResult();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.Equal("r1", entries.Current.Payload);
            Assert.Equal(1u, entries.Current.Metadata.Index);
            Assert.False(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));

            await exchange.Completion.WaitAsync(Wait);
            Assert.False(exchange.IsCanceled);
            Assert.DoesNotContain(Received(invokerPeer.Client), m => m.StartsWith("s:", StringComparison.Ordinal));
            Assert.DoesNotContain(Received(executorPeer.Client), m => m.StartsWith("s:", StringComparison.Ordinal));
        }

        // Repro_2_OrphanedLastTruncation: the invoker's post-last c:1:last heartbeat reaching a replacement executor is answered
        // 412 without invoking the handler, instead of completing the exchange with a truncated (empty) response stream (Fix 2).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Trace2_PostLastHeartbeatAtReplacementExecutorFailsIncompleteInsteadOfTruncating(bool firstExecutorCrashes)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync(InvokerIdRoutedTo(memberIndex: 1, memberCount: 2));
            Peer e1Peer = await world.ConnectAsync("e1");
            Peer e2Peer = await world.ConnectAsync("e2");
            TaskCompletionSource<ReceivedStreamingExtendedRequest<string>> e1First = NewSignal<ReceivedStreamingExtendedRequest<string>>();
            TaskCompletionSource e1Consumed = NewSignal();
            int e2Invocations = 0;

            await using RunExecutor e1 = NewRunExecutor(world, e1Peer, (requests, _, _) => DrainThenIdle(requests, e1First, e1Consumed), Group);
            await e1.StartAsync();
            await using RunExecutor e2 = NewRunExecutor(
                world,
                e2Peer,
                (requests, _, _) =>
                {
                    Interlocked.Increment(ref e2Invocations);
                    return DrainThenIdle(requests, null, null);
                },
                Group);

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0"]), livenessInterval: L);
            await e1Consumed.Task.WaitAsync(Wait);

            // E1 crashes, or E2 joins and the invoker's $partition moves to E2.
            if (firstExecutorCrashes)
            {
                await e1Peer.Client.CrashAndExpireSessionAsync();
            }

            await e2.StartAsync();
            string[] expectedMembers = firstExecutorCrashes ? ["e2"] : ["e1", "e2"];
            Assert.Equal(expectedMembers, world.Broker.GetSharedGroupMembers(Group, RunTopic));
            await world.Broker.WaitForIdleAsync();

            world.Time.Advance(L);

            StreamIncompleteException error = await Assert.ThrowsAsync<StreamIncompleteException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(error.IsRemote);
            Assert.Equal(1u, error.ActualIndex);
            await Assert.ThrowsAsync<StreamIncompleteException>(() => ReadAllAsync(responses.Entries));

            Assert.Contains("c:1:last", Received(e2Peer.Client));
            Assert.Contains("s:1:412", Received(invokerPeer.Client));
            Assert.Equal(0, Volatile.Read(ref e2Invocations));
        }

        // Repro_3, [CompleteDelivery]: a takeover executor receiving d:1 rejects it with 412 without invoking its handler.
        [Fact]
        public async Task Trace3_CompleteDeliveryTakeoverOfLaterRequestFailsIncomplete()
        {
            await using World world = new();
            Peer configPeer = await world.ConnectAsync("config");

            AkriMqttException invokerConfig = Assert.Throws<AkriMqttException>(() => new CompleteInvoker(configPeer.Context, configPeer.Client) { RequireCompleteStream = false });
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, invokerConfig.Kind);
            Assert.True(invokerConfig.IsShallow);
            AkriMqttException executorConfig = Assert.Throws<AkriMqttException>(() => new CompleteExecutor(configPeer.Context, configPeer.Client)
            {
                OnStreamingCommandReceived = (requests, _, _) => DrainThenIdle(requests, null, null),
                RequireCompleteStream = false,
            });
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, executorConfig.Kind);
            Assert.True(executorConfig.IsShallow);

            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer e1Peer = await world.ConnectAsync("e1");
            Peer e2Peer = await world.ConnectAsync("e2");
            TaskCompletionSource<ReceivedStreamingExtendedRequest<string>> e1First = NewSignal<ReceivedStreamingExtendedRequest<string>>();
            int e2Invocations = 0;

            await using CompleteExecutor e1 = new(e1Peer.Context, e1Peer.Client)
            {
                TimeProvider = world.Time,
                ServiceGroupId = Group,
                OnStreamingCommandReceived = (requests, _, _) => DrainThenIdle(requests, e1First, null),
            };
            await e1.StartAsync();
            await using CompleteExecutor e2 = new(e2Peer.Context, e2Peer.Client)
            {
                TimeProvider = world.Time,
                ServiceGroupId = Group,
                OnStreamingCommandReceived = (requests, _, _) =>
                {
                    Interlocked.Increment(ref e2Invocations);
                    return DrainThenIdle(requests, null, null);
                },
            };

            await using CompleteInvoker invoker = new(invokerPeer.Context, invokerPeer.Client) { TimeProvider = world.Time };
            TaskCompletionSource sendSecond = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", sendSecond.Task, "q1"]));

            Assert.Equal("q0", (await e1First.Task.WaitAsync(Wait)).Payload);
            await e1Peer.Client.CrashAndExpireSessionAsync();
            await e2.StartAsync();
            sendSecond.SetResult();

            StreamIncompleteException error = await Assert.ThrowsAsync<StreamIncompleteException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(error.IsRemote);
            Assert.Equal(1u, error.ActualIndex);
            await Assert.ThrowsAsync<StreamIncompleteException>(() => ReadAllAsync(responses.Entries));

            Assert.Contains("d:1", Received(e2Peer.Client));
            Assert.Contains("s:1:412", Received(invokerPeer.Client));
            Assert.Equal(0, Volatile.Read(ref e2Invocations));
        }

        // Verify_SingleReqInvokerStrict: with one request and invoker-only strictness, an executor crash before c:1:last is detected,
        // because the replacement executor answers the orphaned last with 412.
        [Fact]
        public async Task Trace3_SingleRequestInvokerOnlyStrictDetectsCrashBeforeLast()
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer e1Peer = await world.ConnectAsync("e1");
            Peer e2Peer = await world.ConnectAsync("e2");
            TaskCompletionSource<ReceivedStreamingExtendedRequest<string>> e1First = NewSignal<ReceivedStreamingExtendedRequest<string>>();
            int e2Invocations = 0;

            await using RunExecutor e1 = NewRunExecutor(world, e1Peer, (requests, _, _) => DrainThenIdle(requests, e1First, null), Group);
            await e1.StartAsync();
            await using RunExecutor e2 = NewRunExecutor(
                world,
                e2Peer,
                (requests, _, _) =>
                {
                    Interlocked.Increment(ref e2Invocations);
                    return DrainThenIdle(requests, null, null);
                },
                Group);
            Assert.False(e1.RequireCompleteStream);

            await using RunInvoker invoker = new(invokerPeer.Context, invokerPeer.Client) { TimeProvider = world.Time, RequireCompleteStream = true };
            TaskCompletionSource closeRequests = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", closeRequests.Task]));

            Assert.Equal("q0", (await e1First.Task.WaitAsync(Wait)).Payload);
            await WaitUntilAsync(() => e1Peer.Client.AcknowledgedMessages.Count == 1);
            await e1Peer.Client.CrashAndExpireSessionAsync();
            await e2.StartAsync();
            closeRequests.SetResult();

            StreamIncompleteException error = await Assert.ThrowsAsync<StreamIncompleteException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.True(error.IsRemote);
            await Assert.ThrowsAsync<StreamIncompleteException>(() => ReadAllAsync(responses.Entries));

            Assert.Equal(["c:1:last"], Received(e2Peer.Client));
            Assert.Contains("s:1:412", Received(invokerPeer.Client));
            Assert.Equal(0, Volatile.Read(ref e2Invocations));
        }

        // Repro_4_TakeoverUnackedDrop: req[0], held unacknowledged by crashed E1, is reclaimed to E2 after E2 took over at req[1].
        // Before last it is delivered rather than dropped as a duplicate; after last it is acknowledged and ignored, not a 400 (Fix 4).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Trace4_ReclaimedUnackedRequestIsDeliveredBeforeLastAndIgnoredAfterLast(bool reclaimBeforeLast)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync(InvokerIdRoutedTo(memberIndex: 1, memberCount: 2));
            Peer e1Peer = await world.ConnectAsync("e1");
            Peer e2Peer = await world.ConnectAsync("e2");
            TaskCompletionSource<ReceivedStreamingExtendedRequest<string>> e1First = NewSignal<ReceivedStreamingExtendedRequest<string>>();
            TaskCompletionSource<IExchangeHandle> e2Exchange = NewSignal<IExchangeHandle>();
            TaskCompletionSource e2Closed = NewSignal();
            TaskCompletionSource e2Finish = NewSignal();
            ConcurrentQueue<string> e2Seen = new();

            await using RunExecutor e1 = NewRunExecutor(world, e1Peer, (requests, _, _) => DrainThenIdle(requests, e1First, null), Group, autoAck: false);
            await e1.StartAsync();
            await using RunExecutor e2 = NewRunExecutor(
                world,
                e2Peer,
                (requests, _, exchange) =>
                {
                    e2Exchange.TrySetResult(exchange);
                    return AckEachThenFinish(requests);
                },
                Group,
                autoAck: false);

            async IAsyncEnumerable<StreamingExtendedResponse<string>> AckEachThenFinish(
                IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(ct))
                {
                    e2Seen.Enqueue($"{request.Payload}@{request.Metadata.Index}");
                    await request.AcknowledgeAsync(ct);
                    yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
                }

                e2Closed.TrySetResult();
                await e2Finish.Task.WaitAsync(ct);
                yield return new StreamingExtendedResponse<string>($"done {e2Seen.Count}");
            }

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource sendSecond = NewSignal();
            TaskCompletionSource closeRequests = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", sendSecond.Task, "q1", closeRequests.Task]));

            // E1 holds req[0] unacknowledged; E2 joins and takes over the exchange at req[1].
            Assert.Equal("q0", (await e1First.Task.WaitAsync(Wait)).Payload);
            Assert.Equal(1, e1Peer.Client.InflightCount);
            await e2.StartAsync();
            Assert.Equal(["e1", "e2"], world.Broker.GetSharedGroupMembers(Group, RunTopic));
            sendSecond.SetResult();
            await WaitUntilAsync(() => e2Seen.Count == 1);

            if (reclaimBeforeLast)
            {
                await e1Peer.Client.CrashAndExpireSessionAsync(reclaimUnackedToSharedGroup: true);
                await WaitUntilAsync(() => e2Seen.Count == 2);
                closeRequests.SetResult();
                await e2Closed.Task.WaitAsync(Wait);
            }
            else
            {
                closeRequests.SetResult();
                await e2Closed.Task.WaitAsync(Wait);
                await e1Peer.Client.CrashAndExpireSessionAsync(reclaimUnackedToSharedGroup: true);
                await WaitUntilAsync(() => e2Peer.Client.AcknowledgedMessages.Select(Describe).Contains("d:0"));
                await e2Peer.Client.WaitForIdleAsync();
                Assert.False((await e2Exchange.Task.WaitAsync(Wait)).Completion.IsCompleted);
            }

            e2Finish.SetResult();
            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            await exchange.Completion.WaitAsync(Wait);
            await (await e2Exchange.Task.WaitAsync(Wait)).Completion.WaitAsync(Wait);

            if (reclaimBeforeLast)
            {
                Assert.Equal(["q1@1", "q0@0"], e2Seen.ToList());
                Assert.Equal(["echo q1", "echo q0", "done 2"], received.Select(r => r.Payload));
                Assert.Equal(["d:1", "d:0", "c:2:last"], Received(e2Peer.Client));
            }
            else
            {
                Assert.Equal(["q1@1"], e2Seen.ToList());
                Assert.Equal(["echo q1", "done 1"], received.Select(r => r.Payload));
                Assert.Equal(["d:1", "c:2:last", "d:0"], Received(e2Peer.Client));
            }

            Assert.DoesNotContain(Received(invokerPeer.Client), m => m.StartsWith("s:", StringComparison.Ordinal));
            await WaitUntilAsync(() => e2Peer.Client.InflightCount == 0);
        }

        // Repro_5a_CancelingStalledOnBothClosed: a canceling invoker whose last already went out completes once the executor's
        // d:0 and last arrive ahead of any Canceled answer (the executor's Completed tombstone never answers the cancellation).
        [Fact]
        public async Task Trace5a_CancelingInvokerCompletesWhenBothStreamsCloseBeforeCanceled()
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            Peer relayPeer = await world.ConnectAsync("relay");
            string responseTopic = $"clients/invoker/{RunTopic}";
            TaskCompletionSource<IExchangeHandle> executorExchange = NewSignal<IExchangeHandle>();

            // The executor's responses are held at the broker until the invoker has begun canceling.
            ConcurrentQueue<MqttApplicationMessage> held = new();
            world.Broker.ShouldDropPublish = message =>
            {
                if (message.Topic == responseTopic)
                {
                    held.Enqueue(message);
                    return true;
                }

                return false;
            };

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (requests, _, exchange) =>
            {
                executorExchange.TrySetResult(exchange);
                return EchoAll(requests);
            });
            await executor.StartAsync();

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0"]));
            ExchangeStateMachine invokerState = InvokerStateMachine(exchange);

            await WaitUntilAsync(() => held.Count == 2);
            Assert.Equal(["d:0", "c:1:last"], held.Select(Describe));
            await (await executorExchange.Task.WaitAsync(Wait)).Completion.WaitAsync(Wait);
            await WaitUntilAsync(() => invokerState.GetHeartbeatKind() == HeartbeatKind.RepeatLast);

            Task cancel = exchange.CancelAsync();
            Assert.Equal(ExchangeState.Canceling, invokerState.State);
            await WaitUntilAsync(() => Received(executorPeer.Client).Contains("s:0:499"));
            await world.Broker.WaitForIdleAsync();
            Assert.False(cancel.IsCompleted);

            world.Broker.ShouldDropPublish = null;
            foreach (MqttApplicationMessage message in held)
            {
                await relayPeer.Client.PublishAsync(message);
            }

            await cancel.WaitAsync(Wait);
            Assert.True(exchange.Completion.IsCompletedSuccessfully);
            Assert.Equal(ExchangeState.Completed, invokerState.State);
            Assert.False(exchange.IsCanceled);
            Assert.False(exchange.CancellationToken.IsCancellationRequested);
            Assert.Equal(["echo q0"], (await ReadAllAsync(responses.Entries)).Select(r => r.Payload));
            Assert.Equal(["d:0", "c:1:last"], Received(invokerPeer.Client));
        }

        // Repro_5b_SimultaneousCancelDrop: both sides cancel at once and the executor's Canceled is dropped; the invoker still ends as
        // canceled, at 3x the liveness interval or at the exchange timeout, instead of hanging.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Trace5b_SimultaneousCancelWithDroppedCanceledEndsCanceled(bool useLiveness)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            string responseTopic = $"clients/invoker/{RunTopic}";
            TaskCompletionSource<IExchangeHandle> executorExchange = NewSignal<IExchangeHandle>();
            int dropped = 0;

            world.Broker.ShouldDropPublish = message =>
                message.Topic == responseTopic && UserProperty(message, AkriSystemProperties.Status) == "499" && Interlocked.Increment(ref dropped) > 0;

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (_, _, exchange) =>
            {
                executorExchange.TrySetResult(exchange);
                return Idle();
            });
            await executor.StartAsync();

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource never = NewSignal();
            (_, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(
                Requests(["q0", never.Task]),
                livenessInterval: useLiveness ? L : null);
            ExchangeStateMachine invokerState = InvokerStateMachine(exchange);

            // Both Canceled messages cross: the executor's is dropped, and the invoker's ends the executor's own cancellation.
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            Task executorCancel = executorSide.CancelAsync();
            await WaitUntilAsync(() => Volatile.Read(ref dropped) >= 1);
            Task invokerCancel = exchange.CancelAsync();

            await executorCancel.WaitAsync(Wait);
            Assert.True(executorSide.IsCanceled);
            await WaitUntilAsync(() => Received(executorPeer.Client).Contains("s:0:499"));
            await world.Broker.WaitForIdleAsync();
            Assert.False(invokerCancel.IsCompleted);
            Assert.Equal(ExchangeState.Canceling, invokerState.State);

            world.Time.Advance(useLiveness ? L * 3 : T);

            await invokerCancel.WaitAsync(Wait);
            Assert.True(exchange.IsCanceled);
            Assert.True(exchange.Completion.IsCanceled);
            Assert.False(exchange.HasTimedOut);
            Assert.Equal(ExchangeState.CanceledOwn, invokerState.State);
            Assert.Empty(invokerPeer.Client.ReceivedMessages);
        }

        // A Failed from a replacement executor after the first executor's last keeps the closed response stream intact and faults
        // only the exchange's completion.
        [Fact]
        public async Task PostLastFailedFromReplacementExecutorFaultsOnlyCompletion()
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer e1Peer = await world.ConnectAsync("e1");
            Peer e2Peer = await world.ConnectAsync("e2");
            int e2Invocations = 0;

            await using RunExecutor e1 = NewRunExecutor(world, e1Peer, (requests, _, _) => EchoFirstOnly(requests), Group);
            await e1.StartAsync();
            await using RunExecutor e2 = NewRunExecutor(
                world,
                e2Peer,
                (requests, _, _) =>
                {
                    Interlocked.Increment(ref e2Invocations);
                    return FailOnFirst(requests);
                },
                Group);

            static async IAsyncEnumerable<StreamingExtendedResponse<string>> FailOnFirst(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
            {
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
                {
                    throw new StreamingApplicationException("E-TAKEOVER", "{\"index\":1}", $"Cannot resume at {request.Payload}.");
                }

                yield break;
            }

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource sendSecond = NewSignal();
            TaskCompletionSource never = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", sendSecond.Task, "q1", never.Task]));

            // E1 answers d:0 and closes the response stream while the request stream is still open.
            List<StreamingExtendedResponse<string>> received = await ReadAllAsync(responses.Entries);
            Assert.Equal(["echo q0"], received.Select(r => r.Payload));
            Assert.Equal(["d:0", "c:1:last"], Received(invokerPeer.Client));
            Assert.False(exchange.Completion.IsCompleted);

            await e1Peer.Client.CrashAndExpireSessionAsync();
            await e2.StartAsync();
            sendSecond.SetResult();

            StreamingApplicationException error = await Assert.ThrowsAsync<StreamingApplicationException>(() => exchange.Completion.WaitAsync(Wait));
            Assert.Equal("E-TAKEOVER", error.ErrorCode);
            Assert.Equal("{\"index\":1}", error.ErrorPayload);
            Assert.True(error.IsRemote);
            Assert.Equal(1, Volatile.Read(ref e2Invocations));
            Assert.Equal(["d:0", "c:1:last", "s:0:500"], Received(invokerPeer.Client));
            Assert.False(exchange.IsCanceled);
        }

        // A QoS 1 redelivery of an entry the handler still holds is acknowledged only with the handler's acknowledgement, which is
        // once-only.
        [Fact]
        public async Task ManualAckRedeliveredDuplicateWaitsForHandlerAcknowledgement()
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            TaskCompletionSource<ReceivedStreamingExtendedRequest<string>> first = NewSignal<ReceivedStreamingExtendedRequest<string>>();
            int seen = 0;

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (requests, _, _) => HoldThenAnswer(requests), autoAck: false);
            await executor.StartAsync();

            async IAsyncEnumerable<StreamingExtendedResponse<string>> HoldThenAnswer(
                IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(ct))
                {
                    Interlocked.Increment(ref seen);
                    first.TrySetResult(request);
                }

                yield return new StreamingExtendedResponse<string>("done");
            }

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource closeRequests = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", closeRequests.Task]));

            ReceivedStreamingExtendedRequest<string> request = await first.Task.WaitAsync(Wait);
            await executorPeer.Client.WaitForIdleAsync();
            Assert.Equal(1, executorPeer.Client.InflightCount);
            Assert.Empty(executorPeer.Client.AcknowledgedMessages);

            await executorPeer.Client.DisconnectAndReconnectPersistentAsync();
            await WaitUntilAsync(() => executorPeer.Client.ReceivedMessages.Count(m => m.Dup) == 1);
            await executorPeer.Client.WaitForIdleAsync();
            Assert.Equal(1, executorPeer.Client.InflightCount);
            Assert.Empty(executorPeer.Client.AcknowledgedMessages);
            Assert.Equal(1, Volatile.Read(ref seen));

            await request.AcknowledgeAsync();
            await WaitUntilAsync(() => executorPeer.Client.InflightCount == 0);
            MqttApplicationMessage acknowledged = Assert.Single(executorPeer.Client.AcknowledgedMessages);
            Assert.Equal("d:0", Describe(acknowledged));
            Assert.True(acknowledged.Dup);
            await Assert.ThrowsAsync<InvalidOperationException>(() => request.AcknowledgeAsync());

            closeRequests.SetResult();
            Assert.Equal(["done"], (await ReadAllAsync(responses.Entries)).Select(r => r.Payload));
            await exchange.Completion.WaitAsync(Wait);
            Assert.Equal(1, Volatile.Read(ref seen));
            await WaitUntilAsync(() => executorPeer.Client.InflightCount == 0);
        }

        // An exchange that ends while its handler holds unacknowledged entries releases them, so the client's ordered acknowledgements
        // keep flowing for later messages.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ManualAckEntriesHeldWhenTheExchangeEndsAreFlushed(bool handlerThrows)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            TaskCompletionSource bothHeld = NewSignal();
            TaskCompletionSource throwNow = NewSignal();
            int invocations = 0;

            await using RunExecutor executor = NewRunExecutor(
                world,
                executorPeer,
                (requests, _, _) => Interlocked.Increment(ref invocations) == 1 ? HoldTwo(requests) : AckAndEcho(requests),
                autoAck: false);
            await executor.StartAsync();

            async IAsyncEnumerable<StreamingExtendedResponse<string>> HoldTwo(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests, [EnumeratorCancellation] CancellationToken ct = default)
            {
                List<ReceivedStreamingExtendedRequest<string>> held = [];
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
                {
                    held.Add(request);
                    if (held.Count == 2)
                    {
                        bothHeld.TrySetResult();
                        await throwNow.Task.WaitAsync(ct);
                        throw new StreamingApplicationException("HELD", null, "The handler failed while holding two entries.");
                    }
                }

                yield break;
            }

            static async IAsyncEnumerable<StreamingExtendedResponse<string>> AckAndEcho(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
            {
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
                {
                    await request.AcknowledgeAsync();
                    yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
                }
            }

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource never = NewSignal();
            (_, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(Requests(["q0", "q1", never.Task]));

            await bothHeld.Task.WaitAsync(Wait);
            await executorPeer.Client.WaitForIdleAsync();
            Assert.Equal(2, executorPeer.Client.InflightCount);
            Assert.Empty(executorPeer.Client.AcknowledgedMessages);

            if (handlerThrows)
            {
                throwNow.SetResult();
                StreamingApplicationException error = await Assert.ThrowsAsync<StreamingApplicationException>(() => exchange.Completion.WaitAsync(Wait));
                Assert.Equal("HELD", error.ErrorCode);
            }
            else
            {
                await exchange.CancelAsync().WaitAsync(Wait);
                Assert.True(exchange.IsCanceled);
            }

            await WaitUntilAsync(() => executorPeer.Client.InflightCount == 0);
            string[] expectedAcknowledged = handlerThrows ? ["d:0", "d:1"] : ["d:0", "d:1", "s:0:499"];
            Assert.Equal(expectedAcknowledged, executorPeer.Client.AcknowledgedMessages.Select(Describe));

            // Later messages on the same connection are still acknowledged.
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle next) = await invoker.InvokeStreamingCommandAsync(Requests(["again"]));
            Assert.Equal(["echo again"], (await ReadAllAsync(responses.Entries)).Select(r => r.Payload));
            await next.Completion.WaitAsync(Wait);
            await WaitUntilAsync(() => executorPeer.Client.InflightCount == 0);
            Assert.Equal(handlerThrows ? 4 : 5, executorPeer.Client.AcknowledgedMessages.Count);
        }

        // A session loss reported by IMqttSessionMonitor ends that side's exchanges at once with a local MqttError, sending nothing.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SessionLossEndsExchangesLocallyWithoutPublishing(bool invokerLosesSession)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            TaskCompletionSource<IExchangeHandle> executorExchange = NewSignal<IExchangeHandle>();

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (requests, _, exchange) =>
            {
                executorExchange.TrySetResult(exchange);
                return EchoFirstThenIdle(requests);
            });
            await executor.StartAsync();

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource never = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", never.Task]));

            await using IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.Equal("echo q0", entries.Current.Payload);
            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            await world.Broker.WaitForIdleAsync();
            int toInvoker = invokerPeer.Client.ReceivedMessages.Count;
            int toExecutor = executorPeer.Client.ReceivedMessages.Count;

            (InMemoryMqttClient lostClient, IExchangeHandle local, IExchangeHandle remote) = invokerLosesSession
                ? (invokerPeer.Client, exchange, executorSide)
                : (executorPeer.Client, executorSide, exchange);

            await lostClient.TriggerSessionLostAsync();

            Assert.True(local.Completion.IsCompleted);
            AkriMqttException error = await Assert.ThrowsAsync<AkriMqttException>(() => local.Completion);
            Assert.Equal(AkriMqttErrorKind.MqttError, error.Kind);
            Assert.False(error.IsRemote);
            Assert.True(local.CancellationToken.IsCancellationRequested);
            if (invokerLosesSession)
            {
                AkriMqttException streamError = await Assert.ThrowsAsync<AkriMqttException>(() => entries.MoveNextAsync().AsTask().WaitAsync(Wait));
                Assert.Equal(AkriMqttErrorKind.MqttError, streamError.Kind);
            }

            await Task.Delay(50);
            await world.Broker.WaitForIdleAsync();
            Assert.Equal(toInvoker, invokerPeer.Client.ReceivedMessages.Count);
            Assert.Equal(toExecutor, executorPeer.Client.ReceivedMessages.Count);
            Assert.False(remote.Completion.IsCompleted);
        }

        // When the exchange ends, production stops and the abort token fires before the request stream ends: a handler blocked
        // reading requests wakes into an exchange whose production already stopped, so its unwinding is never sent as 500 Failed,
        // neither ahead of the executor's 499 reply to the invoker's cancellation nor after a session loss.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HandlerBlockedOnRequestsNeverPublishesFailedWhenTheExchangeEnds(bool executorLosesSession)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            string responseTopic = $"clients/invoker/{RunTopic}";
            TaskCompletionSource<IExchangeHandle> blocked = NewSignal<IExchangeHandle>();
            TaskCompletionSource<bool> wokeAfterAbort = NewSignal<bool>();
            ConcurrentQueue<MqttApplicationMessage> responsesPublished = new();

            world.Broker.ShouldDropPublish = message =>
            {
                if (message.Topic == responseTopic)
                {
                    responsesPublished.Enqueue(message);
                }

                return false;
            };

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (requests, _, exchange) => BlockOnRequests(requests, exchange));
            await executor.StartAsync();

            // Reads the request stream without a cancellation token, so only the end of that stream wakes it.
            async IAsyncEnumerable<StreamingExtendedResponse<string>> BlockOnRequests(
                IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
                IExchangeHandle exchange)
            {
                try
                {
                    await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
                    {
                        blocked.TrySetResult(exchange);
                    }
                }
                finally
                {
                    wokeAfterAbort.TrySetResult(exchange.CancellationToken.IsCancellationRequested);
                }

                yield break;
            }

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource never = NewSignal();
            (_, IExchangeHandle exchange) = await invoker.InvokeStreamingCommandAsync(Requests(["q0", never.Task]));
            IExchangeHandle executorSide = await blocked.Task.WaitAsync(Wait);

            if (executorLosesSession)
            {
                await executorPeer.Client.TriggerSessionLostAsync();
                AkriMqttException lost = await Assert.ThrowsAsync<AkriMqttException>(() => executorSide.Completion.WaitAsync(Wait));
                Assert.Equal(AkriMqttErrorKind.MqttError, lost.Kind);
            }
            else
            {
                await exchange.CancelAsync().WaitAsync(Wait);
                Assert.True(exchange.IsCanceled);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executorSide.Completion.WaitAsync(Wait));
                Assert.True(executorSide.IsCanceled);
            }

            Assert.True(await wokeAfterAbort.Task.WaitAsync(Wait));
            await Task.Delay(50);
            await world.Broker.WaitForIdleAsync();

            string[] expected = executorLosesSession ? [] : ["s:0:499"];
            Assert.DoesNotContain(responsesPublished, m => UserProperty(m, AkriSystemProperties.Status) == "500");
            Assert.Equal(expected, responsesPublished.Select(Describe));
        }

        // A property initializer that rejects its value throws after the constructor ran: the instance the caller never receives
        // must not have left a handler attached to the MQTT client.
        [Fact]
        public async Task FailedPropertyInitializerLeavesNoHandlerOnTheMqttClient()
        {
            await using World world = new();
            Peer peer = await world.ConnectAsync("config");

            Assert.Throws<AkriMqttException>(() => new CompleteInvoker(peer.Context, peer.Client) { RequireCompleteStream = false });
            Assert.Throws<AkriMqttException>(() => new CompleteExecutor(peer.Context, peer.Client)
            {
                RequireCompleteStream = false,
                OnStreamingCommandReceived = (requests, _, _) => EchoAll(requests),
            });
            Assert.Throws<AkriMqttException>(() => new RunInvoker(peer.Context, peer.Client) { StreamBufferLimit = 0 });
            Assert.Throws<AkriMqttException>(() => new RunExecutor(peer.Context, peer.Client)
            {
                StreamBufferLimit = 0,
                OnStreamingCommandReceived = (requests, _, _) => EchoAll(requests),
            });

            Assert.Equal(0, peer.Client.MessageReceivedHandlerCount);
            Assert.Equal(0, peer.Client.SessionLostHandlerCount);

            // A valid executor attaches its handlers when started and detaches them when disposed.
            RunExecutor executor = NewRunExecutor(world, peer, (requests, _, _) => EchoAll(requests));
            await executor.StartAsync();
            Assert.Equal(1, peer.Client.MessageReceivedHandlerCount);
            Assert.Equal(1, peer.Client.SessionLostHandlerCount);
            await executor.DisposeAsync();
            Assert.Equal(0, peer.Client.MessageReceivedHandlerCount);
            Assert.Equal(0, peer.Client.SessionLostHandlerCount);
        }

        // The executor stops subscribing mid-stream: the invoker's next request finds no subscriber.
        [Fact]
        public async Task ExecutorUnsubscribingMidStreamFailsTheInvokerWithNoAvailableStreamingExecutor()
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (requests, _, _) => EchoFirstThenIdle(requests));
            await executor.StartAsync();

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource sendSecond = NewSignal();
            TaskCompletionSource never = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", sendSecond.Task, "q1", never.Task]));

            await using IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator();
            Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.Equal("echo q0", entries.Current.Payload);

            await executor.StopAsync();
            sendSecond.SetResult();

            await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(() => exchange.Completion.WaitAsync(Wait));
            await Assert.ThrowsAsync<NoAvailableStreamingExecutorException>(() => entries.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.False(exchange.IsCanceled);
        }

        // The invoker stops subscribing (or loses its session) mid-stream: the executor's next response finds no subscriber.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task InvokerGoneMidStreamFailsTheExecutorWithNoAvailableStreamingInvoker(bool invokerSessionEnds)
        {
            await using World world = new();
            Peer invokerPeer = await world.ConnectAsync("invoker");
            Peer executorPeer = await world.ConnectAsync("executor");
            TaskCompletionSource<IExchangeHandle> executorExchange = NewSignal<IExchangeHandle>();
            TaskCompletionSource sendSecondResponse = NewSignal();

            await using RunExecutor executor = NewRunExecutor(world, executorPeer, (requests, _, exchange) =>
            {
                executorExchange.TrySetResult(exchange);
                return TwoResponses(requests);
            });
            await executor.StartAsync();

            async IAsyncEnumerable<StreamingExtendedResponse<string>> TwoResponses(
                IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
                [EnumeratorCancellation] CancellationToken ct = default)
            {
                await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(ct))
                {
                    yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
                    break;
                }

                await sendSecondResponse.Task.WaitAsync(ct);
                yield return new StreamingExtendedResponse<string>("second");
            }

            await using RunInvoker invoker = NewRunInvoker(world, invokerPeer);
            TaskCompletionSource never = NewSignal();
            (IResponseStream<StreamingExtendedResponse<string>> responses, IExchangeHandle exchange) =
                await invoker.InvokeStreamingCommandAsync(Requests(["q0", never.Task]));

            await using (IAsyncEnumerator<StreamingExtendedResponse<string>> entries = responses.Entries.GetAsyncEnumerator())
            {
                Assert.True(await entries.MoveNextAsync().AsTask().WaitAsync(Wait));
                Assert.Equal("echo q0", entries.Current.Payload);
            }

            IExchangeHandle executorSide = await executorExchange.Task.WaitAsync(Wait);
            if (invokerSessionEnds)
            {
                await invokerPeer.Client.CrashAndExpireSessionAsync();
                AkriMqttException lost = await Assert.ThrowsAsync<AkriMqttException>(() => exchange.Completion.WaitAsync(Wait));
                Assert.Equal(AkriMqttErrorKind.MqttError, lost.Kind);
            }
            else
            {
                await invoker.StopAsync();
            }

            sendSecondResponse.SetResult();

            await Assert.ThrowsAsync<NoAvailableStreamingInvokerException>(() => executorSide.Completion.WaitAsync(Wait));
            Assert.False(executorSide.IsCanceled);
            Assert.True(executorSide.CancellationToken.IsCancellationRequested);
            if (!invokerSessionEnds)
            {
                Assert.False(exchange.Completion.IsCompleted);
            }
        }

        private static RunExecutor NewRunExecutor(
            World world,
            Peer peer,
            Func<IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>>, RequestStreamMetadata, IExchangeHandle, IAsyncEnumerable<StreamingExtendedResponse<string>>> handler,
            string serviceGroupId = "",
            bool autoAck = true) =>
            new(peer.Context, peer.Client)
            {
                TimeProvider = world.Time,
                ServiceGroupId = serviceGroupId,
                AutomaticallyAcknowledgeRequests = autoAck,
                OnStreamingCommandReceived = handler,
            };

        private static RunInvoker NewRunInvoker(World world, Peer peer) => new(peer.Context, peer.Client) { TimeProvider = world.Time };

        private static ExchangeStateMachine InvokerStateMachine(IExchangeHandle exchange) =>
            ((ExchangeHandle<string, string, StreamingExtendedResponse<string>>)exchange).StateMachine;

        // The first invoker client ID whose $partition the broker routes to the given member of a shared group of the given size.
        private static string InvokerIdRoutedTo(int memberIndex, int memberCount)
        {
            for (int i = 0; ; i++)
            {
                string clientId = $"invoker-{i}";
                if (InMemoryMqttBroker.ComputePartitionIndex(clientId, memberCount) == memberIndex)
                {
                    return clientId;
                }
            }
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            DateTime deadline = DateTime.UtcNow + Wait;
            while (!condition())
            {
                if (DateTime.UtcNow > deadline)
                {
                    throw new TimeoutException("The condition was not met in time.");
                }

                await Task.Delay(1);
            }
        }

        private static string? UserProperty(MqttApplicationMessage message, string name) =>
            message.UserProperties?.FirstOrDefault(p => p.Name == name)?.Value;

        // The __stream value without the request direction's timeout and liveness, with a status's __stat: d:0, c:1:last, s:1:412.
        private static string Describe(MqttApplicationMessage message)
        {
            string? stream = UserProperty(message, AkriSystemProperties.Stream);
            if (stream == null)
            {
                return "?";
            }

            string[] parts = stream.Split(':');
            return parts[0] switch
            {
                "d" => $"d:{parts[1]}",
                "c" => $"c:{parts[1]}:{parts[2]}",
                _ => $"s:{parts[1]}:{UserProperty(message, AkriSystemProperties.Status)}",
            };
        }

        private static List<string> Received(InMemoryMqttClient client) => client.ReceivedMessages.Select(Describe).ToList();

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

        // Yields each payload in turn; a Task step waits for it before going on.
        private static async IAsyncEnumerable<StreamingExtendedRequest<string>> Requests(object[] script, [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (object step in script)
            {
                if (step is Task gate)
                {
                    await gate.WaitAsync(ct);
                }
                else
                {
                    await Task.Yield();
                    yield return new StreamingExtendedRequest<string>((string)step);
                }
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> DrainThenIdle(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            TaskCompletionSource<ReceivedStreamingExtendedRequest<string>>? first,
            TaskCompletionSource? consumed,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(ct))
            {
                first?.TrySetResult(request);
            }

            consumed?.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoAll(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
            }
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoFirstOnly(IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests)
            {
                yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
                yield break;
            }
        }

        // Answers the first request, then waits without reading the request stream until production stops.
        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> EchoFirstThenIdle(
            IAsyncEnumerable<ReceivedStreamingExtendedRequest<string>> requests,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (ReceivedStreamingExtendedRequest<string> request in requests.WithCancellation(ct))
            {
                yield return new StreamingExtendedResponse<string>($"echo {request.Payload}");
                break;
            }

            await Task.Delay(Timeout.Infinite, ct);
        }

        private static async IAsyncEnumerable<StreamingExtendedResponse<string>> Idle([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            yield break;
        }

        private sealed record Peer(InMemoryMqttClient Client, ApplicationContext Context);

        private sealed class World : IAsyncDisposable
        {
            private readonly List<Peer> _peers = [];

            public InMemoryMqttBroker Broker { get; } = new();

            public ManualTimeProvider Time { get; } = new();

            public async Task<Peer> ConnectAsync(string clientId)
            {
                Peer peer = new(await Broker.ConnectClientAsync(clientId), new ApplicationContext());
                _peers.Add(peer);
                return peer;
            }

            public async ValueTask DisposeAsync()
            {
                foreach (Peer peer in _peers)
                {
                    await peer.Client.DisposeAsync();
                    await peer.Context.DisposeAsync();
                }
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
    }
}
