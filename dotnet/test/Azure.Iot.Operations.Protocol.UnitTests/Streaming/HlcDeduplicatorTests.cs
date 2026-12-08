// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Streaming;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class HlcDeduplicatorTests
    {
        private static readonly DateTime Base = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Entries are index@<node><counter>; all timestamps share one millisecond, so the counter orders them.
        [Theory]
        [InlineData(false, "0@A1 1@A2 1@A2 0@A1 2@A3", "New New Duplicate Duplicate New")]
        [InlineData(false, "0@A5 0@B1 1@B2 1@A6", "New New New New")]
        [InlineData(false, "1@A2 0@A1", "New Duplicate")]
        [InlineData(true, "0@A1 2@A3 1@A2", "New New Duplicate")]
        [InlineData(true, "1@A2 0@A1 0@A1 2@A3 1@A2", "New Reclaimed Duplicate New Duplicate")]
        [InlineData(true, "3@A4 0@A1 1@A2 0@A1", "New Reclaimed Reclaimed Duplicate")]
        [InlineData(true, "3@A4 1@A2 0@A1", "New Reclaimed Duplicate")]
        public void ClassifiesEntries(bool reclaimsAfterTakeover, string entries, string verdicts)
        {
            HlcDeduplicator deduplicator = new(reclaimsAfterTakeover);

            IEnumerable<string> actual = entries.Split(' ').Select(e => e.Split('@')).Select(e => deduplicator.Classify(uint.Parse(e[0]), Clock(e[1])).ToString());

            Assert.Equal(verdicts.Split(' '), actual);
        }

        [Theory]
        [InlineData("A2", false)]
        [InlineData("A3", false)]
        [InlineData("A4", true)]
        [InlineData("B1", true)]
        public void IsNewerThanDataComparesWithTheProducersLatestEntry(string clock, bool newer)
        {
            HlcDeduplicator deduplicator = new(reclaimsAfterTakeover: false);
            deduplicator.Classify(0, Clock("A1"));
            deduplicator.Classify(1, Clock("A3"));

            Assert.Equal(newer, deduplicator.IsNewerThanData(Clock(clock)));
        }

        internal static HybridLogicalClock Clock(string nodeAndCounter)
        {
            return new HybridLogicalClock(Base, int.Parse(nodeAndCounter[1..]), nodeAndCounter[..1]);
        }
    }
}
