// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// A stream failed the strict completeness check: an entry was lost, or a different producer took over.
    /// </summary>
    public class StreamIncompleteException : AkriMqttException
    {
        [SetsRequiredMembers]
        internal StreamIncompleteException(uint? expectedIndex, uint actualIndex, bool producerChanged, string message, bool isRemote)
            : base(message)
        {
            ExpectedIndex = expectedIndex;
            ActualIndex = actualIndex;
            ProducerChanged = producerChanged;
            Kind = AkriMqttErrorKind.StateInvalid;
            IsShallow = false;
            IsRemote = isRemote;
        }

        /// <summary>
        /// The index the consumer expected, or null when the peer reported the error.
        /// </summary>
        public uint? ExpectedIndex { get; }

        /// <summary>
        /// The index of the message that failed the check. When the peer reported the error, the index of this side's message.
        /// </summary>
        public uint ActualIndex { get; }

        /// <summary>
        /// True when the message came from a different producer than the stream's earlier messages.
        /// </summary>
        public bool ProducerChanged { get; }
    }
}
