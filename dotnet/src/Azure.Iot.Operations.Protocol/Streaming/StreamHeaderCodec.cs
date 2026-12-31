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
        First,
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

        // The stream's producer; empty for a status, which belongs to no stream.
        internal Guid ProducerId { get; init; }

        // On first only.
        internal uint? Timeout { get; init; }

        internal uint? Liveness { get; init; }

        // Request direction only; null when missing or not a valid topic.
        internal string? ResponseTopic { get; init; }

        // Null when the message carries none.
        internal HybridLogicalClock? Timestamp { get; init; }

        internal int Status { get; init; }

        internal T? Payload { get; init; }

        // The reply to a message that breaks the wire contract; null when the message is valid.
        internal StatusReply? Violation { get; init; }

        internal StreamMessageMetadata Metadata => new()
        {
            Index = Index,
            Timestamp = Timestamp,
            ContentType = Message.ContentType,
            PayloadFormatIndicator = Message.PayloadFormatIndicator,
            UserData = StreamHeaderCodec.GetUserData(Message),
        };
    }

    internal static class StreamHeaderCodec
    {
        internal const int BadRequest = 400;
        internal const int Unresponsive = 408;
        internal const int Conflict = 409;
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

        // A configured duration, rounded up to whole seconds. Checked before rounding, which overflows for TimeSpan.MaxValue.
        internal static TimeSpan ValidateAndRoundUp(TimeSpan duration, string name, string commandName)
        {
            return duration > TimeSpan.Zero && duration <= MaxDuration
                ? TimeSpan.FromSeconds(Math.Ceiling(duration.TotalSeconds))
                : throw AkriMqttException.GetArgumentInvalidException(commandName, name, duration, $"{name} must be positive and at most {MaxDuration.TotalSeconds} seconds");
        }

        internal static TimeSpan CapToMaxDuration(TimeSpan duration) => duration < MaxDuration ? duration : MaxDuration;

        private const int MajorProtocolVersion = 1;
        private const string ProtocolVersionValue = "1.0";
        private const string FirstWord = "first";
        private const string LastWord = "last";
        private const string AliveWord = "alive";

        internal static StreamPacket<T>? Decode<T>(MqttApplicationMessage message, bool fromInvoker, IPayloadSerializer serializer)
            where T : class
        {
            if (message.CorrelationData == null || !GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? correlationId))
            {
                return null;
            }

            string? stream = GetProperty(message, AkriSystemProperties.Stream);
            StreamHeader? header = Parse(stream);

            // An unreadable __stream reports index 0.
            uint index = header?.Index ?? 0;
            string? responseTopic = fromInvoker && MqttTopicProcessor.IsValidReplacement(message.ResponseTopic) ? message.ResponseTopic : null;
            HybridLogicalClock? timestamp = null;
            int status = 0;
            T? payload = null;

            StatusReply? violation = ParseAndValidate();
            if (violation == null && header!.Form == StreamForm.Data)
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
                Form = header?.Form,
                Index = index,
                ProducerId = header?.ProducerId ?? Guid.Empty,
                Timeout = header?.Timeout,
                Liveness = header?.Liveness,
                ResponseTopic = responseTopic,
                Timestamp = timestamp,
                Status = status,
                Payload = payload,
                Violation = violation,
            };

            StatusReply? ParseAndValidate()
            {
                if (fromInvoker && responseTopic == null)
                {
                    return HeaderViolation(BadRequest, index, "Missing or invalid response topic.", "Response Topic", message.ResponseTopic);
                }

                string? version = GetProperty(message, AkriSystemProperties.ProtocolVersion);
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

                if (header == null)
                {
                    return HeaderViolation(BadRequest, 0, $"Missing or malformed {AkriSystemProperties.Stream}.", AkriSystemProperties.Stream, stream);
                }

                if (message.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtLeastOnce)
                {
                    return HeaderViolation(BadRequest, index, "Stream messages must be published at QoS 1.", "QoS", ((int)message.QualityOfServiceLevel).ToString(CultureInfo.InvariantCulture));
                }

                if (header.Form == StreamForm.First && !fromInvoker)
                {
                    return HeaderViolation(BadRequest, index, "Only an invoker begins an exchange.", AkriSystemProperties.Stream, stream);
                }

                if (header.Form == StreamForm.Status)
                {
                    string? code = GetProperty(message, AkriSystemProperties.Status);
                    if (!TryParseUInt(code, out uint statusCode) || statusCode > int.MaxValue)
                    {
                        return HeaderViolation(BadRequest, index, $"Missing or invalid {AkriSystemProperties.Status}.", AkriSystemProperties.Status, code);
                    }

                    status = (int)statusCode;
                }
                else if (GetProperty(message, AkriSystemProperties.Timestamp) is string encoded)
                {
                    try
                    {
                        timestamp = HybridLogicalClock.DecodeFromString(AkriSystemProperties.Timestamp, encoded);
                    }
                    catch (AkriMqttException)
                    {
                        return HeaderViolation(BadRequest, index, $"Invalid {AkriSystemProperties.Timestamp}.", AkriSystemProperties.Timestamp, encoded);
                    }
                }

                return header.Form != StreamForm.Data && !message.Payload.IsEmpty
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

        internal static string FormatFirst(Guid producerId, uint timeout, uint? liveness) => $"c:0:{FirstWord}:{producerId}:{timeout}{(liveness == null ? null : $":{liveness}")}";

        internal static string FormatData(uint index, Guid producerId) => $"d:{index}:{producerId}";

        internal static string FormatControl(uint count, bool last, Guid producerId) => $"c:{count}:{(last ? LastWord : AliveWord)}:{producerId}";

        internal static string FormatStatus(uint index) => $"s:{index}";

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
        internal static Dictionary<string, string> GetUserData(MqttApplicationMessage message)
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

        internal static string? GetProperty(MqttApplicationMessage message, string name)
        {
            return message.UserProperties?.TryGetProperty(name, out string? value) == true ? value : null;
        }

        // Rounds a duration up to whole seconds, never 0, as message expiry and timeout_length require.
        internal static uint ToWholeSeconds(TimeSpan duration)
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

        // Null when the value does not follow the format.
        private static StreamHeader? Parse(string? value)
        {
            uint liveness = 0;
            return value?.Split(':') switch
            {
                ["d", string index, string id] when TryParseUInt(index, out uint i) && TryParseGuid(id, out Guid producer) => new(StreamForm.Data, i, producer),
                ["c", "0", FirstWord, string id, string timeout, .. string[] rest] when TryParseGuid(id, out Guid producer)
                    && TryParseUInt(timeout, out uint t) && t > 0
                    && (rest.Length == 0 || (rest.Length == 1 && TryParseUInt(rest[0], out liveness) && liveness > 0))
                    => new(StreamForm.First, 0, producer, t, rest.Length == 0 ? null : liveness),
                ["c", string count, LastWord or AliveWord, string id] fields when TryParseUInt(count, out uint n) && TryParseGuid(id, out Guid producer)
                    => new(fields[2] == LastWord ? StreamForm.Last : StreamForm.Alive, n, producer),
                ["s", string index] when TryParseUInt(index, out uint i) => new(StreamForm.Status, i),
                _ => null,
            };
        }

        // Canonical <guid>: 36 characters, hyphenated, lowercase.
        private static bool TryParseGuid(string value, out Guid result)
        {
            return Guid.TryParseExact(value, "D", out result) && value == result.ToString();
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

        private sealed record StreamHeader(StreamForm Form, uint Index, Guid ProducerId = default, uint? Timeout = null, uint? Liveness = null);
    }
}
