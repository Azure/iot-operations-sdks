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
        /// Cancels the exchange: stops producing, sends a <c>Canceled</c> status, and completes once the exchange has ended, whatever
        /// the outcome. Calling it again re-issues the cancellation, for example when the peer's answer seems lost. Does nothing once
        /// the exchange has ended.
        /// </summary>
        /// <param name="userProperties">The reason for the cancellation, sent on the <c>Canceled</c> status and its re-issues. Names starting with <c>__</c> or <c>$</c> are reserved.</param>
        /// <param name="cancellationToken">Stops waiting for the exchange to end; the cancellation itself goes on.</param>
        Task CancelAsync(Dictionary<string, string>? userProperties = null, CancellationToken cancellationToken = default);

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

        /// <summary>
        /// Executor only: what keeps this exchange's heartbeats going when the invoker enabled liveness; it overrides the executor's
        /// default. An invoker always sends them automatically, and setting it there throws.
        /// </summary>
        LivenessMode LivenessMode { get; set; }

        /// <summary>
        /// In <see cref="LivenessMode.ReportedProgress"/> mode, records that the work is progressing. The SDK sends at most one
        /// heartbeat per liveness interval for it, at once if the interval has already passed since the last message this side sent.
        /// Cheap to call often; call it at least once per liveness interval.
        /// </summary>
        void ReportProgress();
    }

    /// <summary>
    /// What keeps a side's heartbeats going.
    /// </summary>
    public enum LivenessMode
    {
        /// <summary>
        /// The SDK sends a heartbeat whenever this side has sent nothing for the liveness interval.
        /// </summary>
        Automatic,

        /// <summary>
        /// Executor only: the SDK sends a heartbeat only once the liveness interval has passed and the application has reported
        /// progress since this side's last message, so a hung handler stops them.
        /// </summary>
        ReportedProgress,
    }
}
