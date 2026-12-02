// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The per-exchange handle of a streaming RPC invocation: completion, cancellation, timeout, and liveness.
    /// </summary>
    /// <remarks>
    /// Completion, cancellation, and timeout are exchange-scoped — one per invocation, covering both the request and the
    /// response stream — rather than per stream.
    /// </remarks>
    public interface IExchangeHandle
    {
        /// <summary>
        /// Completes when the exchange finishes gracefully (both streams closed with <c>last</c>); is canceled when the exchange
        /// is canceled; and faults with the reported error on any other terminal outcome.
        /// </summary>
        Task Completion { get; }

        /// <summary>
        /// Cancels the exchange — both streams together — by sending a <c>Canceled</c> status to the peer.
        /// </summary>
        /// <param name="userProperties">
        /// The reason for the cancellation, sent on the initiating <c>Canceled</c> and its re-issues. Names starting with
        /// <c>__</c> or <c>$</c> are reserved for the protocol and the broker.
        /// </param>
        /// <param name="cancellationToken">Cancellation token.</param>
        Task CancelAsync(Dictionary<string, string>? userProperties = null, CancellationToken cancellationToken = default);

        /// <summary>
        /// Fires when the exchange ends other than gracefully, so a producer can stop its work. <see cref="IsCanceled"/> and
        /// <see cref="HasTimedOut"/> tell cancellation and timeout apart, and <see cref="Completion"/> carries the error.
        /// </summary>
        CancellationToken CancellationToken { get; }

        /// <summary>
        /// True if the exchange was canceled, by either side.
        /// </summary>
        bool IsCanceled { get; }

        /// <summary>
        /// True if the exchange timed out locally: its exchange timeout or its liveness timeout elapsed.
        /// </summary>
        bool HasTimedOut { get; }

        /// <summary>
        /// The reason the peer gave when it canceled the exchange; null if it gave none or did not cancel.
        /// </summary>
        Dictionary<string, string>? GetCancellationRequestUserProperties();

        /// <summary>
        /// Executor only: the liveness mode for this exchange's response stream, overriding the executor's default.
        /// </summary>
        /// <remarks>
        /// The invoker always uses <see cref="LivenessMode.Automatic"/>; setting this property on an invoker's exchange handle
        /// throws <see cref="System.InvalidOperationException"/>.
        /// </remarks>
        LivenessMode LivenessMode { get; set; }

        /// <summary>
        /// Records progress for <see cref="LivenessMode.ReportedProgress"/>. The SDK sends at most one <c>alive</c> per liveness
        /// interval for it — at once if the interval has already passed since the last response-stream message. Cheap to call
        /// often; call it at least once per liveness interval.
        /// </summary>
        void ReportProgress();
    }
}
