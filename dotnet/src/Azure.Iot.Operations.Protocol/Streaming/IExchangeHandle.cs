// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The response stream an invoker consumes.
    /// </summary>
#pragma warning disable CA1711 // Identifiers should not have incorrect suffix. Reason: the name is fixed by ADR 25.
    public interface IResponseStream<T>
#pragma warning restore CA1711
        where T : class
    {
        /// <summary>
        /// The response entries, in the order they arrived. Enumerate it once. It ends when the executor ends its stream, or with the
        /// error that ended the exchange, after the entries that arrived before it.
        /// </summary>
        IAsyncEnumerable<T> Entries { get; }

        /// <summary>
        /// Resolves on the first response entry or the end of the response stream (no content type for an empty stream); faults if
        /// the exchange ends before either.
        /// </summary>
        Task<ResponseStreamMetadata> StreamMetadata { get; }
    }

    /// <summary>
    /// One streaming exchange: its completion, cancellation and timeout.
    /// </summary>
    public interface IExchangeHandle
    {
        /// <summary>
        /// Completes when both streams have ended gracefully; canceled on cancellation; faults with the reported error on any other
        /// outcome.
        /// </summary>
        Task Completion { get; }

        /// <summary>
        /// Canceled when the exchange ends other than gracefully, so a producer can stop its work.
        /// </summary>
        CancellationToken CancellationToken { get; }

        /// <summary>
        /// True when the exchange ended by cancellation.
        /// </summary>
        bool IsCanceled { get; }

        /// <summary>
        /// True when the exchange ended by its exchange timeout or a liveness timeout, on either side.
        /// </summary>
        bool HasTimedOut { get; }

        /// <summary>
        /// The reason the peer gave when it canceled the exchange; null if it gave none or did not cancel.
        /// </summary>
        Dictionary<string, string>? GetCancellationRequestUserProperties();
    }
}
