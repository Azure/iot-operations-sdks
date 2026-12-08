// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    /// <summary>
    /// An application error that ends a stream (ADR 21 <c>AppErrCode</c> and <c>AppErrPayload</c>).
    /// </summary>
    /// <remarks>
    /// Throw it from the stream an invoker or executor produces to end that stream with a <c>Failed</c> status that carries the
    /// error code and payload. The peer receives it, with <see cref="AkriMqttException.IsRemote"/> set, from the stream it consumes
    /// and from the exchange's completion.
    /// </remarks>
    public class StreamingApplicationException : AkriMqttException
    {
        /// <summary>
        /// Creates an application error.
        /// </summary>
        /// <param name="errorCode">The application-defined error code.</param>
        /// <param name="errorPayload">Optional application-defined error details, conventionally JSON.</param>
        /// <param name="message">Optional human-readable description.</param>
        /// <param name="isRemote">True when the error was raised by the peer.</param>
        [SetsRequiredMembers]
        public StreamingApplicationException(string errorCode, string? errorPayload = null, string? message = null, bool isRemote = false)
            : base(message ?? $"The stream failed with application error '{errorCode}'.")
        {
            ErrorCode = errorCode;
            ErrorPayload = errorPayload;
            Kind = AkriMqttErrorKind.ExecutionException;
            IsShallow = false;
            IsRemote = isRemote;
        }

        /// <summary>
        /// The application-defined error code.
        /// </summary>
        public string ErrorCode { get; }

        /// <summary>
        /// The application-defined error details, if any.
        /// </summary>
        public string? ErrorPayload { get; }
    }
}
