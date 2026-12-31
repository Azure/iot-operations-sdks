// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// One streaming exchange, on either side.
    /// </summary>
    public interface IExchangeHandle
    {
        /// <summary>
        /// What stays the same for the whole exchange, for example its correlation ID.
        /// </summary>
        ExchangeMetadata Metadata { get; }

        /// <summary>
        /// Completes when both streams have ended gracefully and the broker has accepted everything this side sent, so the MQTT client
        /// can then be closed. It is canceled on cancellation, and faults with the reported error on any other outcome, for example a
        /// timeout.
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
        /// The reason the peer gave when it canceled the exchange; null if it gave none or did not cancel.
        /// </summary>
        Dictionary<string, string>? CancellationReason { get; }
    }

    /// <summary>
    /// One streaming exchange on the executor, which also controls its heartbeats.
    /// </summary>
    public interface IExecutorExchangeHandle : IExchangeHandle
    {
        /// <summary>
        /// What keeps this exchange's heartbeats going when the invoker turned liveness on. It overrides the executor's default.
        /// </summary>
        HeartbeatMode HeartbeatMode { get; set; }

        /// <summary>
        /// In <see cref="HeartbeatMode.ReportedProgress"/> mode, records that the work is progressing. The SDK sends at most one
        /// heartbeat per liveness interval for it, at once if the interval has already passed since the last message this side sent.
        /// Cheap to call often; call it at least once per liveness interval.
        /// </summary>
        void ReportProgress();
    }

    /// <summary>
    /// What keeps an executor's heartbeats going when the invoker turned liveness on.
    /// </summary>
    public enum HeartbeatMode
    {
        /// <summary>
        /// The SDK sends a heartbeat whenever the executor has sent nothing for the liveness interval.
        /// </summary>
        Automatic,

        /// <summary>
        /// The SDK sends a heartbeat only once the liveness interval has passed and the handler has reported progress since the
        /// executor's last message, so a hung handler stops them.
        /// </summary>
        ReportedProgress,
    }
}
