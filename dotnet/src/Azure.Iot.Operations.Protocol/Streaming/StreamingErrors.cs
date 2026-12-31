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
            string? text = StreamHeaderCodec.Property(message, AkriSystemProperties.StatusMessage);
            string? errorCode = StreamHeaderCodec.Property(message, ExtendedResponse<object>.ApplicationErrorCodeUserDataKey);
            return code switch
            {
                StreamHeaderCodec.Failed when errorCode != null => ApplicationError(errorCode, StreamHeaderCodec.Property(message, ExtendedResponse<object>.ApplicationErrorPayloadUserDataKey), text),
                StreamHeaderCodec.Failed => ExecutionError(text),
                StreamHeaderCodec.BadRequest or StreamHeaderCodec.UnsupportedMediaType or StreamHeaderCodec.VersionNotSupported =>
                    ProtocolViolation(code, text, name => StreamHeaderCodec.Property(message, name), isRemote: true),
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
        internal static AkriMqttException ExecutionError(string? message)
        {
            return new AkriMqttException(message ?? "The peer's stream failed.")
            {
                Kind = AkriMqttErrorKind.ExecutionException,
                IsShallow = false,
                IsRemote = true,
            };
        }

        // This side's own stream failed: what the application's stream or handler raised, or why publishing failed.
        internal static AkriMqttException StreamFailed(Exception error)
        {
            return error as AkriMqttException ?? new AkriMqttException(error.Message, error)
            {
                Kind = AkriMqttErrorKind.ExecutionException,
                IsShallow = false,
                IsRemote = false,
            };
        }

        internal static AkriMqttException PublishFailed(MqttClientPublishReasonCode? reasonCode, Exception? error)
        {
            string message = reasonCode != null
                ? $"The broker rejected a stream message with reason code {reasonCode}."
                : $"Publishing a stream message failed: {error?.Message}";
            return new AkriMqttException(message, error!)
            {
                Kind = AkriMqttErrorKind.MqttError,
                IsShallow = false,
                IsRemote = false,
            };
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

        internal static AkriMqttException Canceled(bool isRemote, string? message = null)
        {
            return new AkriMqttException(message ?? (isRemote ? "The peer canceled the exchange." : "The exchange was canceled."))
            {
                Kind = AkriMqttErrorKind.Cancellation,
                IsShallow = false,
                IsRemote = isRemote,
            };
        }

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

        internal static AkriMqttException ExchangeTimeout(TimeSpan exchangeTimeout)
        {
            return new AkriMqttException($"The exchange did not complete within its timeout of {exchangeTimeout}.")
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = false,
                TimeoutName = ExchangeTimeoutName,
                TimeoutValue = exchangeTimeout,
            };
        }

        internal static AkriMqttException LivenessTimeout(TimeSpan livenessInterval)
        {
            return new AkriMqttException($"Nothing was heard from the peer for 3 × the liveness interval of {livenessInterval}.")
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = false,
                TimeoutName = LivenessIntervalName,
                TimeoutValue = livenessInterval,
            };
        }

        // Unresponsive received: the peer heard nothing from this side.
        internal static AkriMqttException Unresponsive(string? message)
        {
            return new AkriMqttException(message ?? "The peer heard nothing from this side for 3 × the liveness interval.")
            {
                Kind = AkriMqttErrorKind.Timeout,
                IsShallow = false,
                IsRemote = true,
                TimeoutName = LivenessIntervalName,
            };
        }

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

        internal static AkriMqttException UnknownStatus(int code, string? message)
        {
            return new AkriMqttException($"The peer ended the exchange with unrecognized status {code}: {message}")
            {
                Kind = AkriMqttErrorKind.UnknownError,
                IsShallow = false,
                IsRemote = true,
            };
        }

        internal static AkriMqttException SessionLost(MqttClientDisconnectedEventArgs args)
        {
            string message = $"The MQTT session was lost ({args.Reason}).";
            return new AkriMqttException(message, args.Exception!)
            {
                Kind = AkriMqttErrorKind.MqttError,
                IsShallow = false,
                IsRemote = false,
            };
        }
    }
}
