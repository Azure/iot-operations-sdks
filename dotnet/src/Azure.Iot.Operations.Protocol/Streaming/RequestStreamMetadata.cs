// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// Metadata for a request stream as a whole, derived by the SDK from the topic and MQTT properties of the request-direction
    /// messages. Application-defined properties are message metadata (<see cref="StreamMessageMetadata.UserData"/>).
    /// </summary>
    public class RequestStreamMetadata
    {
        /// <summary>
        /// The correlationId for tracking this streaming request
        /// </summary>
        public Guid CorrelationId { get; set; } = Guid.NewGuid();

        /// <summary>
        /// The Id of the client that invoked this streaming request
        /// </summary>
        public string? InvokerClientId { get; internal set; }

        /// <summary>
        /// The MQTT topic tokens used in this streaming request.
        /// </summary>
        public Dictionary<string, string> TopicTokens { get; internal set; } = new();

        /// <summary>
        /// The partition associated with this streaming request.
        /// </summary>
        public string? Partition { get; internal set; }

        /// <summary>
        /// The content type of all messages sent in this request stream.
        /// </summary>
        public string? ContentType { get; internal set; }

        /// <summary>
        /// The payload format indicator for all messages sent in this request stream.
        /// </summary>
        public MqttPayloadFormatIndicator PayloadFormatIndicator { get; internal set; }
    }
}