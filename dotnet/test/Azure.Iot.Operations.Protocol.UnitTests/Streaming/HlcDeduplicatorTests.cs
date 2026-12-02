// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class HlcDeduplicatorTests
    {
        private static readonly DateTime BaseTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static HybridLogicalClock Ts(string nodeId, int milliseconds, int counter = 0)
        {
            return new HybridLogicalClock(BaseTime.AddMilliseconds(milliseconds), counter, nodeId);
        }

        [Fact]
        public void NewEntriesThenRedeliveriesAreDuplicates()
        {
            HlcDeduplicator dedup = new();

            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("p", 1), false, false));
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("p", 1, 1), false, false));
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("p", 2), false, false));

            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("p", 1), false, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("p", 1, 1), false, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("p", 2), false, false));

            // A redelivery after the stream closed is still a duplicate, never new data after last.
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("p", 2), false, true));
            Assert.Equal(1, dedup.NodeCount);
        }

        [Fact]
        public void RestartedProducerWithNewNodeIdIsNeverComparedAcrossNodes()
        {
            HlcDeduplicator dedup = new();

            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("old", 1000), false, false));

            // The restarted producer's wall clock is behind, but its timestamps are only compared with its own node ID.
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("new", 5), false, false));
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("new", 6), false, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("new", 5), false, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("old", 1000), false, false));

            // Node IDs are compared ordinally.
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("NEW", 5), false, false));
            Assert.Equal(3, dedup.NodeCount);
        }

        [Fact]
        public void StaleRedeliveredAliveIsDetectedOnlyAgainstAcceptedDataFromSameNode()
        {
            HlcDeduplicator dedup = new();

            // No data yet: an alive is never stale.
            Assert.False(dedup.IsStaleRedeliveredAlive(Ts("e1", 1)));

            // Finding 1: c:0:alive (ts 1), then d:0 (ts 2); a persistent reconnect redelivers c:0:alive.
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("e1", 2), false, false));
            Assert.True(dedup.IsStaleRedeliveredAlive(Ts("e1", 1)));
            Assert.True(dedup.IsStaleRedeliveredAlive(Ts("e1", 2)));

            // A fresh heartbeat after the latest entry keeps its count checked.
            Assert.False(dedup.IsStaleRedeliveredAlive(Ts("e1", 2, 1)));
            Assert.False(dedup.IsStaleRedeliveredAlive(Ts("e1", 3)));

            // A different node is never compared with e1's entries.
            Assert.False(dedup.IsStaleRedeliveredAlive(Ts("e2", 1)));

            // Checking an alive records nothing.
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("e1", 3), false, false));
        }

        [Fact]
        public void TakeoverReclaimedEntryBelowFirstTsIsNewBeforeLast()
        {
            HlcDeduplicator dedup = new();

            // Finding 4: E1 held req[0] (ts 1) unacknowledged and crashed; E2 receives req[1] (ts 2) first, then the reclaimed req[0].
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("inv", 2), true, false));
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("inv", 1), true, false));

            // Redeliveries of either are duplicates, against their own watermark.
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("inv", 1), true, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("inv", 2), true, false));

            // A later reclaimed entry still below firstTs is new; an earlier one is a redelivery.
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("inv", 1, 5), true, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("inv", 1, 3), true, false));
        }

        [Fact]
        public void TakeoverReclaimedEntryAfterLastIsAcknowledgedAndIgnored()
        {
            HlcDeduplicator dedup = new();

            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("inv", 2), true, false));

            // last closed the stream; the reclaimed pre-takeover entry is not a post-last violation.
            Assert.Equal(DataClassification.LatePreTakeoverAfterClose, dedup.ClassifyAndRecordData(Ts("inv", 1), true, true));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("inv", 1), true, true));

            // Genuinely new data after last is still reported as new, for the caller to reject.
            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("inv", 3), true, true));
        }

        [Fact]
        public void EntryBelowFirstTsOnNonTakeoverStreamIsDuplicate()
        {
            HlcDeduplicator dedup = new();

            Assert.Equal(DataClassification.NewEntry, dedup.ClassifyAndRecordData(Ts("inv", 2), false, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("inv", 1), false, false));
            Assert.Equal(DataClassification.Duplicate, dedup.ClassifyAndRecordData(Ts("inv", 1), false, true));
        }
    }
}
