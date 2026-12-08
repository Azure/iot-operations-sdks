// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // Steps: "hold x i" delivers message x as entry i, "dup x i" receives message x as a data message not delivered with entry i's
    // key, "ack i" is the handler acknowledging entry i, "release" is the exchange ending. The outcome lists the messages
    // acknowledged by the tracker, then those left to the client's automatic acknowledgement.
    public class ManualAckTrackerTests
    {
        [Theory]
        [InlineData("hold a 0", "acked= auto=")]
        [InlineData("hold a 0; ack 0", "acked=a auto=")]
        [InlineData("hold a 0; ack 0; ack 0", "acked=a auto=")]
        [InlineData("hold a 0; hold b 1; ack 1", "acked=b auto=")]
        [InlineData("hold a 0; dup b 0; ack 0", "acked=a,b auto=")]
        [InlineData("dup b 0", "acked= auto=b")]
        [InlineData("hold a 0; ack 0; dup b 0", "acked=a auto=b")]
        [InlineData("hold a 0; hold b 1; release", "acked=a,b auto=")]
        [InlineData("hold a 0; release; ack 0", "acked=a auto=")]
        [InlineData("hold a 0; release; dup b 0", "acked=a auto=b")]
        [InlineData("release; hold a 0; ack 0", "acked= auto=a")]
        public async Task Acknowledges(string steps, string outcome)
        {
            ManualAckTracker tracker = new();
            List<string> acked = [];
            Dictionary<string, MqttApplicationMessageReceivedEventArgs> messages = [];
            Dictionary<uint, Func<CancellationToken, Task>> entries = [];

            foreach (string[] step in steps.Split("; ").Select(s => s.Split(' ')))
            {
                switch (step[0])
                {
                    case "hold":
                        entries[uint.Parse(step[2])] = tracker.Hold(uint.Parse(step[2]), Timestamp(step[2]), Message(step[1]));
                        break;
                    case "dup":
                        tracker.NotDelivered(uint.Parse(step[2]), Timestamp(step[2]), Message(step[1]));
                        break;
                    case "ack":
                        await entries[uint.Parse(step[1])](CancellationToken.None);
                        break;
                    default:
                        tracker.ReleaseAll();
                        break;
                }
            }

            string auto = string.Join(",", messages.Where(m => m.Value.AutoAcknowledge).Select(m => m.Key));
            Assert.Equal(outcome, $"acked={string.Join(",", acked)} auto={auto}");

            MqttApplicationMessageReceivedEventArgs Message(string name)
            {
                messages[name] = new("client", new MqttApplicationMessage("t"), 1, (_, _) =>
                {
                    acked.Add(name);
                    return Task.CompletedTask;
                });
                return messages[name];
            }
        }

        // A redelivery carries the same index and timestamp as its original.
        private static HybridLogicalClock Timestamp(string index) => new(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), int.Parse(index), "producer");
    }
}
