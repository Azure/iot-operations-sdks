// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The payload and metadata associated with a single request in a request stream.
    /// </summary>
    /// <typeparam name="TReq">The type of the payload of the request</typeparam>
    public class ReceivedStreamingExtendedRequest<TReq> : StreamingExtendedRequest<TReq>
        where TReq : class
    {
        private readonly Func<CancellationToken, Task> _acknowledgeAsync;

        internal ReceivedStreamingExtendedRequest(TReq request, StreamMessageMetadata metadata, Func<CancellationToken, Task> acknowledgeAsync)
            : base(request, metadata)
        {
            ArgumentNullException.ThrowIfNull(acknowledgeAsync);
            _acknowledgeAsync = acknowledgeAsync;
        }

        internal ReceivedStreamingExtendedRequest(TReq request, StreamMessageMetadata metadata, Task acknowledgementTask)
            : this(request, metadata, _ => acknowledgementTask)
        {
        }

        /// <summary>
        /// Signals that this stream entry is done; the SDK maps it to the underlying transport acknowledgement.
        /// </summary>
        /// <remarks>
        /// Only needed when the executor's automatic acknowledgement of requests is off. Acknowledge each entry as soon as it has
        /// been processed: an unacknowledged entry holds back the acknowledgement of every later message on the MQTT client.
        /// </remarks>
        /// <param name="cancellationToken">Cancellation token.</param>
        public Task AcknowledgeAsync(CancellationToken cancellationToken = default)
        {
            return _acknowledgeAsync(cancellationToken);
        }
    }
}