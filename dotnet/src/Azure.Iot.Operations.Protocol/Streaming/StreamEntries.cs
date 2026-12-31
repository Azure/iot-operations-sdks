// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The metadata of one stream entry.
    /// </summary>
    public class StreamMessageMetadata
    {
        /// <summary>
        /// The entry's position in its stream. Set by the SDK.
        /// </summary>
        public uint Index { get; init; }

        /// <summary>
        /// When the producer sent the entry; its node ID identifies the producer. Set by the SDK; always present on a received entry.
        /// </summary>
        public HybridLogicalClock? Timestamp { get; init; }

        /// <summary>
        /// Application user properties sent with the entry. Names starting with <c>__</c> or <c>$</c> are reserved.
        /// </summary>
        public Dictionary<string, string> UserData { get; init; } = new();
    }

    /// <summary>
    /// One entry of a request or response stream.
    /// </summary>
    /// <param name="payload">The payload.</param>
    /// <param name="metadata">The entry's user properties; the SDK sets everything else.</param>
    public class StreamEntry<T>(T payload, StreamMessageMetadata? metadata = null)
        where T : class
    {
        /// <summary>
        /// The payload.
        /// </summary>
        public T Payload { get; set; } = payload;

        /// <summary>
        /// The entry's metadata.
        /// </summary>
        public StreamMessageMetadata Metadata { get; set; } = metadata ?? new();

        /// <summary>
        /// The message expiry to send the entry with: by default the exchange's remaining timeout, and never more, rounded up to
        /// whole seconds.
        /// </summary>
        public TimeSpan? MessageExpiry { get; set; }
    }
}
