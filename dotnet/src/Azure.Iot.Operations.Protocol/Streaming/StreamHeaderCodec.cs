// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.RPC;

namespace Azure.Iot.Operations.Protocol.Streaming
{
    internal enum StreamForm
    {
        Data,
        Last,
        Alive,
        Status,
    }

    internal sealed record StatusReply(int Code, uint Index, string? Message, Dictionary<string, string>? Properties = null);

    internal sealed class StreamPacket<T>
        where T : class
    {
        internal required MqttApplicationMessage Message { get; init; }

        internal required Guid CorrelationId { get; init; }

        // Null when __stream is missing or unreadable.
        internal StreamForm? Form { get; init; }

        internal uint Index { get; init; }

        internal uint? Timeout { get; init; }

        internal uint? Liveness { get; init; }

        // Request direction only; null when missing or not a valid topic.
        internal string? ResponseTopic { get; init; }

        internal HybridLogicalClock? Timestamp { get; init; }

        internal int Status { get; init; }

        internal T? Payload { get; init; }

        // The reply to a message that breaks the wire contract; null when the message is valid.
        internal StatusReply? Violation { get; init; }

        internal StreamMessageMetadata Metadata => new() { Index = Index, Timestamp = Timestamp, UserData = StreamHeaderCodec.UserData(Message) };
    }

    internal static class StreamHeaderCodec
    {
        internal const int BadRequest = 400;
        internal const int Unresponsive = 408;
        internal const int Incomplete = 412;
        internal const int UnsupportedMediaType = 415;
        internal const int Overflow = 429;
        internal const int Canceled = 499;
        internal const int Failed = 500;
        internal const int Busy = 503;
        internal const int VersionNotSupported = 505;

        internal const string Partition = "$partition";

        internal static readonly TimeSpan DefaultExchangeTimeout = TimeSpan.FromSeconds(10);

        // The longest a TimeProvider timer can wait (uint.MaxValue - 1 ms, in whole seconds). Exchange timeouts, liveness intervals
        // and the timers derived from them are limited to it.
        internal static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(4_294_967);

        internal static TimeSpan Limit(TimeSpan duration) => duration < MaxDuration ? duration : MaxDuration;

        private const int MajorProtocolVersion = 1;
        private const string ProtocolVersionValue = "1.0";
        private const string LastWord = "last";
        private const string AliveWord = "alive";

        internal static StreamPacket<T>? Decode<T>(MqttApplicationMessage message, bool fromInvoker, IPayloadSerializer serializer)
            where T : class
        {
            if (message.CorrelationData == null || !GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? correlationId))
            {
                return null;
            }

            string? stream = Property(message, AkriSystemProperties.Stream);
            bool parsed = TryParse(stream, out StreamForm form, out uint index, out uint? timeout, out uint? liveness);
            string? responseTopic = fromInvoker && MqttTopicProcessor.IsValidReplacement(message.ResponseTopic) ? message.ResponseTopic : null;
            HybridLogicalClock? timestamp = null;
            int status = 0;
            T? payload = null;

            StatusReply? violation = Validate();
            if (violation == null && form == StreamForm.Data)
            {
                try
                {
                    payload = serializer.FromBytes<T>(message.Payload, message.ContentType, message.PayloadFormatIndicator);
                }
                catch (AkriMqttException ex) when (ex.Kind == AkriMqttErrorKind.HeaderInvalid)
                {
                    violation = HeaderViolation(UnsupportedMediaType, index, ex.Message, ex.HeaderName, ex.HeaderValue);
                }
                catch (Exception ex)
                {
                    violation = new StatusReply(BadRequest, index, ex.Message);
                }
            }

            return new StreamPacket<T>
            {
                Message = message,
                CorrelationId = correlationId!.Value,
                Form = parsed ? form : null,
                Index = index,
                Timeout = timeout,
                Liveness = liveness,
                ResponseTopic = responseTopic,
                Timestamp = timestamp,
                Status = status,
                Payload = payload,
                Violation = violation,
            };

