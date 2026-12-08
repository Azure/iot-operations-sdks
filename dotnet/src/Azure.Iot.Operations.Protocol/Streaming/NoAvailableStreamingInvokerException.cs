// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The invoker is no longer subscribed to its response topic, so the executor ended the exchange.
    /// </summary>
    public class NoAvailableStreamingInvokerException : AkriMqttException
    {
        [SetsRequiredMembers]
        internal NoAvailableStreamingInvokerException(string message)
            : base(message)
        {
            Kind = AkriMqttErrorKind.MqttError;
            IsShallow = false;
            IsRemote = false;
        }
    }
}
