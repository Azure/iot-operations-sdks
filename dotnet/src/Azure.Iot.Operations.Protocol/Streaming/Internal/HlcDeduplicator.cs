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
        /// <summary>
        /// A QoS 1 redelivery of an entry already received. It is dropped before any sequencing or completeness check.
        /// </summary>
        Duplicate,

        /// <summary>
        /// A reclaimed pre-takeover entry (<c>ts &lt; FirstTs</c>) that arrived after the stream's <c>last</c> on a takeover
        /// executor. It is acknowledged and ignored rather than treated as new data after <c>last</c> (TLA+ Fix 4).
        /// </summary>
        LatePreTakeoverAfterClose,

        /// <summary>
        /// A new entry to process.
        /// </summary>
        NewEntry,
    }

    /// <summary>
    /// Per-stream de-duplication of received entries by HLC timestamp (ADR 25 "Producing and consuming").
    /// </summary>
    /// <remarks>
    /// <para>
    /// Timestamps are compared only with timestamps of the same node ID (ordinal comparison), by millisecond timestamp and then
    /// counter; timestamps with different node IDs are never compared. No clock is ever updated from a received timestamp, so clock
    /// drift between nodes never faults a stream.
    /// </para>
    /// <para>
    /// Per node ID, only constant-size watermarks are kept: the first and latest timestamps received and, on a takeover stream, the
    /// latest reclaimed pre-takeover timestamp (<c>ts &lt; FirstTs</c>). An instance lives with the exchange's state, tombstone
    /// included, so a late redelivery is never treated as new.
    /// </para>
    /// </remarks>
    internal sealed class HlcDeduplicator
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, Watermark> _watermarks = new(StringComparer.Ordinal);

        /// <summary>
        /// The number of distinct node IDs this stream has recorded data entries from.
        /// </summary>
        public int NodeCount
        {
            get
            {
                lock (_lock)
                {
                    return _watermarks.Count;
                }
            }
        }

        /// <summary>
        /// Classifies a received data entry and records its timestamp unless it is a duplicate.
        /// </summary>
        /// <param name="ts">The entry's HLC timestamp (<c>__ts</c>).</param>
        /// <param name="isTakeoverStream">True if this consumer took over the stream (its first received entry had an index above 0).</param>
        /// <param name="streamAlreadyClosed">True if the stream has already been closed by a <c>last</c>.</param>
        /// <returns>The classification of the entry.</returns>
        public DataClassification ClassifyAndRecordData(HybridLogicalClock ts, bool isTakeoverStream, bool streamAlreadyClosed)
        {
            ArgumentNullException.ThrowIfNull(ts);

            (DateTime Timestamp, int Counter) value = (ts.Timestamp, ts.Counter);

            lock (_lock)
            {
                if (!_watermarks.TryGetValue(ts.NodeId, out Watermark watermark))
                {
                    _watermarks[ts.NodeId] = new Watermark(value, value, false, default);
                    return DataClassification.NewEntry;
                }

                if (Compare(value, watermark.LatestTs) > 0)
                {
                    _watermarks[ts.NodeId] = watermark with { LatestTs = value };
                    return DataClassification.NewEntry;
                }

                // A producer's entries arrive on one session in timestamp order, so an entry no later than the latest is a redelivery.
                // The exception is a takeover, where an entry the crashed consumer held unacknowledged can be reclaimed after later
                // entries, with a timestamp below the first one received here; those are checked against their own high-water mark.
                if (!isTakeoverStream || Compare(value, watermark.FirstTs) >= 0)
                {
                    return DataClassification.Duplicate;
                }

                if (watermark.HasReclaimedTs && Compare(value, watermark.ReclaimedLatestTs) <= 0)
                {
                    return DataClassification.Duplicate;
                }

                _watermarks[ts.NodeId] = watermark with { HasReclaimedTs = true, ReclaimedLatestTs = value };

                return streamAlreadyClosed ? DataClassification.LatePreTakeoverAfterClose : DataClassification.NewEntry;
            }
        }

        /// <summary>
        /// Determines whether an <c>alive</c> is a QoS 1 redelivery from before a data entry already accepted from the same producer,
        /// so strict completeness ignores its stale count (TLA+ Fix 1).
        /// </summary>
        /// <param name="aliveTs">The <c>alive</c> message's HLC timestamp.</param>
        /// <returns>
        /// True if a data entry with the same node ID has been recorded and <paramref name="aliveTs"/> is no later than the latest one.
        /// </returns>
        public bool IsStaleRedeliveredAlive(HybridLogicalClock aliveTs)
        {
            ArgumentNullException.ThrowIfNull(aliveTs);

            lock (_lock)
            {
                return _watermarks.TryGetValue(aliveTs.NodeId, out Watermark watermark)
                    && Compare((aliveTs.Timestamp, aliveTs.Counter), watermark.LatestTs) <= 0;
            }
        }

        private static int Compare((DateTime Timestamp, int Counter) left, (DateTime Timestamp, int Counter) right)
        {
            int byTimestamp = left.Timestamp.CompareTo(right.Timestamp);
            return byTimestamp != 0 ? byTimestamp : left.Counter.CompareTo(right.Counter);
        }

        private readonly record struct Watermark(
            (DateTime Timestamp, int Counter) FirstTs,
            (DateTime Timestamp, int Counter) LatestTs,
            bool HasReclaimedTs,
            (DateTime Timestamp, int Counter) ReclaimedLatestTs);
    }
}
