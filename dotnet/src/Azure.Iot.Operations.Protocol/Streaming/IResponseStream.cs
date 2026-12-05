// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The invoker's consumed response stream: its entries, plus its stream metadata, which can be awaited because the
    /// invoker returns before the first response arrives.
    /// </summary>
    /// <typeparam name="T">The type of the entries in the response stream.</typeparam>
    [SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "The name is defined by ADR 25; this is a sequence of entries, not a System.IO.Stream.")]
    public interface IResponseStream<T>
        where T : class
    {
        /// <summary>
        /// The entries of the response stream, in the order received. The sequence ends normally on the response stream's
        /// <c>last</c>, and ends with the exchange's error on any other terminal outcome, after the entries that arrived before it.
        /// </summary>
        /// <remarks>
        /// Enumerate it once: every enumeration takes entries from the same buffer, so two enumerations split the entries
        /// between them.
        /// </remarks>
        IAsyncEnumerable<T> Entries { get; }

        /// <summary>
        /// Resolves on the first response data entry or <c>last</c> (with no content type for an empty response stream);
        /// faults if the exchange ends before either arrives.
        /// </summary>
        Task<ResponseStreamMetadata> StreamMetadata { get; }
    }
}
