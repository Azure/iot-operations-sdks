// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// The RPC streaming protocol version (ADR 25), carried in the <c>__protVer</c> user property of every streaming message.
    /// It is independent of the vanilla RPC and telemetry protocol versions.
    /// </summary>
    internal static class StreamingVersion
    {
        internal const int MajorProtocolVersion = 1;

        internal const int MinorProtocolVersion = 0;

        internal const string VersionString = "1.0";

        internal static readonly int[] SupportedMajorVersions = [MajorProtocolVersion];
    }
}
