// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;

namespace Azure.Iot.Operations.Protocol
{
    /// <summary>
    /// An MQTT client that reports when its MQTT session is lost.
    /// </summary>
    public interface IMqttSessionMonitor
    {
        /// <summary>
        /// Raised when this client's MQTT session has ended and will not be resumed. The subscriptions and in-flight messages of
        /// that session are gone.
        /// </summary>
        event Func<MqttClientDisconnectedEventArgs, Task>? SessionLostAsync;
    }
}
