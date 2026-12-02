// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// Declares that a streaming command requires complete delivery: the caller treats its result as the complete set,
    /// for example a historian backfill.
    /// </summary>
    /// <remarks>
    /// Apply this attribute to both the streaming command invoker and the streaming command executor built for the command.
    /// For such a command the SDK applies strict completeness to every exchange, on both sides, and it cannot be turned off
    /// for a call: a lost entry, a missing tail before <c>last</c>, or a change of producer ends the exchange with an
    /// incomplete-stream error instead of completing normally.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
    public sealed class CompleteDeliveryAttribute : Attribute
    {
    }
}
