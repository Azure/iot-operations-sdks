// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The metadata of one stream entry.
    /// </summary>
    public class StreamMessageMetadata
    {
        /// <summary>
        /// The entry's position in its stream. Set by the SDK.
        /// </summary>
        public uint Index { get; init; }

        /// <summary>
        /// When the producer sent the entry; its node ID identifies the producer. Set by the SDK; always present on a received entry.
        /// </summary>
        public HybridLogicalClock? Timestamp { get; init; }

        /// <summary>
        /// Application user properties sent with the entry. Names starting with <c>__</c> or <c>$</c> are reserved.
        /// </summary>
        public Dictionary<string, string> UserData { get; init; } = new();
    }

    /// <summary>
    /// A request stream entry.
    /// </summary>
    /// <param name="payload">The request.</param>
    /// <param name="metadata">The entry's user properties; the SDK sets its index and timestamp.</param>
    public class StreamingExtendedRequest<TReq>(TReq payload, StreamMessageMetadata? metadata = null) : IStreamEntry<TReq>
        where TReq : class
    {
        /// <summary>
        /// The request.
        /// </summary>
        public TReq Payload { get; set; } = payload;

        /// <summary>
        /// The entry's metadata.
        /// </summary>
        public StreamMessageMetadata Metadata { get; set; } = metadata ?? new();

        /// <summary>
        /// The message expiry to send the entry with: by default the exchange's remaining timeout, and never more, rounded up to
        /// whole seconds.
        /// </summary>
        public TimeSpan? MessageExpiry { get; set; }
    }

    /// <summary>
    /// A response stream entry.
    /// </summary>
    /// <param name="payload">The response.</param>
    /// <param name="metadata">The entry's user properties; the SDK sets its index and timestamp.</param>
    public class StreamingExtendedResponse<TResp>(TResp payload, StreamMessageMetadata? metadata = null) : IStreamEntry<TResp>
        where TResp : class
    {
        /// <summary>
        /// The response.
        /// </summary>
        public TResp Payload { get; set; } = payload;

        /// <summary>
        /// The entry's metadata.
        /// </summary>
        public StreamMessageMetadata Metadata { get; set; } = metadata ?? new();

        /// <summary>
        /// The message expiry to send the entry with: by default the exchange's remaining timeout, and never more, rounded up to
        /// whole seconds.
        /// </summary>
        public TimeSpan? MessageExpiry { get; set; }
    }

    /// <summary>
    /// A request entry received by a streaming command executor.
    /// </summary>
    public class ReceivedStreamingExtendedRequest<TReq> : StreamingExtendedRequest<TReq>
        where TReq : class
    {
        private readonly Func<CancellationToken, Task>? _acknowledge;

        internal ReceivedStreamingExtendedRequest(TReq payload, StreamMessageMetadata metadata, Func<CancellationToken, Task>? acknowledge)
            : base(payload, metadata)
        {
            _acknowledge = acknowledge;
        }

        /// <summary>
        /// Signals that the handler is done with this entry, when <c>AutomaticallyAcknowledgeRequests</c> is false: its MQTT
        /// acknowledgement waits until then, so the broker redelivers it if the executor crashes first. Acknowledge each entry as
        /// soon as it is processed, since a held acknowledgement also holds back those of every later message on the client. The SDK
        /// acknowledges any entry still held when the exchange ends. Does nothing for an entry already acknowledged.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public Task AcknowledgeAsync(CancellationToken cancellationToken = default) => _acknowledge?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }

    // A produced entry as the exchange reads it.
    internal interface IStreamEntry<out T>
    {
        T Payload { get; }

        StreamMessageMetadata Metadata { get; }

        TimeSpan? MessageExpiry { get; }
    }
}
