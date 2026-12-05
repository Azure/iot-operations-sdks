// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// No streaming executor can take the exchange (ADR 25): either the broker answered the invoker's message with
    /// <c>no matching subscribers</c>, because no executor is subscribed to the command topic, and nothing is sent to the
    /// peer; or the executor answered <c>Busy</c> (<c>503</c>) because it already runs as many exchanges as it allows, in
    /// which case <see cref="AkriMqttException.IsRemote"/> is true. The exchange ends either way.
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
