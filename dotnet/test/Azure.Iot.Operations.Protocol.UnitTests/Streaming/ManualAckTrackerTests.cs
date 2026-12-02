// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class ManualAckTrackerTests
    {
        private static readonly (string NodeId, uint Index, DateTime Timestamp, int Counter) Key0 = ("inv", 0, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 0);
        private static readonly (string NodeId, uint Index, DateTime Timestamp, int Counter) Key1 = ("inv", 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), 1);

        private readonly List<MqttApplicationMessageReceivedEventArgs> _acked = [];

        private MqttApplicationMessageReceivedEventArgs NewArgs(ushort packetId)
        {
            return new MqttApplicationMessageReceivedEventArgs(
                "executor",
                new MqttApplicationMessage("cmd"),
                packetId,
                (args, _) =>
                {
                    lock (_acked)
                    {
                        _acked.Add(args);
                    }

                    return Task.CompletedTask;
                });
        }

        [Fact]
        public async Task AcknowledgeIsOnceOnly()
        {
            ManualAckTracker tracker = new();
            MqttApplicationMessageReceivedEventArgs args = NewArgs(1);

            Func<CancellationToken, Task> ack = tracker.TrackIncomingData(Key0, args);

            Assert.False(args.AutoAcknowledge);
            Assert.Empty(_acked);
            Assert.Equal(1, tracker.PendingCount);

            await ack(CancellationToken.None);

            Assert.Equal([args], _acked);
            Assert.Equal(0, tracker.PendingCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ack(CancellationToken.None));
            Assert.Single(_acked);
        }

        [Fact]
        public async Task PendingRedeliveryIsAcknowledgedWithTheHandlersAcknowledgement()
        {
            ManualAckTracker tracker = new();
            MqttApplicationMessageReceivedEventArgs original = NewArgs(1);
            MqttApplicationMessageReceivedEventArgs redelivery1 = NewArgs(2);
            MqttApplicationMessageReceivedEventArgs redelivery2 = NewArgs(3);

            Func<CancellationToken, Task> ack = tracker.TrackIncomingData(Key0, original);
            tracker.HandleDuplicateRedelivery(Key0, redelivery1);
            tracker.HandleDuplicateRedelivery(Key0, redelivery2);

            Assert.False(redelivery1.AutoAcknowledge);
            Assert.False(redelivery2.AutoAcknowledge);
            Assert.Empty(_acked);

            await ack(CancellationToken.None);

            Assert.Equal([original, redelivery1, redelivery2], _acked);
        }

        [Fact]
        public async Task RedeliveryAfterHandlerAcknowledgedOrUntrackedIsAutoAcknowledged()
        {
            ManualAckTracker tracker = new();
            Func<CancellationToken, Task> ack = tracker.TrackIncomingData(Key0, NewArgs(1));
            await ack(CancellationToken.None);

            MqttApplicationMessageReceivedEventArgs afterAck = NewArgs(2);
            afterAck.AutoAcknowledge = false;
            tracker.HandleDuplicateRedelivery(Key0, afterAck);
            Assert.True(afterAck.AutoAcknowledge);

            MqttApplicationMessageReceivedEventArgs untracked = NewArgs(3);
            tracker.HandleDuplicateRedelivery(Key1, untracked);
            Assert.True(untracked.AutoAcknowledge);

            Assert.Single(_acked);
        }

        [Fact]
        public async Task AcknowledgeAllRemainingAcknowledgesEveryPendingMessage()
        {
            ManualAckTracker tracker = new();
            MqttApplicationMessageReceivedEventArgs entry0 = NewArgs(1);
            MqttApplicationMessageReceivedEventArgs entry1 = NewArgs(2);
            MqttApplicationMessageReceivedEventArgs entry1Redelivery = NewArgs(3);

            Func<CancellationToken, Task> ack0 = tracker.TrackIncomingData(Key0, entry0);
            Func<CancellationToken, Task> ack1 = tracker.TrackIncomingData(Key1, entry1);
            tracker.HandleDuplicateRedelivery(Key1, entry1Redelivery);
            await ack0(CancellationToken.None);

            await tracker.AcknowledgeAllRemainingAsync();

            Assert.Equal([entry0, entry1, entry1Redelivery], _acked);
            Assert.Equal(0, tracker.PendingCount);

            // A late handler acknowledgement after the exchange ended does nothing more, but is still once-only.
            await ack1(CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() => ack1(CancellationToken.None));
            Assert.Equal(3, _acked.Count);

            // Messages arriving after the exchange ended are acknowledged at once.
            MqttApplicationMessageReceivedEventArgs late = NewArgs(4);
            tracker.HandleDuplicateRedelivery(Key1, late);
            Assert.True(late.AutoAcknowledge);

            MqttApplicationMessageReceivedEventArgs lateNew = NewArgs(5);
            Func<CancellationToken, Task> lateAck = tracker.TrackIncomingData(("inv", 2, DateTime.UtcNow, 0), lateNew);
            Assert.True(lateNew.AutoAcknowledge);
            await lateAck(CancellationToken.None);
            Assert.Equal(3, _acked.Count);
        }

        [Fact]
        public async Task AcknowledgeAllRemainingIgnoresMessagesAlreadyAcknowledged()
        {
            ManualAckTracker tracker = new();
            MqttApplicationMessageReceivedEventArgs entry0 = NewArgs(1);
            _ = tracker.TrackIncomingData(Key0, entry0);

            // The transport message was acknowledged directly, for example concurrently with the exchange ending.
            await entry0.AcknowledgeAsync(CancellationToken.None);

            await tracker.AcknowledgeAllRemainingAsync();

            Assert.Equal([entry0], _acked);
        }
    }
}
