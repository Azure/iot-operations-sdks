// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using Azure.Iot.Operations.Protocol.Events;

namespace Azure.Iot.Operations.Protocol
{
    /// <summary>
    /// Reports the loss of an MQTT session, so that components built on <see cref="IMqttPubSubClient"/> can observe it
    /// without depending on a specific session client implementation.
    /// </summary>
    /// <remarks>
    /// A session is lost when the client reconnects but the broker no longer holds its session state, when the session
    /// client gives up on recovering the connection, or when the session is explicitly closed (for example by calling
    /// <c>DisconnectAsync</c> on the session client). Any state that depended on the session
    /// (for example in-flight streaming exchanges) cannot resume after this event fires. The event fires at most once per
    /// connected session.
    /// </remarks>
    public interface IMqttSessionMonitor
    {
        /// <summary>
        /// Raised when the MQTT session is lost or explicitly closed.
        /// </summary>
        /// <remarks>
        /// Implementations should notify every subscriber, even if another subscriber throws or returns a faulted task.
        /// </remarks>
        event Func<MqttClientDisconnectedEventArgs, Task>? SessionLostAsync;
    }
}
