// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The broker answered a streaming executor's message with <c>no matching subscribers</c>: the invoker is no longer
    /// subscribed to its response topic (ADR 25, disconnection and recovery). The exchange ends and nothing is sent to
    /// the peer.
    /// </summary>
    /// <remarks>
    /// The error's <see cref="AkriMqttException.Kind"/> is <see cref="AkriMqttErrorKind.MqttError"/>.
    /// </remarks>
    public class NoAvailableStreamingInvokerException : AkriMqttException
    {
        [SetsRequiredMembers]
        public NoAvailableStreamingInvokerException(string? message = null)
            : base(message ?? "The streaming invoker is no longer subscribed to its response topic.")
        {
            Kind = AkriMqttErrorKind.MqttError;
            IsShallow = false;
            IsRemote = false;
        }
    }
}
