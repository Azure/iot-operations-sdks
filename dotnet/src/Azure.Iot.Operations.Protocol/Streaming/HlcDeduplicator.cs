// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    internal enum DedupVerdict
    {
        New,
        Duplicate,

        // An entry from before an executor takeover that the crashed executor held unacknowledged (TLA+ fix 4).
        Reclaimed,
    }

    // Per-producer HLC watermarks of one consumed stream. Callers serialize access.
    internal sealed class HlcDeduplicator(bool reclaimsAfterTakeover)
    {
        private readonly Dictionary<string, Watermark> _producers = new(StringComparer.Ordinal);
        private bool? _takeover;

        // Classifies a data entry and records it unless it is a duplicate.
        internal DedupVerdict Classify(uint index, HybridLogicalClock timestamp)
        {
            _takeover ??= reclaimsAfterTakeover && index > 0;
            if (!_producers.TryGetValue(timestamp.NodeId, out Watermark? watermark))
            {
                _producers[timestamp.NodeId] = new Watermark(timestamp);
                return DedupVerdict.New;
            }

            // A takeover executor may receive entries the crashed executor held, after later ones and below the first it saw.
            if (_takeover.Value && timestamp.CompareTo(watermark.First) < 0)
            {
                if (watermark.Reclaimed != null && timestamp.CompareTo(watermark.Reclaimed) <= 0)
                {
                    return DedupVerdict.Duplicate;
                }

                watermark.Reclaimed = timestamp;
                return DedupVerdict.Reclaimed;
            }

            if (timestamp.CompareTo(watermark.Latest) <= 0)
            {
                return DedupVerdict.Duplicate;
            }

            watermark.Latest = timestamp;
            return DedupVerdict.New;
        }

        // True when the timestamp is later than every data entry received from its producer (TLA+ fix 1).
        internal bool IsNewerThanData(HybridLogicalClock timestamp)
        {
            return !_producers.TryGetValue(timestamp.NodeId, out Watermark? watermark) || timestamp.CompareTo(watermark.Latest) > 0;
        }

        private sealed class Watermark(HybridLogicalClock first)
        {
            public HybridLogicalClock First { get; } = first;

            public HybridLogicalClock Latest { get; set; } = first;

            public HybridLogicalClock? Reclaimed { get; set; }
        }
    }
}
