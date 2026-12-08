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
            ContentType = message.ContentType;
            PayloadFormatIndicator = message.PayloadFormatIndicator;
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

        /// <summary>
        /// The content type of the request entries.
        /// </summary>
        public string? ContentType { get; }

        /// <summary>
        /// The payload format indicator of the request entries.
        /// </summary>
        public MqttPayloadFormatIndicator PayloadFormatIndicator { get; }
    }

    /// <summary>
    /// The metadata of a response stream, read from its first entry or its end.
    /// </summary>
    public class ResponseStreamMetadata
    {
        internal ResponseStreamMetadata(MqttApplicationMessage message)
        {
            ContentType = message.ContentType;
            PayloadFormatIndicator = message.PayloadFormatIndicator;
        }

        /// <summary>
        /// The content type of the response entries; null for an empty response stream.
        /// </summary>
        public string? ContentType { get; }

        /// <summary>
        /// The payload format indicator of the response entries.
        /// </summary>
        public MqttPayloadFormatIndicator PayloadFormatIndicator { get; }
    }
}