            StatusReply? Validate()
            {
                if (fromInvoker && responseTopic == null)
                {
                    return HeaderViolation(BadRequest, index, "Missing or invalid response topic.", "Response Topic", message.ResponseTopic);
                }

                string? version = Property(message, AkriSystemProperties.ProtocolVersion);
                if (version == null
                    || !ProtocolVersion.TryParseProtocolVersion(version, out ProtocolVersion? protocolVersion)
                    || protocolVersion!.MajorVersion != MajorProtocolVersion)
                {
                    Dictionary<string, string> properties = new() { [AkriSystemProperties.SupportedMajorProtocolVersions] = ProtocolVersion.ToString([MajorProtocolVersion]) };
                    if (version != null)
                    {
                        properties[AkriSystemProperties.RequestedProtocolVersion] = version;
                    }

                    return new StatusReply(VersionNotSupported, index, $"Unsupported streaming protocol version '{version}'.", properties);
                }

                if (!parsed)
                {
                    return HeaderViolation(BadRequest, 0, $"Missing or malformed {AkriSystemProperties.Stream}.", AkriSystemProperties.Stream, stream);
                }

                if (message.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtLeastOnce)
                {
                    return HeaderViolation(BadRequest, index, "Stream messages must be published at QoS 1.", "QoS", ((int)message.QualityOfServiceLevel).ToString(CultureInfo.InvariantCulture));
                }

                if (fromInvoker != (timeout != null) || timeout == 0 || liveness == 0)
                {
                    return HeaderViolation(BadRequest, index, "Missing, unexpected or zero timeout or liveness field.", AkriSystemProperties.Stream, stream);
                }

                if (form == StreamForm.Status)
                {
                    string? code = Property(message, AkriSystemProperties.Status);
                    if (!TryParseUInt(code, out uint statusCode) || statusCode > int.MaxValue)
                    {
                        return HeaderViolation(BadRequest, index, $"Missing or invalid {AkriSystemProperties.Status}.", AkriSystemProperties.Status, code);
                    }

                    status = (int)statusCode;
                }
                else
                {
                    string? encoded = Property(message, AkriSystemProperties.Timestamp);
                    try
                    {
                        timestamp = encoded == null ? null : HybridLogicalClock.DecodeFromString(AkriSystemProperties.Timestamp, encoded);
                    }
                    catch (AkriMqttException)
                    {
                    }

                    if (timestamp == null)
                    {
                        return HeaderViolation(BadRequest, index, $"Missing or invalid {AkriSystemProperties.Timestamp}.", AkriSystemProperties.Timestamp, encoded);
                    }
                }

                return form != StreamForm.Data && !message.Payload.IsEmpty
                    ? new StatusReply(BadRequest, index, "Control and status messages carry no payload.")
                    : null;
            }
        }

        internal static MqttApplicationMessage Create(string topic, byte[] correlationData, string stream, uint expirySeconds)
        {
            MqttApplicationMessage message = new(topic, MqttQualityOfServiceLevel.AtLeastOnce)
            {
                CorrelationData = correlationData,
                MessageExpiryInterval = expirySeconds,
            };

            message.AddUserProperty(AkriSystemProperties.ProtocolVersion, ProtocolVersionValue);
            message.AddUserProperty(AkriSystemProperties.Stream, stream);
            return message;
        }

        internal static string Data(uint index, uint? timeout, uint? liveness) => Format($"d:{index}", timeout, liveness);

        internal static string Control(uint count, bool last, uint? timeout, uint? liveness) => Format($"c:{count}:{(last ? LastWord : AliveWord)}", timeout, liveness);

        internal static string Status(uint index, uint? timeout, uint? liveness) => Format($"s:{index}", timeout, liveness);

        internal static void AddRequestProperties(MqttApplicationMessage message, string responseTopic, string clientId)
        {
            message.ResponseTopic = responseTopic;
            message.AddUserProperty(Partition, clientId);
            message.AddUserProperty(AkriSystemProperties.SourceId, clientId);
        }

        internal static void AddPayload(MqttApplicationMessage message, SerializedPayloadContext payload, Dictionary<string, string> userData)
        {
            message.Payload = payload.SerializedPayload;
            message.ContentType = payload.ContentType;
            message.PayloadFormatIndicator = (MqttPayloadFormatIndicator)payload.PayloadFormatIndicator;
            AddUserProperties(message, userData);
        }

        internal static void AddStatus(MqttApplicationMessage message, StatusReply reply)
        {
            message.AddUserProperty(AkriSystemProperties.Status, reply.Code.ToString(CultureInfo.InvariantCulture));
            if (reply.Message != null)
            {
                message.AddUserProperty(AkriSystemProperties.StatusMessage, reply.Message);
            }

            if (reply.Properties != null)
            {
                foreach (KeyValuePair<string, string> property in reply.Properties)
                {
                    message.AddUserProperty(property.Key, property.Value);
                }
            }
        }

