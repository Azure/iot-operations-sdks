// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// A second producer sent messages on one stream, so more than one executor ran the exchange. The message names both producers
    /// on the side that detected it.
    /// </summary>
    public class StreamConflictException : AkriMqttException
    {
        [SetsRequiredMembers]
        internal StreamConflictException(string message, bool isRemote)
            : base(message)
        {
            Kind = AkriMqttErrorKind.StateInvalid;
            IsShallow = false;
            IsRemote = isRemote;
        }
    }
}
