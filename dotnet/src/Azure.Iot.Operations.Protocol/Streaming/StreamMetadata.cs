// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The metadata of a request stream, read from the message that began the exchange.
    /// </summary>
    public class RequestStreamMetadata
    {
        internal RequestStreamMetadata(MqttApplicationMessage message, Guid correlationId, string topicPattern)
        {
            CorrelationId = correlationId;
            InvokerClientId = StreamHeaderCodec.Property(message, AkriSystemProperties.SourceId);
            TopicTokens = MqttTopicProcessor.GetReplacementMap(topicPattern, message.Topic);
            Partition = StreamHeaderCodec.Property(message, StreamHeaderCodec.Partition);
        }

        /// <summary>
        /// The exchange's correlation ID.
        /// </summary>
        public Guid CorrelationId { get; }

        /// <summary>
        /// The invoker's MQTT client ID.
        /// </summary>
        public string? InvokerClientId { get; }

        /// <summary>
        /// The topic tokens of the request topic and their values.
        /// </summary>
        public Dictionary<string, string> TopicTokens { get; }

        /// <summary>
        /// The partition the request stream was published with.
        /// </summary>
        public string? Partition { get; }
    }
}
