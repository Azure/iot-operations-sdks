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
        public const string ExchangeTimeoutName = "ExchangeTimeout";
        public const string LivenessTimeoutName = "LivenessInterval";
        public const string ContentTypeHeaderName = "Content Type";
        public const string PayloadFormatIndicatorHeaderName = "Payload Format Indicator";

        // `Failed` received with AppErrCode: the peer's application error.
        public static StreamingApplicationException ApplicationErrorReceived(string appErrCode, string? appErrPayload, string? statusMessage, Guid correlationId, string? commandName = null) =>
            new(appErrCode, appErrPayload, statusMessage, isRemote: true) { CorrelationId = correlationId, CommandName = commandName };

        // `Failed` received without AppErrCode: the peer's execution failure.
        public static AkriMqttException ExecutionErrorReceived(string? statusMessage, Guid correlationId, string? commandName = null) =>
            Create(AkriMqttErrorKind.ExecutionException, statusMessage ?? "The peer's stream failed.", isRemote: true, correlationId, commandName);

        // This side's own stream failed (`Failed` sent): the error the application's stream or handler raised. A locally
        // raised StreamingApplicationException is reported with this exchange's correlation ID and command name. Any other
        // exception, including an AkriMqttException from a downstream call the handler made (which may be remote or carry
        // another exchange's metadata), is wrapped as a local unknown error: an execution error is always remote.
        public static AkriMqttException LocalStreamFailure(Exception cause, Guid correlationId, string? commandName = null)
        {
            if (cause is StreamingApplicationException { IsRemote: false } appErr)
            {
                return appErr.InnerException != null
                    ? new StreamingApplicationException(appErr.ErrorCode, appErr.ErrorPayload, appErr.Message, appErr.InnerException) { CorrelationId = correlationId, CommandName = commandName }
                    : new StreamingApplicationException(appErr.ErrorCode, appErr.ErrorPayload, appErr.Message) { CorrelationId = correlationId, CommandName = commandName };
            }

            return Create(AkriMqttErrorKind.UnknownError, cause.Message, isRemote: false, correlationId, commandName, cause);
        }

        // This side's own stream failed (`Failed` sent) because the broker rejected one of its messages in the PUBACK.
        public static AkriMqttException BrokerRejected(MqttClientPublishReasonCode reasonCode, string what, Guid correlationId, string? commandName = null) =>
            Create(AkriMqttErrorKind.MqttError, $"The broker did not accept the {what} ({reasonCode}).", isRemote: false, correlationId, commandName);

        // Protocol violation with __stat 400, detected locally (isRemote false) or reported by the peer (isRemote true).
        // As in vanilla RPC, a header name and value mean an invalid header, a header name alone a missing header, and
        // neither an invalid payload.
        public static AkriMqttException BadRequest(bool isRemote, Guid correlationId, string? message = null, string? headerName = null, string? headerValue = null, string? commandName = null)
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

            return Create(kind, message ?? ProtocolViolationMessage(defaultMessage, isRemote), isRemote, correlationId, commandName, headerName: headerName, headerValue: headerValue);
        }

        // Protocol violation with __stat 415: the content type or payload format indicator is not supported.
        public static AkriMqttException UnsupportedMediaType(bool isRemote, Guid correlationId, string? contentType = null, string? message = null, string? commandName = null) =>
            Create(
                AkriMqttErrorKind.HeaderInvalid,
                message ?? ProtocolViolationMessage($"the content type '{contentType}' of a streaming message is not supported.", isRemote),
                isRemote,
                correlationId,
                commandName,
                headerName: ContentTypeHeaderName,
                headerValue: contentType);

        // Protocol violation with __stat 505: the streaming protocol version is incompatible or missing.
        public static AkriMqttException UnsupportedVersion(bool isRemote, Guid correlationId, string? protocolVersion, int[]? supportedMajorProtocolVersions, string? message = null, string? commandName = null)
        {
            AkriMqttException error = Create(
                AkriMqttErrorKind.UnsupportedVersion,
                message ?? ProtocolViolationMessage($"the streaming protocol version '{protocolVersion}' is not supported.", isRemote),
                isRemote,
                correlationId,
                commandName);
            error.ProtocolVersion = protocolVersion;
            error.SupportedMajorProtocolVersions = supportedMajorProtocolVersions;
            return error;
        }

        // `Overflow` sent: this side's buffer was full when entry `index` arrived.
        public static StreamOverflowException OverflowLocal(uint index, Guid correlationId, string? commandName = null) =>
            new(index) { CorrelationId = correlationId, CommandName = commandName };

        // `Overflow` received: the peer's buffer was full when this side's entry `index` arrived.
        public static StreamOverflowException OverflowReceived(uint index, string? statusMessage, Guid correlationId, string? commandName = null) =>
            new(index, statusMessage ?? $"The peer's stream buffer was full when entry {index} arrived.") { IsRemote = true, CorrelationId = correlationId, CommandName = commandName };

        // `Canceled`: this side canceled the exchange.
        public static AkriMqttException CanceledLocally(Guid correlationId, string? commandName = null) =>
            Create(AkriMqttErrorKind.Cancellation, "The streaming exchange was canceled.", isRemote: false, correlationId, commandName);

        // `Canceled`: the peer canceled the exchange.
        public static AkriMqttException CanceledByPeer(Guid correlationId, string? statusMessage = null, string? commandName = null) =>
            Create(AkriMqttErrorKind.Cancellation, statusMessage ?? "The peer canceled the streaming exchange.", isRemote: true, correlationId, commandName);

        // `Incomplete` sent: a received message failed this side's strict completeness check.
        public static StreamIncompleteException IncompleteSent(uint? expectedIndex, uint actualIndex, bool producerChanged, Guid correlationId, string? commandName = null)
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
        public static StreamIncompleteException IncompleteReceived(uint actualIndex, string? statusMessage, Guid correlationId, string? commandName = null) =>
            new(statusMessage ?? $"The peer found the stream incomplete at index {actualIndex}.") { ActualIndex = actualIndex, IsRemote = true, CorrelationId = correlationId, CommandName = commandName };

        // This side's exchange timeout fired before graceful completion.
        public static AkriMqttException ExchangeTimeout(TimeSpan timeout, Guid correlationId, string? commandName = null) =>
            Create(AkriMqttErrorKind.Timeout, $"The streaming exchange timed out after {timeout.TotalSeconds} s.", isRemote: false, correlationId, commandName, timeoutName: ExchangeTimeoutName, timeoutValue: timeout);

        // This side's liveness timer fired: the peer was silent for 3x the liveness interval. TimeoutValue is the interval.
        public static AkriMqttException LivenessTimeout(TimeSpan livenessInterval, Guid correlationId, string? commandName = null) =>
            Create(
                AkriMqttErrorKind.Timeout,
                $"The peer was silent for {livenessInterval.TotalSeconds * 3} s (3x the liveness interval of {livenessInterval.TotalSeconds} s).",
                isRemote: false,
                correlationId,
                commandName,
                timeoutName: LivenessTimeoutName,
                timeoutValue: livenessInterval);

        // `Unresponsive` received: the peer heard nothing from this side for 3x the liveness interval.
        public static AkriMqttException UnresponsiveReceived(TimeSpan? livenessInterval, string? statusMessage, Guid correlationId, string? commandName = null) =>
            Create(
                AkriMqttErrorKind.Timeout,
                statusMessage ?? "The peer heard nothing from this side for 3x the liveness interval.",
                isRemote: true,
                correlationId,
                commandName,
                timeoutName: LivenessTimeoutName,
                timeoutValue: livenessInterval);

        // Invoker side: the broker answered with `no matching subscribers`.
        public static NoAvailableStreamingExecutorException NoAvailableStreamingExecutor(Guid correlationId, string? commandName = null) =>
            new() { CorrelationId = correlationId, CommandName = commandName };

        // `Busy`: the executor already runs as many exchanges as it allows; sent by the executor, received by the invoker.
        public static NoAvailableStreamingExecutorException ExecutorBusy(bool isRemote, string? statusMessage, Guid correlationId, string? commandName = null) =>
            new(statusMessage ?? "The streaming executor already runs as many exchanges as it allows.") { IsRemote = isRemote, CorrelationId = correlationId, CommandName = commandName };

        // Executor side: the broker answered with `no matching subscribers`.
        public static NoAvailableStreamingInvokerException NoAvailableStreamingInvoker(Guid correlationId, string? commandName = null) =>
            new() { CorrelationId = correlationId, CommandName = commandName };

        // A __stat value this side does not recognize: reported as an unknown error from the peer. The unrecognized
        // code is exposed through HeaderName (__stat) and HeaderValue.
        public static AkriMqttException UnknownStatusReceived(string statusCode, string? statusMessage, Guid correlationId, string? commandName = null) =>
            Create(
                AkriMqttErrorKind.UnknownError,
                statusMessage != null
                    ? $"The peer ended the exchange with unrecognized status '{statusCode}': {statusMessage}"
                    : $"The peer ended the exchange with unrecognized status '{statusCode}'.",
                isRemote: true,
                correlationId,
                commandName,
                headerName: AkriSystemProperties.Status,
                headerValue: statusCode);

        // This side's MQTT session was lost, as reported by the session client; nothing is sent to the peer.
        public static AkriMqttException SessionLost(MqttClientDisconnectedEventArgs? args, Guid correlationId, string? commandName = null) =>
            Create(
                AkriMqttErrorKind.MqttError,
                args?.ReasonString != null
                    ? $"The MQTT session was lost ({args.ReasonString}); the streaming exchange cannot resume."
                    : "The MQTT session was lost; the streaming exchange cannot resume.",
                isRemote: false,
                correlationId,
                commandName,
                args?.Exception);

        private static AkriMqttException Create(
            AkriMqttErrorKind kind,
            string message,
            bool isRemote,
            Guid correlationId,
            string? commandName,
            Exception? innerException = null,
            string? headerName = null,
            string? headerValue = null,
            string? timeoutName = null,
            TimeSpan? timeoutValue = null) =>
            innerException == null
                ? new(message) { Kind = kind, IsShallow = false, IsRemote = isRemote, CorrelationId = correlationId, CommandName = commandName, HeaderName = headerName, HeaderValue = headerValue, TimeoutName = timeoutName, TimeoutValue = timeoutValue }
                : new(message, innerException) { Kind = kind, IsShallow = false, IsRemote = isRemote, CorrelationId = correlationId, CommandName = commandName, HeaderName = headerName, HeaderValue = headerValue, TimeoutName = timeoutName, TimeoutValue = timeoutValue };

        private static string ProtocolViolationMessage(string detail, bool isRemote) =>
            isRemote ? $"The peer reported a protocol violation: {detail}" : $"Protocol violation: {detail}";
    }
}