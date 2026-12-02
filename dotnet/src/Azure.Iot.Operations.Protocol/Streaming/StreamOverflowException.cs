// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// A consumer's stream buffer was full when another entry arrived (ADR 25, flow control). The consumer ends the
    /// exchange with an <c>Overflow</c> status (<c>__stat</c> 429); its application receives this error after the buffered
    /// entries, and the producer's application receives it with <see cref="AkriMqttException.IsRemote"/> set.
    /// </summary>
    /// <remarks>
    /// The error's <see cref="AkriMqttException.Kind"/> is <see cref="AkriMqttErrorKind.StateInvalid"/>.
    /// </remarks>
    public class StreamOverflowException : AkriMqttException
    {
        [SetsRequiredMembers]
        public StreamOverflowException(uint index, string? message = null)
            : base(message ?? $"The stream buffer was full when entry {index} arrived.")
        {
            Index = index;
            Kind = AkriMqttErrorKind.StateInvalid;
            IsShallow = false;
            IsRemote = false;
        }

        /// <summary>The index of the entry that did not fit in the consumer's buffer.</summary>
        public uint Index { get; }
    }
}
