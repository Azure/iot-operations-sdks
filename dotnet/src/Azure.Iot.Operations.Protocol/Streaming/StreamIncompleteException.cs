// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// A stream failed the consumer's strict completeness check (ADR 25, strict completeness): an entry was lost or the
    /// producer changed mid-stream. The consumer ends the exchange with an <c>Incomplete</c> status (<c>__stat</c> 412);
    /// its application receives this error after the entries that passed the check, and the producer's application
    /// receives it with <see cref="AkriMqttException.IsRemote"/> set.
    /// </summary>
    /// <remarks>
    /// The error's <see cref="AkriMqttException.Kind"/> is <see cref="AkriMqttErrorKind.StateInvalid"/>.
    /// </remarks>
    public class StreamIncompleteException : AkriMqttException
    {
        [SetsRequiredMembers]
        public StreamIncompleteException(string message)
            : base(message)
        {
            Kind = AkriMqttErrorKind.StateInvalid;
            IsShallow = false;
            IsRemote = false;
        }

        /// <summary>
        /// The index the consumer expected, or <c>null</c> when it is not known (for example when the error was reported
        /// by the peer, or when the check failed only because the producer changed).
        /// </summary>
        public uint? ExpectedIndex { get; init; }

        /// <summary>
        /// The index of the message that failed the check. When the error was reported by the peer, this is the index of
        /// this side's message that failed the peer's check.
        /// </summary>
        public uint ActualIndex { get; init; }

        /// <summary><c>true</c> when the check failed because a different or restarted producer took over the stream.</summary>
        public bool ProducerChanged { get; init; }
    }
}
