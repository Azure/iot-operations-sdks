// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// Declares that a streaming command's result is the complete set, so both sides apply the completeness check to every exchange and
    /// it cannot be turned off.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class CompleteDeliveryAttribute : Attribute
    {
    }
}
