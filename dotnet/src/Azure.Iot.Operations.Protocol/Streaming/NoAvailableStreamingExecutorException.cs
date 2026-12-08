// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// No streaming command executor took the exchange: none was subscribed to the command topic, or, when
    /// <see cref="AkriMqttException.IsRemote"/> is set, the executor already ran as many exchanges as it allows (<c>Busy</c>).
    /// </summary>
    /// <remarks>
    /// An executor that is busy keeps receiving this invoker's exchanges while its shared-subscription group is unchanged, so back
    /// off before retrying.
    /// </remarks>
    public class NoAvailableStreamingExecutorException : AkriMqttException
    {
        [SetsRequiredMembers]
        internal NoAvailableStreamingExecutorException(string message, bool isRemote)
            : base(message)
        {
            Kind = AkriMqttErrorKind.MqttError;
            IsShallow = false;
            IsRemote = isRemote;
        }
    }
}
