// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// What stays the same for a whole exchange.
    /// </summary>
    public class ExchangeMetadata
    {
        internal ExchangeMetadata(Guid correlationId, string? invokerClientId, Dictionary<string, string> topicTokens, string? partition)
        {
            CorrelationId = correlationId;
            InvokerClientId = invokerClientId;
            TopicTokens = topicTokens;
            Partition = partition;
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
        /// The partition of the exchange's requests.
        /// </summary>
        public string? Partition { get; }
    }
}
