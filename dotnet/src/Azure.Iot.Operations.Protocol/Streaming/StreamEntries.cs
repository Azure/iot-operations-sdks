// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Azure.Iot.Operations.Protocol.Models;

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
        public uint Index { get; internal init; }

        /// <summary>
        /// When the producer sent the entry; null if the entry carries no time. Set by the SDK.
        /// </summary>
        public HybridLogicalClock? Timestamp { get; internal init; }

        /// <summary>
        /// The payload's content type. Set by the SDK.
        /// </summary>
        public string? ContentType { get; internal init; }

        /// <summary>
        /// The payload's format. Set by the SDK.
        /// </summary>
        public MqttPayloadFormatIndicator PayloadFormatIndicator { get; internal init; }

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