        internal static void AddUserProperties(MqttApplicationMessage message, Dictionary<string, string> userData)
        {
            ThrowIfReserved(userData);
            foreach (KeyValuePair<string, string> property in userData)
            {
                message.AddUserProperty(property.Key, property.Value);
            }
        }

        internal static void ThrowIfReserved(Dictionary<string, string> userData)
        {
            foreach (KeyValuePair<string, string> property in userData)
            {
                if (IsReserved(property.Key))
                {
                    throw AkriMqttException.GetArgumentInvalidException(null, property.Key, property.Value, $"User property name '{property.Key}' is reserved: names starting with '__' or '$' belong to the protocol and the broker.");
                }
            }
        }

        // The properties an application set on a received message.
        internal static Dictionary<string, string> UserData(MqttApplicationMessage message)
        {
            Dictionary<string, string> userData = [];
            foreach (MqttUserProperty property in message.UserProperties ?? [])
            {
                if (!IsReserved(property.Name))
                {
                    userData[property.Name] = property.Value;
                }
            }

            return userData;
        }

        internal static string? Property(MqttApplicationMessage message, string name)
        {
            return message.UserProperties?.TryGetProperty(name, out string? value) == true ? value : null;
        }

        // Rounds a duration up to whole seconds, never 0, as message expiry and timeout_length require.
        internal static uint WholeSeconds(TimeSpan duration)
        {
            return (uint)Math.Max(1, Math.Ceiling(duration.TotalSeconds));
        }

        internal static StatusReply FailedReply(AkriMqttException error)
        {
            Dictionary<string, string>? properties = null;
            if (error is StreamingApplicationException application)
            {
                properties = new() { [ExtendedResponse<object>.ApplicationErrorCodeUserDataKey] = application.ErrorCode };
                if (application.ErrorPayload != null)
                {
                    properties[ExtendedResponse<object>.ApplicationErrorPayloadUserDataKey] = application.ErrorPayload;
                }
            }

            return new StatusReply(Failed, 0, error.Message, properties);
        }

        internal static StatusReply HeaderViolation(int code, uint index, string message, string? name, string? value)
        {
            Dictionary<string, string> properties = [];
            if (name != null)
            {
                properties[AkriSystemProperties.InvalidPropertyName] = name;
                if (value != null)
                {
                    properties[AkriSystemProperties.InvalidPropertyValue] = value;
                }
            }

            return new StatusReply(code, index, message, properties);
        }

        private static string Format(string head, uint? timeout, uint? liveness)
        {
            return timeout == null ? head : liveness == null ? $"{head}:{timeout}" : $"{head}:{timeout}:{liveness}";
        }

        // Sets its outputs only when the whole value parses, so an unreadable value reports index 0.
        private static bool TryParse(string? value, out StreamForm form, out uint index, out uint? timeout, out uint? liveness)
        {
            form = default;
            index = 0;
            timeout = null;
            liveness = null;
            string[] fields = value?.Split(':') ?? [];
            int next = fields.Length > 2 && fields[0] == "c" && fields[2] is LastWord or AliveWord ? 3 : 2;
            StreamForm? parsedForm = fields.Length == 0 ? null : fields[0] switch
            {
                "d" => StreamForm.Data,
                "s" => StreamForm.Status,
                "c" when next == 3 => fields[2] == LastWord ? StreamForm.Last : StreamForm.Alive,
                _ => null,
            };

            uint parsedTimeout = 0;
            uint parsedLiveness = 0;
            if (parsedForm == null
                || fields.Length < next
                || fields.Length > next + 2
                || !TryParseUInt(fields[1], out uint parsedIndex)
                || (fields.Length > next && !TryParseUInt(fields[next], out parsedTimeout))
                || (fields.Length > next + 1 && !TryParseUInt(fields[next + 1], out parsedLiveness)))
            {
                return false;
            }

            form = parsedForm.Value;
            index = parsedIndex;
            timeout = fields.Length > next ? parsedTimeout : null;
            liveness = fields.Length > next + 1 ? parsedLiveness : null;
            return true;
        }

        // Canonical <uint>: decimal digits only, no sign or spaces, and no leading zeros except "0" itself.
        private static bool TryParseUInt(string? value, out uint result)
        {
            result = 0;
            return value != null
                && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result)
                && (value.Length == 1 || value[0] != '0');
        }

        private static bool IsReserved(string name)
        {
            return name.StartsWith(AkriSystemProperties.ReservedPrefix, StringComparison.Ordinal) || name.StartsWith('$');
        }
    }
}
