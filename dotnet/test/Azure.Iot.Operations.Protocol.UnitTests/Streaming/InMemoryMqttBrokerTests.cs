// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class InMemoryMqttBrokerTests
    {
        private const string Share = "$share/executors/cmd/+";
        private const string CommandTopic = "cmd/run";

        private static MqttApplicationMessage Message(string topic, string body, string? partition = null)
        {
            MqttApplicationMessage message = new(topic) { PayloadSegment = System.Text.Encoding.UTF8.GetBytes(body) };
            if (partition != null)
            {
                message.AddUserProperty(InMemoryMqttBroker.PartitionUserProperty, partition);
            }

            return message;
        }

        private static ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> Record(InMemoryMqttClient client, Func<MqttApplicationMessageReceivedEventArgs, bool>? holdAck = null)
        {
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = new();
            client.ApplicationMessageReceivedAsync += args =>
            {
                if (holdAck?.Invoke(args) == true)
                {
                    args.AutoAcknowledge = false;
                }

                received.Enqueue(args);
                return Task.CompletedTask;
            };

            return received;
        }

        private static List<string?> Bodies(IEnumerable<MqttApplicationMessageReceivedEventArgs> received)
        {
            return received.Select(a => a.ApplicationMessage.ConvertPayloadToString()).ToList();
        }

        private static string FindPartition(Func<string, bool> predicate)
        {
            for (int i = 0; ; i++)
            {
                string candidate = $"invoker-{i}";
                if (predicate(candidate))
                {
                    return candidate;
                }
            }
        }

        [Fact]
        public async Task SharedSubscriptionRoutesEachPartitionToOneMember()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient invoker = await broker.ConnectClientAsync("invoker");
            InMemoryMqttClient[] executors = [await broker.ConnectClientAsync("e1"), await broker.ConnectClientAsync("e2"), await broker.ConnectClientAsync("e3")];
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>[] received = executors.Select(e => Record(e)).ToArray();
            foreach (InMemoryMqttClient executor in executors)
            {
                await executor.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            }

            Assert.Equal(["e1", "e2", "e3"], broker.GetSharedGroupMembers("executors", "cmd/+"));

            string partitionA = "invoker-A";
            string partitionB = FindPartition(p => InMemoryMqttBroker.ComputePartitionIndex(p, 3) != InMemoryMqttBroker.ComputePartitionIndex(partitionA, 3));
            for (int i = 0; i < 5; i++)
            {
                Assert.Equal(MqttClientPublishReasonCode.Success, (await invoker.PublishAsync(Message(CommandTopic, $"a{i}", partitionA))).ReasonCode);
                Assert.Equal(MqttClientPublishReasonCode.Success, (await invoker.PublishAsync(Message(CommandTopic, $"b{i}", partitionB))).ReasonCode);
            }

            await broker.WaitForIdleAsync();

            int indexA = InMemoryMqttBroker.ComputePartitionIndex(partitionA, 3);
            int indexB = InMemoryMqttBroker.ComputePartitionIndex(partitionB, 3);
            Assert.Equal(["a0", "a1", "a2", "a3", "a4"], Bodies(received[indexA]));
            Assert.Equal(["b0", "b1", "b2", "b3", "b4"], Bodies(received[indexB]));
            Assert.Empty(received[3 - indexA - indexB]);

            // Without $partition, messages are spread round-robin over the members.
            for (int i = 0; i < 3; i++)
            {
                await invoker.PublishAsync(Message(CommandTopic, $"rr{i}"));
            }

            await broker.WaitForIdleAsync();
            Assert.All(received, r => Assert.Single(r, a => a.ApplicationMessage.ConvertPayloadToString()!.StartsWith("rr", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task SharedGroupMembershipChangeRebalancesPartitions()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient invoker = await broker.ConnectClientAsync("invoker");
            InMemoryMqttClient e1 = await broker.ConnectClientAsync("e1");
            InMemoryMqttClient e2 = await broker.ConnectClientAsync("e2");
            InMemoryMqttClient e3 = await broker.ConnectClientAsync("e3");
            Dictionary<string, ConcurrentQueue<MqttApplicationMessageReceivedEventArgs>> received = new()
            {
                ["e1"] = Record(e1),
                ["e2"] = Record(e2),
                ["e3"] = Record(e3),
            };
            await e1.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            await e2.SubscribeAsync(new MqttClientSubscribeOptions(Share));

            string[] twoMembers = ["e1", "e2"];
            string[] threeMembers = ["e1", "e2", "e3"];
            string partition = FindPartition(p =>
                twoMembers[InMemoryMqttBroker.ComputePartitionIndex(p, 2)] != threeMembers[InMemoryMqttBroker.ComputePartitionIndex(p, 3)]);
            string before = twoMembers[InMemoryMqttBroker.ComputePartitionIndex(partition, 2)];
            string after = threeMembers[InMemoryMqttBroker.ComputePartitionIndex(partition, 3)];

            await invoker.PublishAsync(Message(CommandTopic, "before", partition));
            await e3.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            await invoker.PublishAsync(Message(CommandTopic, "after-join", partition));
            await e3.UnsubscribeAsync(new MqttClientUnsubscribeOptions(Share));
            await invoker.PublishAsync(Message(CommandTopic, "after-leave", partition));
            await broker.WaitForIdleAsync();

            Assert.Contains("before", Bodies(received[before]));
            Assert.Contains("after-join", Bodies(received[after]));
            Assert.Contains("after-leave", Bodies(received[before]));
            Assert.Equal(["e1", "e2"], broker.GetSharedGroupMembers("executors", "cmd/+"));
        }

        [Fact]
        public async Task PublishWithoutSubscribersReturnsNoMatchingSubscribersAndDiscards()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient publisher = await broker.ConnectClientAsync("publisher");
            InMemoryMqttClient subscriber = await broker.ConnectClientAsync("subscriber");
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = Record(subscriber);

            MqttClientPublishResult result = await publisher.PublishAsync(Message("clients/invoker/resp", "lost"));
            Assert.Equal(MqttClientPublishReasonCode.NoMatchingSubscribers, result.ReasonCode);
            Assert.Equal(16, (int)result.ReasonCode);

            await subscriber.SubscribeAsync(new MqttClientSubscribeOptions("clients/+/resp"));
            Assert.Equal(MqttClientPublishReasonCode.Success, (await publisher.PublishAsync(Message("clients/invoker/resp", "kept"))).ReasonCode);
            Assert.Equal(MqttClientPublishReasonCode.NoMatchingSubscribers, (await publisher.PublishAsync(Message("other/topic", "x"))).ReasonCode);
            await broker.WaitForIdleAsync();

            Assert.Equal(["kept"], Bodies(received));
        }

        [Fact]
        public async Task PersistentReconnectRedeliversUnacknowledgedMessagesInOrderWithDup()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient publisher = await broker.ConnectClientAsync("publisher");
            InMemoryMqttClient subscriber = await broker.ConnectClientAsync("subscriber");
            int disconnects = 0;
            subscriber.DisconnectedAsync += _ =>
            {
                Interlocked.Increment(ref disconnects);
                return Task.CompletedTask;
            };

            // The first message is held unacknowledged, so the later messages' PUBACKs are held behind it.
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = Record(
                subscriber,
                a => a.ApplicationMessage.ConvertPayloadToString() == "m0" && !a.ApplicationMessage.Dup);
            await subscriber.SubscribeAsync(new MqttClientSubscribeOptions("data/#"));

            for (int i = 0; i < 3; i++)
            {
                await publisher.PublishAsync(Message("data/x", $"m{i}"));
            }

            await broker.WaitForIdleAsync();
            Assert.Equal(3, subscriber.InflightCount);
            Assert.Empty(subscriber.AcknowledgedMessages);

            await subscriber.DisconnectAndReconnectPersistentAsync();
            await broker.WaitForIdleAsync();

            MqttApplicationMessageReceivedEventArgs[] all = [.. received];
            Assert.Equal(["m0", "m1", "m2", "m0", "m1", "m2"], Bodies(all));
            Assert.All(all.Take(3), a => Assert.False(a.ApplicationMessage.Dup));
            Assert.All(all.Skip(3), a => Assert.True(a.ApplicationMessage.Dup));
            Assert.Equal(1, disconnects);

            // The held acknowledgement from the earlier connection is abandoned.
            await all[0].AcknowledgeAsync(CancellationToken.None);
            Assert.Equal(["m0", "m1", "m2"], subscriber.AcknowledgedMessages.Select(m => m.ConvertPayloadToString()).ToList());
            Assert.Equal(0, subscriber.InflightCount);
        }

        [Fact]
        public async Task UnflushedAcknowledgementsAreLostOnPersistentReconnect()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient publisher = await broker.ConnectClientAsync("publisher");
            InMemoryMqttClient subscriber = await broker.ConnectClientAsync("subscriber");
            subscriber.AutoFlushAcks = false;
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = Record(subscriber);
            await subscriber.SubscribeAsync(new MqttClientSubscribeOptions("data/x"));

            await publisher.PublishAsync(Message("data/x", "alive"));
            await publisher.PublishAsync(Message("data/x", "d0"));
            await broker.WaitForIdleAsync();

            Assert.Empty(subscriber.AcknowledgedMessages);

            await subscriber.DisconnectAndReconnectPersistentAsync();
            await broker.WaitForIdleAsync();
            subscriber.FlushAcks();

            Assert.Equal(["alive", "d0", "alive", "d0"], Bodies(received));
            Assert.Equal(2, subscriber.AcknowledgedMessages.Count);
        }

        [Fact]
        public async Task ReceiveMaximumBoundsInflightMessages()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient publisher = await broker.ConnectClientAsync("publisher");
            InMemoryMqttClient subscriber = await broker.ConnectClientAsync("subscriber", receiveMaximum: 2);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = Record(subscriber, _ => true);
            await subscriber.SubscribeAsync(new MqttClientSubscribeOptions("data/x"));

            for (int i = 0; i < 4; i++)
            {
                await publisher.PublishAsync(Message("data/x", $"m{i}"));
            }

            await broker.WaitForIdleAsync();
            Assert.Equal(["m0", "m1"], Bodies(received));
            Assert.Equal(2, subscriber.QueuedCount);

            // Acknowledging m1 first does not free the window: PUBACKs reach the broker in order.
            MqttApplicationMessageReceivedEventArgs[] delivered = [.. received];
            await delivered[1].AcknowledgeAsync(CancellationToken.None);
            await broker.WaitForIdleAsync();
            Assert.Equal(2, received.Count);

            await delivered[0].AcknowledgeAsync(CancellationToken.None);
            await broker.WaitForIdleAsync();
            Assert.Equal(["m0", "m1", "m2", "m3"], Bodies(received));
        }

        [Fact]
        public async Task CrashWithReclaimRedeliversUnacknowledgedSharedMessagesToRemainingMember()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient invoker = await broker.ConnectClientAsync("invoker");
            InMemoryMqttClient e1 = await broker.ConnectClientAsync("e1");
            InMemoryMqttClient e2 = await broker.ConnectClientAsync("e2");
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE1 = Record(e1, _ => true);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE2 = Record(e2);
            await e1.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            await e2.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            string partition = FindPartition(p => InMemoryMqttBroker.ComputePartitionIndex(p, 2) == 0);

            await invoker.PublishAsync(Message(CommandTopic, "req0", partition));
            await invoker.PublishAsync(Message(CommandTopic, "req1", partition));
            await broker.WaitForIdleAsync();
            Assert.Equal(["req0", "req1"], Bodies(receivedE1));
            Assert.Empty(receivedE2);

            await e1.CrashAndExpireSessionAsync(reclaimUnackedToSharedGroup: true);
            await broker.WaitForIdleAsync();

            Assert.False(e1.IsConnected);
            Assert.Equal(["e2"], broker.GetSharedGroupMembers("executors", "cmd/+"));
            Assert.Equal(["req0", "req1"], Bodies(receivedE2));
            Assert.All(receivedE2, a => Assert.False(a.ApplicationMessage.Dup));
            Assert.Equal(2, e2.AcknowledgedMessages.Count);

            await invoker.PublishAsync(Message(CommandTopic, "req2", partition));
            await broker.WaitForIdleAsync();
            Assert.Equal(["req0", "req1", "req2"], Bodies(receivedE2));
        }

        [Fact]
        public async Task CrashWithoutReclaimDiscardsUnacknowledgedMessages()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient invoker = await broker.ConnectClientAsync("invoker");
            InMemoryMqttClient e1 = await broker.ConnectClientAsync("e1");
            InMemoryMqttClient e2 = await broker.ConnectClientAsync("e2");
            _ = Record(e1, _ => true);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE2 = Record(e2);
            await e1.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            await e2.SubscribeAsync(new MqttClientSubscribeOptions(Share));
            string partition = FindPartition(p => InMemoryMqttBroker.ComputePartitionIndex(p, 2) == 0);

            await invoker.PublishAsync(Message(CommandTopic, "req0", partition));
            await broker.WaitForIdleAsync();

            await e1.CrashAndExpireSessionAsync();
            await broker.WaitForIdleAsync();
            Assert.Empty(receivedE2);

            // The crashed client can reconnect with a new, empty session.
            await e1.ConnectAsync(new MqttClientOptions(new MqttClientTcpOptions("localhost", 1883)) { ClientId = "e1", CleanSession = false });
            Assert.True(e1.IsConnected);
            Assert.Equal(0, e1.InflightCount);
            Assert.Equal(["e2"], broker.GetSharedGroupMembers("executors", "cmd/+"));
        }

        [Fact]
        public async Task DisconnectWithSessionExpiryKeepsSharedMembershipAndQueuesUntilReconnect()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient invoker = await broker.ConnectClientAsync("invoker");

            // The standard MqttSessionClient initial connect: Clean Start with a non-zero session expiry interval.
            InMemoryMqttClient e1 = await broker.ConnectClientAsync("e1", cleanStart: true, sessionExpiryInterval: 3600);
            InMemoryMqttClient e2 = await broker.ConnectClientAsync("e2", cleanStart: true, sessionExpiryInterval: 3600);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE1 = Record(e1);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE2 = Record(e2);
            bool? sessionPresent = null;
            e1.ConnectedAsync += args =>
            {
                sessionPresent = args.ConnectResult.IsSessionPresent;
                return Task.CompletedTask;
            };
            await e1.SubscribeAsync(new MqttClientSubscribeOptions("$share/g/cmd"));
            await e2.SubscribeAsync(new MqttClientSubscribeOptions("$share/g/cmd"));
            string partition = FindPartition(p => InMemoryMqttBroker.ComputePartitionIndex(p, 2) == 0);

            await e1.DisconnectAsync();
            Assert.False(e1.IsConnected);
            Assert.Equal(["e1", "e2"], broker.GetSharedGroupMembers("g", "cmd"));

            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(MqttClientPublishReasonCode.Success, (await invoker.PublishAsync(Message("cmd", $"q{i}", partition))).ReasonCode);
            }

            await broker.WaitForIdleAsync();
            Assert.Empty(receivedE1);
            Assert.Empty(receivedE2);
            Assert.Equal(3, e1.QueuedCount);

            await e1.ReconnectAsync();
            await broker.WaitForIdleAsync();

            Assert.True(sessionPresent);
            Assert.Equal(["q0", "q1", "q2"], Bodies(receivedE1));
            Assert.Empty(receivedE2);
            Assert.Equal(3, e1.AcknowledgedMessages.Count);
        }

        [Fact]
        public async Task DisconnectWithZeroSessionExpiryEndsSessionAndLeavesSharedGroup()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient invoker = await broker.ConnectClientAsync("invoker");
            InMemoryMqttClient e1 = await broker.ConnectClientAsync("e1", cleanStart: true, sessionExpiryInterval: 0);
            InMemoryMqttClient e2 = await broker.ConnectClientAsync("e2", cleanStart: true, sessionExpiryInterval: 3600);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE1 = Record(e1);
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> receivedE2 = Record(e2);
            bool? sessionPresent = null;
            e1.ConnectedAsync += args =>
            {
                sessionPresent = args.ConnectResult.IsSessionPresent;
                return Task.CompletedTask;
            };
            await e1.SubscribeAsync(new MqttClientSubscribeOptions("$share/g/cmd"));
            await e2.SubscribeAsync(new MqttClientSubscribeOptions("$share/g/cmd"));
            string partition = FindPartition(p => InMemoryMqttBroker.ComputePartitionIndex(p, 2) == 0);

            await e1.DisconnectAsync();
            Assert.Equal(["e2"], broker.GetSharedGroupMembers("g", "cmd"));

            await invoker.PublishAsync(Message("cmd", "q0", partition));
            await broker.WaitForIdleAsync();
            Assert.Equal(0, e1.QueuedCount);
            Assert.Equal(["q0"], Bodies(receivedE2));

            await e1.ReconnectAsync();
            await broker.WaitForIdleAsync();

            Assert.False(sessionPresent);
            Assert.Empty(receivedE1);
            Assert.Equal(["e2"], broker.GetSharedGroupMembers("g", "cmd"));
        }

        [Fact]
        public async Task FaultHooksDropOrRejectPublishes()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient publisher = await broker.ConnectClientAsync("publisher");
            InMemoryMqttClient subscriber = await broker.ConnectClientAsync("subscriber");
            ConcurrentQueue<MqttApplicationMessageReceivedEventArgs> received = Record(subscriber);
            await subscriber.SubscribeAsync(new MqttClientSubscribeOptions("data/x"));

            broker.ShouldDropPublish = m => m.ConvertPayloadToString() == "expired";
            broker.PublishReasonOverride = m => m.ConvertPayloadToString() == "quota" ? MqttClientPublishReasonCode.QuotaExceeded : null;

            Assert.Equal(MqttClientPublishReasonCode.Success, (await publisher.PublishAsync(Message("data/x", "expired"))).ReasonCode);
            Assert.Equal(MqttClientPublishReasonCode.QuotaExceeded, (await publisher.PublishAsync(Message("data/x", "quota"))).ReasonCode);
            Assert.Equal(MqttClientPublishReasonCode.Success, (await publisher.PublishAsync(Message("data/x", "ok"))).ReasonCode);
            await broker.WaitForIdleAsync();

            Assert.Equal(["ok"], Bodies(received));
        }

        [Fact]
        public async Task SessionLostFiresOnlyWhenTheSessionEndsAndReachesEverySubscriber()
        {
            InMemoryMqttBroker broker = new();
            InMemoryMqttClient persistent = await broker.ConnectClientAsync("persistent");
            InMemoryMqttClient ephemeral = await broker.ConnectClientAsync("ephemeral", sessionExpiryInterval: 0);
            IMqttSessionMonitor monitor = persistent;

            List<string> notified = [];
            monitor.SessionLostAsync += _ => throw new InvalidOperationException("first subscriber fails");
            monitor.SessionLostAsync += args =>
            {
                notified.Add($"persistent:{args.Reason}");
                return Task.CompletedTask;
            };
            ((IMqttSessionMonitor)ephemeral).SessionLostAsync += args =>
            {
                notified.Add($"ephemeral:{args.Reason}");
                return Task.CompletedTask;
            };

            await persistent.DisconnectAndReconnectPersistentAsync();
            await persistent.DisconnectAsync();
            await persistent.ReconnectAsync();
            Assert.Empty(notified);

            await persistent.CrashAndExpireSessionAsync();
            Assert.Equal(["persistent:UnspecifiedError"], notified);
            Assert.Single(persistent.HandlerExceptions);

            await persistent.CrashAndExpireSessionAsync();
            Assert.Equal(["persistent:UnspecifiedError"], notified);

            await ephemeral.DisconnectAsync();
            Assert.Equal(["persistent:UnspecifiedError", "ephemeral:NormalDisconnection"], notified);

            await persistent.TriggerSessionLostAsync(MqttClientDisconnectReason.SessionTakenOver);
            Assert.Equal(["persistent:UnspecifiedError", "ephemeral:NormalDisconnection", "persistent:SessionTakenOver"], notified);
        }
    }
}
