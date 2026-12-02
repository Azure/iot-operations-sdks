// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// What keeps a side's liveness heartbeats going for the stream it produces, when the invoker enables liveness.
    /// </summary>
    public enum LivenessMode
    {
        /// <summary>
        /// The SDK sends an <c>alive</c> heartbeat on its timer. This shows that the process and its connection are alive,
        /// not that the application's work is progressing. The invoker always uses this mode.
        /// </summary>
        Automatic,

        /// <summary>
        /// Executor only: the SDK sends an <c>alive</c> heartbeat only after the application reported progress through
        /// <see cref="IExchangeHandle.ReportProgress"/> (a response data entry also counts as progress). After the executor's
        /// own <c>last</c>, its heartbeats revert to automatic.
        /// </summary>
        ReportedProgress,
    }
}
