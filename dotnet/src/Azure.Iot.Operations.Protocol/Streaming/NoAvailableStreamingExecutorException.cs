// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The broker answered a streaming invoker's message with <c>no matching subscribers</c>: no executor is subscribed
    /// to the command topic (ADR 25, disconnection and recovery). The exchange ends and nothing is sent to the peer.
    /// </summary>
    /// <remarks>
    /// The error's <see cref="AkriMqttException.Kind"/> is <see cref="AkriMqttErrorKind.MqttError"/>.
    /// </remarks>
    public class NoAvailableStreamingExecutorException : AkriMqttException
    {
        [SetsRequiredMembers]
        public NoAvailableStreamingExecutorException(string? message = null)
            : base(message ?? "No streaming executor is subscribed to the command topic.")
        {
            Kind = AkriMqttErrorKind.MqttError;
            IsShallow = false;
            IsRemote = false;
        }
    }
}
