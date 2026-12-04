// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// The outcome of classifying a received data entry against a stream's HLC watermarks.
    /// </summary>
    internal enum DataClassification
    {
        /// <summary>A QoS 1 redelivery of an entry already received; dropped before any other rule.</summary>
        Duplicate,

        /// <summary>A reclaimed pre-takeover entry that arrived after the stream's <c>last</c>: acknowledged and ignored (TLA+ Fix 4).</summary>
        LatePreTakeoverAfterClose,

        NewEntry,
    }

    /// <summary>
    /// Per-stream de-duplication of received entries by HLC timestamp (ADR 25 "Producing and consuming"). Timestamps are only
    /// compared with those of the same node ID, and per node ID only constant-size watermarks are kept. Not thread-safe: it is
    /// used under its exchange's lock.
    /// </summary>
    internal sealed class HlcDeduplicator
    {
        private readonly Dictionary<string, Watermark> _watermarks = new(StringComparer.Ordinal);

        /// <summary>
        /// Classifies a received data entry and records its timestamp unless it is a duplicate.
        /// </summary>
        /// <param name="ts">The entry's HLC timestamp (<c>__ts</c>).</param>
        /// <param name="isTakeoverStream">True if this consumer took over the stream (its first received entry had an index above 0).</param>
        /// <param name="streamAlreadyClosed">True if the stream has already been closed by a <c>last</c>.</param>
        public DataClassification ClassifyAndRecordData(HybridLogicalClock ts, bool isTakeoverStream, bool streamAlreadyClosed)
        {
            if (!_watermarks.TryGetValue(ts.NodeId, out Watermark? watermark))
            {
                _watermarks[ts.NodeId] = new Watermark(ts);
                return DataClassification.NewEntry;
            }

            if (ts.CompareTo(watermark.Latest) > 0)
            {
                watermark.Latest = ts;
                return DataClassification.NewEntry;
            }

            // A producer's entries arrive on one session in timestamp order, so an entry no later than the latest is a redelivery.
            // The exception is a takeover, where an entry the crashed consumer held unacknowledged can be reclaimed after later
            // entries, with a timestamp below the first one received here; those are checked against their own high-water mark.
            if (!isTakeoverStream || ts.CompareTo(watermark.First) >= 0
                || (watermark.LatestReclaimed != null && ts.CompareTo(watermark.LatestReclaimed) <= 0))
            {
                return DataClassification.Duplicate;
            }

            watermark.LatestReclaimed = ts;
            return streamAlreadyClosed ? DataClassification.LatePreTakeoverAfterClose : DataClassification.NewEntry;
        }

        /// <summary>
        /// True if an <c>alive</c> is no later than a data entry already accepted from its producer: a QoS 1 redelivery from before
        /// that entry, whose stale count strict completeness ignores (TLA+ Fix 1).
        /// </summary>
        public bool IsStaleRedeliveredAlive(HybridLogicalClock aliveTs) =>
            _watermarks.TryGetValue(aliveTs.NodeId, out Watermark? watermark) && aliveTs.CompareTo(watermark.Latest) <= 0;

        private sealed class Watermark(HybridLogicalClock first)
        {
            public HybridLogicalClock First { get; } = first;

            public HybridLogicalClock Latest { get; set; } = first;

            public HybridLogicalClock? LatestReclaimed { get; set; }
        }
    }
}