// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    // One factory per row of ADR 25's "Reporting errors to the application" table.
    internal static class StreamingErrors
    {
        internal const string ExchangeTimeoutName = "ExchangeTimeout";
        internal const string LivenessIntervalName = "LivenessInterval";

        // The error a received status reports. Canceled is decided by the state machine, which knows who canceled first.
        internal static AkriMqttException FromStatus(int code, uint index, MqttApplicationMessage message)
        {
            string? text = StreamHeaderCodec.GetProperty(message, AkriSystemProperties.StatusMessage);
            string? errorCode = StreamHeaderCodec.GetProperty(message, ExtendedResponse<object>.ApplicationErrorCodeUserDataKey);
            return code switch
            {
                StreamHeaderCodec.Failed when errorCode != null => ApplicationError(errorCode, StreamHeaderCodec.GetProperty(message, ExtendedResponse<object>.ApplicationErrorPayloadUserDataKey), text),
                StreamHeaderCodec.Failed => ExecutionError(text),
                StreamHeaderCodec.BadRequest or StreamHeaderCodec.UnsupportedMediaType or StreamHeaderCodec.VersionNotSupported =>
                    ProtocolViolation(code, text, name => StreamHeaderCodec.GetProperty(message, name), isRemote: true),
                StreamHeaderCodec.Overflow => Overflow(index, isRemote: true, text),
                StreamHeaderCodec.Incomplete => IncompleteReceived(index, text),
                StreamHeaderCodec.Conflict => new StreamConflictException(text ?? "The peer received messages from a second producer on this side's stream.", isRemote: true),
                StreamHeaderCodec.Unresponsive => Unresponsive(text),
                StreamHeaderCodec.Busy => Busy(text),
                _ => UnknownStatus(code, text),
            };
        }

        // Failed received with AppErrCode.
        internal static StreamingApplicationException ApplicationError(string errorCode, string? errorPayload, string? message)
        {
            return new StreamingApplicationException(errorCode, errorPayload, message, isRemote: true);
        }

        // Failed received without AppErrCode.
        internal static AkriMqttException ExecutionError(string? message) =>
            Error(AkriMqttErrorKind.ExecutionException, message ?? "The peer's stream failed.", isRemote: true);

        // This side's own stream failed: what the application's stream or handler raised, or why publishing failed.
        internal static AkriMqttException StreamFailed(Exception error) =>
            error as AkriMqttException ?? Error(AkriMqttErrorKind.ExecutionException, error.Message, isRemote: false, error);

        internal static AkriMqttException PublishFailed(MqttClientPublishReasonCode? reasonCode, Exception? error)
        {
            string message = reasonCode != null
                ? $"The broker rejected a stream message with reason code {reasonCode}."
                : $"Publishing a stream message failed: {error?.Message}";
            return Error(AkriMqttErrorKind.MqttError, message, isRemote: false, error);
        }

        // Protocol violation, sent or received, reported as unary RPC reports 400, 415 and 505.
        internal static AkriMqttException ProtocolViolation(int code, string? message, Func<string, string?> property, bool isRemote)
        {
            string? name = property(AkriSystemProperties.InvalidPropertyName);
            string? value = property(AkriSystemProperties.InvalidPropertyValue);
            AkriMqttErrorKind kind = code switch
            {
                StreamHeaderCodec.VersionNotSupported => AkriMqttErrorKind.UnsupportedVersion,
                StreamHeaderCodec.UnsupportedMediaType => AkriMqttErrorKind.HeaderInvalid,
                _ => value != null ? AkriMqttErrorKind.HeaderInvalid : name != null ? AkriMqttErrorKind.HeaderMissing : AkriMqttErrorKind.PayloadInvalid,
            };

            string? supported = property(AkriSystemProperties.SupportedMajorProtocolVersions);
            return new AkriMqttException(message ?? $"Stream protocol violation ({code}).")
            {
                Kind = kind,
                IsShallow = false,
                IsRemote = isRemote,
                HeaderName = name,
                HeaderValue = value,
                ProtocolVersion = property(AkriSystemProperties.RequestedProtocolVersion),
                SupportedMajorProtocolVersions = supported != null && ProtocolVersion.TryParseFromString(supported, out int[] versions) ? versions : null,
            };
        }

        // Overflow, sent or received.
        internal static StreamOverflowException Overflow(uint index, bool isRemote, string? message = null)
        {
            return new StreamOverflowException(
                index,
                message ?? $"Entry {index} arrived while the stream buffer was full.",
                isRemote);
        }

        internal static AkriMqttException Canceled(bool isRemote, string? message = null) =>
            Error(AkriMqttErrorKind.Cancellation, message ?? (isRemote ? "The peer canceled the exchange." : "The exchange was canceled."), isRemote);

        // Incomplete sent.
        internal static StreamIncompleteException Incomplete(uint expectedIndex, uint actualIndex)
        {
            return new StreamIncompleteException(expectedIndex, actualIndex, $"Expected stream message {expectedIndex} but received {actualIndex}.", isRemote: false);
        }

        // Incomplete sent for an exchange this executor did not start.
        internal static StreamIncompleteException NotStarted(uint index)
        {
            return new StreamIncompleteException(null, index, "This executor did not start the exchange: it began at another executor, or its first message was lost.", isRemote: false);
        }

        // Incomplete received: the index is of this side's message that failed the peer's check.
        internal static StreamIncompleteException IncompleteReceived(uint index, string? message)
        {
            return new StreamIncompleteException(null, index, message ?? $"The peer found stream message {index} incomplete.", isRemote: true);
        }

        // Conflict sent.
        internal static StreamConflictException Conflict(Guid producerId, Guid secondProducerId)
        {
            return new StreamConflictException($"The stream's producer is {producerId}, but a message came from {secondProducerId}.", isRemote: false);
        }

        internal static AkriMqttException ExchangeTimeout(TimeSpan exchangeTimeout) =>
            Timeout(ExchangeTimeoutName, exchangeTimeout, $"The exchange did not complete within its timeout of {exchangeTimeout}.", isRemote: false);

        internal static AkriMqttException LivenessTimeout(TimeSpan livenessInterval) =>
            Timeout(LivenessIntervalName, livenessInterval, $"Nothing was heard from the peer for 3 × the liveness interval of {livenessInterval}.", isRemote: false);

        // Unresponsive received: the peer heard nothing from this side.
        internal static AkriMqttException Unresponsive(string? message) =>
            Timeout(LivenessIntervalName, null, message ?? "The peer heard nothing from this side for 3 × the liveness interval.", isRemote: true);

        // No executor subscribed (invoker side).
        internal static NoAvailableStreamingExecutorException NoExecutor()
        {
            return new NoAvailableStreamingExecutorException("No streaming command executor is subscribed to the request topic.", isRemote: false);
        }

        // Busy received (invoker side).
        internal static NoAvailableStreamingExecutorException Busy(string? message)
        {
            return new NoAvailableStreamingExecutorException(message ?? "The streaming command executor is busy.", isRemote: true);
        }

        // Invoker no longer subscribed (executor side).
        internal static NoAvailableStreamingInvokerException NoInvoker()
        {
            return new NoAvailableStreamingInvokerException("The invoker is no longer subscribed to its response topic.");
        }

        internal static AkriMqttException UnknownStatus(int code, string? message) =>
            Error(AkriMqttErrorKind.UnknownError, $"The peer ended the exchange with unrecognized status {code}: {message}", isRemote: true);

        internal static AkriMqttException SessionLost(MqttClientDisconnectedEventArgs args) =>
            Error(AkriMqttErrorKind.MqttError, $"The MQTT session was lost ({args.Reason}).", isRemote: false, args.Exception);

        private static AkriMqttException Timeout(string name, TimeSpan? value, string message, bool isRemote)
        {
            return new AkriMqttException(message)
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = isRemote,
                TimeoutName = name,
                TimeoutValue = value,
            };
        }

        private static AkriMqttException Error(AkriMqttErrorKind kind, string message, bool isRemote, Exception? inner = null)
        {
            return new AkriMqttException(message, inner!)
            {
                Kind = kind,
                IsShallow = false,
                IsRemote = isRemote,
            };
        }
    }
}
