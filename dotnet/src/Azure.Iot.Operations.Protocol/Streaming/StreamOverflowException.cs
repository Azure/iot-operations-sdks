// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The consumer's stream buffer was full when another entry arrived, so the exchange ended with <c>Overflow</c>.
    /// </summary>
    public class StreamOverflowException : AkriMqttException
    {
        [SetsRequiredMembers]
        internal StreamOverflowException(uint index, string message, bool isRemote)
            : base(message)
        {
            Index = index;
            Kind = AkriMqttErrorKind.StateInvalid;
            IsShallow = false;
            IsRemote = isRemote;
        }

        /// <summary>
        /// The index of the entry that did not fit.
        /// </summary>
        public uint Index { get; }
    }
}
