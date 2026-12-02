// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// Metadata for a specific message within a request or response stream
    /// </summary>
    public class StreamMessageMetadata
    {
        private HybridLogicalClock? _timestamp;
        private uint _index;

        /// <summary>
        /// The HLC timestamp the producer attached to this message when sending it.
        /// </summary>
        /// <remarks>
        /// Part of the de-duplication key; its node ID identifies the producer. Set by the SDK when sending; always present on
        /// a received entry.
        /// </remarks>
        public HybridLogicalClock? Timestamp
        {
            get => _timestamp;
            init => _timestamp = value;
        }

        /// <summary>
        /// User properties associated with this particular message
        /// </summary>
        public Dictionary<string, string> UserData { get; init; } = new();

        /// <summary>
        /// The index of this message within the stream as a whole
        /// </summary>
        /// <remarks>This value is automatically assigned when sending messages in a request/response stream and cannot be overriden.</remarks>
        public uint Index
        {
            get => _index;
            init => _index = value;
        }

        internal void SetTimestamp(HybridLogicalClock? timestamp)
        {
            _timestamp = timestamp;
        }

        internal void SetIndex(uint index)
        {
            _index = index;
        }
    }
}