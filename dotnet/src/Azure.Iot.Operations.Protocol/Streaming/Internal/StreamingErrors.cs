// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Globalization;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    // Builds the error reported to the application for every terminal outcome of a streaming exchange (ADR 25,
    // "Reporting errors to the application"). Every error is an AkriMqttException, is never shallow (it ends an exchange
    // that is already under way), and is marked remote only when the peer reported it.
    internal static class StreamingErrors
    {
        public const string BadRequestStatusCode = "400";
        public const string UnresponsiveStatusCode = "408";
        public const string IncompleteStatusCode = "412";
        public const string UnsupportedMediaTypeStatusCode = "415";
        public const string OverflowStatusCode = "429";
        public const string CanceledStatusCode = "499";
        public const string FailedStatusCode = "500";
        public const string VersionNotSupportedStatusCode = "505";

        public const string ExchangeTimeoutName = "ExchangeTimeout";
        public const string LivenessTimeoutName = "LivenessInterval";
        public const string ContentTypeHeaderName = "Content Type";

        // Whether a received __stat value is one of the codes defined by ADR 25, Table 2.
        public static bool IsRecognizedStatusCode(string? statusCode) => statusCode switch
        {
            BadRequestStatusCode or UnresponsiveStatusCode or IncompleteStatusCode or UnsupportedMediaTypeStatusCode
                or OverflowStatusCode or CanceledStatusCode or FailedStatusCode or VersionNotSupportedStatusCode => true,
            _ => false,
        };

        // `Failed` received with AppErrCode: the peer's application error.
        public static StreamingApplicationException ApplicationErrorReceived(
            string appErrCode,
            string? appErrPayload,
            string? statusMessage,
            Guid correlationId,
            string? commandName = null) =>
            new(appErrCode, appErrPayload, statusMessage, isRemote: true)
            {
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // `Failed` received without AppErrCode: the peer's execution failure.
        public static AkriMqttException ExecutionErrorReceived(string? statusMessage, Guid correlationId, string? commandName = null) =>
            new(statusMessage ?? "The peer's stream failed.")
            {
                Kind = AkriMqttErrorKind.ExecutionException,
                IsShallow = false,
                IsRemote = true,
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // This side's own stream failed (`Failed` sent): the error the application's stream or handler raised. A locally
        // raised StreamingApplicationException is reported with this exchange's correlation ID and command name. Any other
        // exception, including an AkriMqttException from a downstream call the handler made (which may be remote or carry
        // another exchange's metadata), is wrapped as a local unknown error: an execution error is always remote.
        public static AkriMqttException LocalStreamFailure(Exception cause, Guid correlationId, string? commandName = null)
        {
            ArgumentNullException.ThrowIfNull(cause);

            if (cause is StreamingApplicationException { IsRemote: false } appErr)
            {
                return appErr.InnerException != null
                    ? new StreamingApplicationException(appErr.ErrorCode, appErr.ErrorPayload, appErr.Message, appErr.InnerException)
                    {
                        CorrelationId = correlationId,
                        CommandName = commandName,
                    }
                    : new StreamingApplicationException(appErr.ErrorCode, appErr.ErrorPayload, appErr.Message)
                    {
                        CorrelationId = correlationId,
                        CommandName = commandName,
                    };
            }

            return new AkriMqttException(cause.Message, cause)
            {
                Kind = AkriMqttErrorKind.UnknownError,
                IsShallow = false,
                IsRemote = false,
                CorrelationId = correlationId,
                CommandName = commandName,
            };
        }

        // This side's own stream failed (`Failed` sent) because the broker rejected one of its messages in the PUBACK.
        public static AkriMqttException BrokerRejected(
            MqttClientPublishReasonCode reasonCode,
            string what,
            Guid correlationId,
            string? commandName = null) =>
            new($"The broker did not accept the {what} ({reasonCode}).")
            {
                Kind = AkriMqttErrorKind.MqttError,
                IsShallow = false,
                IsRemote = false,
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // Protocol violation with __stat 400, detected locally (isRemote false) or reported by the peer (isRemote true).
        // As in vanilla RPC, a header name and value mean an invalid header, a header name alone a missing header, and
        // neither an invalid payload.
        public static AkriMqttException BadRequest(
            bool isRemote,
            Guid correlationId,
            string? message = null,
            string? headerName = null,
            string? headerValue = null,
            string? commandName = null)
        {
            AkriMqttErrorKind kind = headerName == null ? AkriMqttErrorKind.PayloadInvalid
                : headerValue == null ? AkriMqttErrorKind.HeaderMissing
                : AkriMqttErrorKind.HeaderInvalid;

            string defaultMessage = kind switch
            {
                AkriMqttErrorKind.HeaderMissing => $"a streaming message is missing the '{headerName}' header.",
                AkriMqttErrorKind.HeaderInvalid => $"a streaming message has an invalid value '{headerValue}' for the '{headerName}' header.",
                _ => "a streaming message has an invalid payload.",
            };

            return new AkriMqttException(message ?? ProtocolViolationMessage(defaultMessage, isRemote))
            {
                Kind = kind,
                IsShallow = false,
                IsRemote = isRemote,
                CorrelationId = correlationId,
                HeaderName = headerName,
                HeaderValue = headerValue,
                CommandName = commandName,
            };
        }

        // Protocol violation with __stat 415: the content type or payload format indicator is not supported.
        public static AkriMqttException UnsupportedMediaType(
            bool isRemote,
            Guid correlationId,
            string? contentType = null,
            string? message = null,
            string? commandName = null) =>
            new(message ?? ProtocolViolationMessage($"the content type '{contentType}' of a streaming message is not supported.", isRemote))
            {
                Kind = AkriMqttErrorKind.HeaderInvalid,
                IsShallow = false,
                IsRemote = isRemote,
                CorrelationId = correlationId,
                HeaderName = ContentTypeHeaderName,
                HeaderValue = contentType,
                CommandName = commandName,
            };

        // Protocol violation with __stat 505: the streaming protocol version is incompatible or missing.
        public static AkriMqttException UnsupportedVersion(
            bool isRemote,
            Guid correlationId,
            string? protocolVersion,
            int[]? supportedMajorProtocolVersions,
            string? message = null,
            string? commandName = null) =>
            new(message ?? ProtocolViolationMessage($"the streaming protocol version '{protocolVersion}' is not supported.", isRemote))
            {
                Kind = AkriMqttErrorKind.UnsupportedVersion,
                IsShallow = false,
                IsRemote = isRemote,
                CorrelationId = correlationId,
                ProtocolVersion = protocolVersion,
                SupportedMajorProtocolVersions = supportedMajorProtocolVersions,
                CommandName = commandName,
            };

        // `Overflow` sent: this side's buffer was full when entry `index` arrived.
        public static StreamOverflowException OverflowLocal(uint index, Guid correlationId, string? commandName = null) =>
            new(index)
            {
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // `Overflow` received: the peer's buffer was full when this side's entry `index` arrived.
        public static StreamOverflowException OverflowReceived(uint index, string? statusMessage, Guid correlationId, string? commandName = null) =>
            new(index, statusMessage ?? $"The peer's stream buffer was full when entry {index} arrived.")
            {
                IsRemote = true,
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // `Canceled`: this side canceled the exchange.
        public static AkriMqttException CanceledLocally(Guid correlationId, string? commandName = null) =>
            Canceled("The streaming exchange was canceled.", isRemote: false, correlationId, commandName);

        // `Canceled`: the peer canceled the exchange.
        public static AkriMqttException CanceledByPeer(Guid correlationId, string? statusMessage = null, string? commandName = null) =>
            Canceled(statusMessage ?? "The peer canceled the streaming exchange.", isRemote: true, correlationId, commandName);

        // `Incomplete` sent: a received message failed this side's strict completeness check.
        public static StreamIncompleteException IncompleteSent(
            uint? expectedIndex,
            uint actualIndex,
            bool producerChanged,
            Guid correlationId,
            string? commandName = null)
        {
            string message = producerChanged
                ? $"The stream's producer changed at index {actualIndex}."
                : $"The stream is incomplete: expected index {expectedIndex?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, received index {actualIndex}.";

            return new StreamIncompleteException(message)
            {
                ExpectedIndex = expectedIndex,
                ActualIndex = actualIndex,
                ProducerChanged = producerChanged,
                CorrelationId = correlationId,
                CommandName = commandName,
            };
        }

        // `Incomplete` received: this side's message at `actualIndex` (from s:<index>) failed the peer's check.
        public static StreamIncompleteException IncompleteReceived(
            uint actualIndex,
            string? statusMessage,
            Guid correlationId,
            string? commandName = null) =>
            new(statusMessage ?? $"The peer found the stream incomplete at index {actualIndex}.")
            {
                ActualIndex = actualIndex,
                IsRemote = true,
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // This side's exchange timeout fired before graceful completion.
        public static AkriMqttException ExchangeTimeout(TimeSpan timeout, Guid correlationId, string? commandName = null) =>
            new($"The streaming exchange timed out after {timeout.TotalSeconds} s.")
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = false,
                CorrelationId = correlationId,
                TimeoutName = ExchangeTimeoutName,
                TimeoutValue = timeout,
                CommandName = commandName,
            };

        // This side's liveness timer fired: the peer was silent for 3x the liveness interval. TimeoutValue is the interval.
        public static AkriMqttException LivenessTimeout(TimeSpan livenessInterval, Guid correlationId, string? commandName = null) =>
            new($"The peer was silent for {StreamingClock.Scale(livenessInterval, 3).TotalSeconds} s (3x the liveness interval of {livenessInterval.TotalSeconds} s).")
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = false,
                CorrelationId = correlationId,
                TimeoutName = LivenessTimeoutName,
                TimeoutValue = livenessInterval,
                CommandName = commandName,
            };

        // `Unresponsive` received: the peer heard nothing from this side for 3x the liveness interval.
        public static AkriMqttException UnresponsiveReceived(
            TimeSpan? livenessInterval,
            string? statusMessage,
            Guid correlationId,
            string? commandName = null) =>
            new(statusMessage ?? "The peer heard nothing from this side for 3x the liveness interval.")
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = true,
                CorrelationId = correlationId,
                TimeoutName = LivenessTimeoutName,
                TimeoutValue = livenessInterval,
                CommandName = commandName,
            };

        // Invoker side: the broker answered with `no matching subscribers`.
        public static NoAvailableStreamingExecutorException NoAvailableStreamingExecutor(Guid correlationId, string? commandName = null) =>
            new()
            {
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // Executor side: the broker answered with `no matching subscribers`.
        public static NoAvailableStreamingInvokerException NoAvailableStreamingInvoker(Guid correlationId, string? commandName = null) =>
            new()
            {
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        // A __stat value this side does not recognize: reported as an unknown error from the peer. The unrecognized
        // code is exposed through HeaderName (__stat) and HeaderValue.
        public static AkriMqttException UnknownStatusReceived(
            string statusCode,
            string? statusMessage,
            Guid correlationId,
            string? commandName = null) =>
            new(statusMessage != null
                ? $"The peer ended the exchange with unrecognized status '{statusCode}': {statusMessage}"
                : $"The peer ended the exchange with unrecognized status '{statusCode}'.")
            {
                Kind = AkriMqttErrorKind.UnknownError,
                IsShallow = false,
                IsRemote = true,
                CorrelationId = correlationId,
                HeaderName = AkriSystemProperties.Status,
                HeaderValue = statusCode,
                CommandName = commandName,
            };

        // This side's MQTT session was lost, as reported by the session client; nothing is sent to the peer.
        public static AkriMqttException SessionLost(
            MqttClientDisconnectedEventArgs? args,
            Guid correlationId,
            string? commandName = null)
        {
            string message = args?.ReasonString != null
                ? $"The MQTT session was lost ({args.ReasonString}); the streaming exchange cannot resume."
                : "The MQTT session was lost; the streaming exchange cannot resume.";

            return args?.Exception != null
                ? new AkriMqttException(message, args.Exception)
                {
                    Kind = AkriMqttErrorKind.MqttError,
                    IsShallow = false,
                    IsRemote = false,
                    CorrelationId = correlationId,
                    CommandName = commandName,
                }
                : new AkriMqttException(message)
                {
                    Kind = AkriMqttErrorKind.MqttError,
                    IsShallow = false,
                    IsRemote = false,
                    CorrelationId = correlationId,
                    CommandName = commandName,
                };
        }

        private static AkriMqttException Canceled(string message, bool isRemote, Guid correlationId, string? commandName) =>
            new(message)
            {
                Kind = AkriMqttErrorKind.Cancellation,
                IsShallow = false,
                IsRemote = isRemote,
                CorrelationId = correlationId,
                CommandName = commandName,
            };

        private static string ProtocolViolationMessage(string detail, bool isRemote) =>
            isRemote ? $"The peer reported a protocol violation: {detail}" : $"Protocol violation: {detail}";
    }
}
