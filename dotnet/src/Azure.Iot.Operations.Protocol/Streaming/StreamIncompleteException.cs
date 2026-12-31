// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// A stream failed the completeness check because an entry was lost, or an executor received a message for an exchange it did not start.
    /// </summary>
    public class StreamIncompleteException : AkriMqttException
    {
        [SetsRequiredMembers]
        internal StreamIncompleteException(uint? expectedIndex, uint actualIndex, string message, bool isRemote)
            : base(message)
        {
            ExpectedIndex = expectedIndex;
            ActualIndex = actualIndex;
            Kind = AkriMqttErrorKind.StateInvalid;
            IsShallow = false;
            IsRemote = isRemote;
        }

        /// <summary>
        /// The index the consumer expected, or null when the peer reported the error or this executor did not start the exchange.
        /// </summary>
        public uint? ExpectedIndex { get; }

        /// <summary>
        /// The index of the message that failed the check. When the peer reported the error, the index of this side's message.
        /// </summary>
        public uint ActualIndex { get; }
    }
}
