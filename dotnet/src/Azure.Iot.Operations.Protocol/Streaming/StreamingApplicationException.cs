// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// An application error that ends a stream (ADR 25, stream failure). A producer raises it from the stream it supplies
    /// to end that stream with a <c>Failed</c> status carrying the ADR 21 headers <c>AppErrCode</c> and <c>AppErrPayload</c>;
    /// a consumer receives it, with <see cref="AkriMqttException.IsRemote"/> set, when the peer ends its stream that way.
    /// </summary>
    /// <remarks>
    /// The error's <see cref="AkriMqttException.Kind"/> is <see cref="AkriMqttErrorKind.ExecutionException"/> when it was
    /// reported by the peer (<c>isRemote</c> is <c>true</c>), and <see cref="AkriMqttErrorKind.UnknownError"/> when it was
    /// raised locally, since an execution error is always detected remotely.
    /// </remarks>
    public class StreamingApplicationException : AkriMqttException
    {
        [SetsRequiredMembers]
        public StreamingApplicationException(string errorCode, string? errorPayload = null, string? message = null, bool isRemote = false)
            : base(message ?? DefaultMessage(errorCode))
        {
            ErrorCode = errorCode ?? throw new ArgumentNullException(nameof(errorCode));
            ErrorPayload = errorPayload;
            Kind = isRemote ? AkriMqttErrorKind.ExecutionException : AkriMqttErrorKind.UnknownError;
            IsShallow = false;
            IsRemote = isRemote;
        }

        [SetsRequiredMembers]
        public StreamingApplicationException(string errorCode, string? errorPayload, string? message, Exception innerException, bool isRemote = false)
            : base(message ?? DefaultMessage(errorCode), innerException)
        {
            ErrorCode = errorCode ?? throw new ArgumentNullException(nameof(errorCode));
            ErrorPayload = errorPayload;
            Kind = isRemote ? AkriMqttErrorKind.ExecutionException : AkriMqttErrorKind.UnknownError;
            IsShallow = false;
            IsRemote = isRemote;
        }

        /// <summary>The application-defined error code, carried as <c>AppErrCode</c>.</summary>
        public string ErrorCode { get; }

        /// <summary>The optional application-defined error payload, carried as <c>AppErrPayload</c>.</summary>
        public string? ErrorPayload { get; }

        private static string DefaultMessage(string errorCode) => $"The stream failed with application error '{errorCode}'.";
    }
}
