// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Models;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// The three mutually exclusive forms of a <c>__stream</c> value (ADR 25): data (<c>d</c>), control (<c>c</c>), and status (<c>s</c>).
    /// </summary>
    internal enum StreamPacketKind
    {
        Data,
        Control,
        Status,
    }

    /// <summary>
    /// The only control command words defined by ADR 25.
    /// </summary>
    internal enum StreamControlWord
    {
        Last,
        Alive,
    }

    /// <summary>
    /// A parsed (or to-be-encoded) <c>__stream</c> value.
    /// </summary>
    /// <param name="Kind">The tagged form.</param>
    /// <param name="Index">The message index (its meaning depends on <paramref name="Kind"/>).</param>
    /// <param name="ControlWord">The control command word; set only for <see cref="StreamPacketKind.Control"/>.</param>
    /// <param name="TimeoutSeconds">The invoker's remaining exchange timeout; request direction only.</param>
    /// <param name="LivenessIntervalSeconds">The invoker's liveness interval; request direction only, and only after a timeout.</param>
    internal readonly record struct StreamHeader(
        StreamPacketKind Kind,
        uint Index,
        StreamControlWord? ControlWord = null,
        uint? TimeoutSeconds = null,
        uint? LivenessIntervalSeconds = null)
    {
        public static StreamHeader ForData(uint index, uint? timeoutSeconds = null, uint? livenessIntervalSeconds = null) =>
            new(StreamPacketKind.Data, index, null, timeoutSeconds, livenessIntervalSeconds);

        public static StreamHeader ForControl(uint index, StreamControlWord controlWord, uint? timeoutSeconds = null, uint? livenessIntervalSeconds = null) =>
            new(StreamPacketKind.Control, index, controlWord, timeoutSeconds, livenessIntervalSeconds);

        public static StreamHeader ForStatus(uint index, uint? timeoutSeconds = null, uint? livenessIntervalSeconds = null) =>
            new(StreamPacketKind.Status, index, null, timeoutSeconds, livenessIntervalSeconds);
    }

    /// <summary>
    /// <c>__stat</c> codes used on streaming status messages (ADR 25, Table 2).
    /// </summary>
    internal static class StreamStatusCode
    {
        internal const uint BadRequest = 400;
        internal const uint Unresponsive = 408;
        internal const uint Incomplete = 412;
        internal const uint UnsupportedMediaType = 415;
        internal const uint Overflow = 429;
        internal const uint Canceled = 499;
        internal const uint Failed = 500;
        internal const uint VersionNotSupported = 505;
    }

    /// <summary>
    /// Describes a protocol violation detected on a received streaming message, and everything needed to answer it with a status message.
    /// </summary>
    /// <param name="StatusCode">The wire status code: <c>400</c>, <c>415</c>, or <c>505</c>.</param>
    /// <param name="ReferenceIndex">The offending message's index, for the reply's <c>s:&lt;index&gt;</c>; <c>0</c> when unreadable.</param>
    /// <param name="StatusMessage">A human-readable description, for <c>__stMsg</c>.</param>
    /// <param name="InvalidPropertyName">For <c>__propName</c>, when a specific property is missing or invalid.</param>
    /// <param name="InvalidPropertyValue">For <c>__propVal</c>, when a specific property value is invalid.</param>
    /// <param name="SupportedMajorProtocolVersions">For <c>__supProtMajVer</c>, on a <c>505</c>.</param>
    /// <param name="RequestedProtocolVersion">For <c>__requestProtVer</c>, on a <c>505</c> (empty when the version was missing).</param>
    internal sealed record StreamProtocolViolation(
        uint StatusCode,
        uint ReferenceIndex,
        string StatusMessage,
        string? InvalidPropertyName = null,
        string? InvalidPropertyValue = null,
        string? SupportedMajorProtocolVersions = null,
        string? RequestedProtocolVersion = null);

    /// <summary>
    /// A received streaming message that passed wire validation.
    /// </summary>
    internal sealed class StreamIncomingPacket
    {
        public required Guid CorrelationId { get; init; }

        public required StreamHeader Header { get; init; }

        public required string ProtocolVersion { get; init; }

        /// <summary>The producer's HLC timestamp; always set on data and control messages, null on status messages.</summary>
        public HybridLogicalClock? Timestamp { get; init; }

        /// <summary>The <c>__stat</c> value; set only on status messages.</summary>
        public uint? StatusCode { get; init; }

        public string? StatusMessage { get; init; }

        public string? Partition { get; init; }

        public string? ResponseTopic { get; init; }

        public string? SourceId { get; init; }

        public string? ContentType { get; init; }

        public MqttPayloadFormatIndicator PayloadFormatIndicator { get; init; }

        public ReadOnlySequence<byte> Payload { get; init; } = ReadOnlySequence<byte>.Empty;

        /// <summary>
        /// Application user properties: the entry's message metadata on a data message, or the cancellation reason on a <c>499</c> status.
        /// Empty on every other message.
        /// </summary>
        public IReadOnlyDictionary<string, string> ApplicationUserProperties { get; init; } = new Dictionary<string, string>();

        /// <summary>The ADR 21 <c>AppErrCode</c>; extracted only from a <c>500</c> status.</summary>
        public string? ApplicationErrorCode { get; init; }

        /// <summary>The ADR 21 <c>AppErrPayload</c>; extracted only from a <c>500</c> status.</summary>
        public string? ApplicationErrorPayload { get; init; }
    }

    internal enum StreamPacketDisposition
    {
        /// <summary>The message is well formed for its direction.</summary>
        Valid,

        /// <summary>
        /// The message does not participate in any exchange — it has unusable correlation data or response topic, or it has an
        /// unknown correlation and cannot begin an exchange — so acknowledge and discard it without answering.
        /// </summary>
        DiscardSilently,

        /// <summary>The message breaks the wire contract; answer with a status built from <see cref="StreamPacketValidationResult.Violation"/>.</summary>
        ProtocolViolation,
    }

    /// <summary>
    /// The outcome of <see cref="StreamHeaderCodec.ValidateIncomingPacket"/>.
    /// </summary>
    internal sealed class StreamPacketValidationResult
    {
        private StreamPacketValidationResult(StreamPacketDisposition disposition, Guid? correlationId, StreamHeader? parsedHeader, StreamIncomingPacket? packet, StreamProtocolViolation? violation)
        {
            Disposition = disposition;
            CorrelationId = correlationId;
            ParsedHeader = parsedHeader;
            Packet = packet;
            Violation = violation;
        }

        public StreamPacketDisposition Disposition { get; }

        /// <summary>The parsed correlation; set unless the message was discarded for unusable correlation data.</summary>
        public Guid? CorrelationId { get; }

        /// <summary>
        /// The message's <c>__stream</c> value, whenever it parsed for the message's direction — including on a protocol
        /// violation or a discard caused by another property — so callers have header context when it is available.
        /// </summary>
        public StreamHeader? ParsedHeader { get; }

        public StreamIncomingPacket? Packet { get; }

        public StreamProtocolViolation? Violation { get; }

        [MemberNotNullWhen(true, nameof(Packet))]
        public bool IsValid => Disposition == StreamPacketDisposition.Valid;

        [MemberNotNullWhen(true, nameof(Violation))]
        public bool IsProtocolViolation => Disposition == StreamPacketDisposition.ProtocolViolation;

        internal static StreamPacketValidationResult Valid(StreamIncomingPacket packet) =>
            new(StreamPacketDisposition.Valid, packet.CorrelationId, packet.Header, packet, null);

        internal static StreamPacketValidationResult Discard(Guid? correlationId, StreamHeader? parsedHeader) =>
            new(StreamPacketDisposition.DiscardSilently, correlationId, parsedHeader, null, null);

        internal static StreamPacketValidationResult Violated(Guid correlationId, StreamHeader? parsedHeader, StreamProtocolViolation violation) =>
            new(StreamPacketDisposition.ProtocolViolation, correlationId, parsedHeader, null, violation);
    }

    /// <summary>
    /// Where one side's messages for an exchange go: the topic it produces on and the correlation, plus, on the request
    /// direction, the response topic, <c>$partition</c>, and optional <c>__srcId</c>.
    /// </summary>
    internal sealed record StreamRoute(string Topic, Guid CorrelationId, string? ResponseTopic = null, string? Partition = null, string? SourceId = null);

    /// <summary>
    /// A status message to send.
    /// </summary>
    /// <param name="StatusCode">The <c>__stat</c> value.</param>
    /// <param name="ReferenceIndex">For a status about a received message, that message's index; <c>0</c> for the whole exchange.</param>
    /// <param name="StatusMessage">An optional <c>__stMsg</c>; defaults to the violation's message.</param>
    /// <param name="UserProperties">The reason for a cancellation; on a <c>499</c> status only.</param>
    /// <param name="Violation">The diagnostics of a protocol violation being reported.</param>
    /// <param name="ApplicationErrorCode">ADR 21 <c>AppErrCode</c>; on a <c>500</c> status only.</param>
    /// <param name="ApplicationErrorPayload">ADR 21 <c>AppErrPayload</c>; on a <c>500</c> status only.</param>
    internal sealed record OutboundStatus(
        uint StatusCode,
        uint ReferenceIndex = 0,
        string? StatusMessage = null,
        IReadOnlyDictionary<string, string>? UserProperties = null,
        StreamProtocolViolation? Violation = null,
        string? ApplicationErrorCode = null,
        string? ApplicationErrorPayload = null)
    {
        public static OutboundStatus For(StreamProtocolViolation violation) => new(violation.StatusCode, violation.ReferenceIndex, Violation: violation);
    }

    /// <summary>
    /// Wire codec for ADR 25 RPC streaming: canonical <c>&lt;uint&gt;</c> parsing, the <c>__stream</c> user property,
    /// expiry and timeout arithmetic, incoming packet validation, and outgoing message construction.
    /// </summary>
    internal static class StreamHeaderCodec
    {
        public const string StreamPropertyName = AkriSystemProperties.Stream;

        public const string PartitionPropertyName = "$partition";

        public const string ApplicationErrorCodePropertyName = "AppErrCode";

        public const string ApplicationErrorPayloadPropertyName = "AppErrPayload";

        public const string ResponseTopicPropertyName = "ResponseTopic";

        private const string ProtocolReservedPrefix = "__";

        private const string BrokerReservedPrefix = "$";

        private const string LastWord = "last";

        private const string AliveWord = "alive";

        private const string CanceledStatusText = "499";

        /// <summary>
        /// Parses an ADR 25 <c>&lt;uint&gt;</c>: decimal digits only, no sign or whitespace, no leading zeros (except <c>"0"</c>),
        /// and at most <see cref="uint.MaxValue"/>.
        /// </summary>
        public static bool TryParseCanonicalUInt32(string? text, out uint value)
        {
            if (uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && (text!.Length == 1 || text[0] != '0'))
            {
                return true;
            }

            value = 0;
            return false;
        }

        public static string FormatStreamHeader(StreamHeader header)
        {
            StringBuilder builder = new();
            builder.Append(header.Kind switch
            {
                StreamPacketKind.Data => "d:",
                StreamPacketKind.Control => "c:",
                _ => "s:",
            });
            builder.Append(header.Index.ToString(CultureInfo.InvariantCulture));
            if (header.ControlWord is StreamControlWord word)
            {
                builder.Append(':').Append(word == StreamControlWord.Last ? LastWord : AliveWord);
            }

            if (header.TimeoutSeconds is uint timeout)
            {
                builder.Append(':').Append(timeout.ToString(CultureInfo.InvariantCulture));
                if (header.LivenessIntervalSeconds is uint liveness)
                {
                    builder.Append(':').Append(liveness.ToString(CultureInfo.InvariantCulture));
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// Parses a <c>__stream</c> value and applies the direction rules: request-direction values must carry a
        /// <c>timeout_length</c> of at least 1 and, when present, a <c>liveness_interval</c> of at least 1; response-direction
        /// values must carry neither.
        /// </summary>
        public static bool TryParseStreamHeader(string? value, bool isRequestDirection, out StreamHeader header, [NotNullWhen(false)] out string? error)
        {
            header = default;
            if (string.IsNullOrEmpty(value))
            {
                error = $"The {StreamPropertyName} property is missing or empty.";
                return false;
            }

            string[] parts = value.Split(':');
            if (parts.Length < 2)
            {
                error = $"The {StreamPropertyName} value '{value}' has too few segments.";
                return false;
            }

            StreamPacketKind kind;
            switch (parts[0])
            {
                case "d":
                    kind = StreamPacketKind.Data;
                    break;
                case "c":
                    kind = StreamPacketKind.Control;
                    break;
                case "s":
                    kind = StreamPacketKind.Status;
                    break;
                default:
                    error = $"The {StreamPropertyName} value '{value}' has an unknown form tag '{parts[0]}'.";
                    return false;
            }

            if (!TryParseCanonicalUInt32(parts[1], out uint index))
            {
                error = $"The {StreamPropertyName} value '{value}' has a non-canonical message index '{parts[1]}'.";
                return false;
            }

            int next = 2;
            StreamControlWord? controlWord = null;
            if (kind == StreamPacketKind.Control)
            {
                if (parts.Length < 3)
                {
                    error = $"The {StreamPropertyName} value '{value}' is missing its control word.";
                    return false;
                }

                switch (parts[2])
                {
                    case LastWord:
                        controlWord = StreamControlWord.Last;
                        break;
                    case AliveWord:
                        controlWord = StreamControlWord.Alive;
                        break;
                    default:
                        error = $"The {StreamPropertyName} value '{value}' has an unknown control word '{parts[2]}'.";
                        return false;
                }

                next = 3;
            }

            int trailing = parts.Length - next;
            if (trailing > 2)
            {
                error = $"The {StreamPropertyName} value '{value}' has too many segments.";
                return false;
            }

            uint? timeout = null;
            uint? liveness = null;
            if (trailing >= 1)
            {
                if (!TryParseCanonicalUInt32(parts[next], out uint parsedTimeout))
                {
                    error = $"The {StreamPropertyName} value '{value}' has a non-canonical timeout length '{parts[next]}'.";
                    return false;
                }

                timeout = parsedTimeout;
            }

            if (trailing == 2)
            {
                if (!TryParseCanonicalUInt32(parts[next + 1], out uint parsedLiveness))
                {
                    error = $"The {StreamPropertyName} value '{value}' has a non-canonical liveness interval '{parts[next + 1]}'.";
                    return false;
                }

                liveness = parsedLiveness;
            }

            if (isRequestDirection)
            {
                if (timeout == null)
                {
                    error = $"The request-direction {StreamPropertyName} value '{value}' is missing its timeout length.";
                    return false;
                }

                if (timeout == 0)
                {
                    error = $"The request-direction {StreamPropertyName} value '{value}' has a timeout length of 0.";
                    return false;
                }

                if (liveness == 0)
                {
                    error = $"The request-direction {StreamPropertyName} value '{value}' has a liveness interval of 0.";
                    return false;
                }
            }
            else if (timeout != null)
            {
                error = $"The response-direction {StreamPropertyName} value '{value}' must not carry a timeout length or liveness interval.";
                return false;
            }

            header = new StreamHeader(kind, index, controlWord, timeout, liveness);
            error = null;
            return true;
        }

        /// <summary>
        /// Converts the exchange's remaining time to the <c>timeout_length</c> (and default expiry) in whole seconds, rounding up
        /// and never yielding 0. Returns false when the exchange budget has elapsed, in which case nothing may be sent.
        /// </summary>
        public static bool TryComputeRemainingTimeoutSeconds(TimeSpan remaining, out uint seconds)
        {
            if (remaining <= TimeSpan.Zero)
            {
                seconds = 0;
                return false;
            }

            double rounded = Math.Ceiling(remaining.TotalSeconds);
            seconds = rounded >= uint.MaxValue ? uint.MaxValue : Math.Max(1u, (uint)rounded);
            return true;
        }

        /// <summary>
        /// The message expiry for a data message: the user's manual expiry rounded up to whole seconds and capped at the
        /// remaining exchange timeout, or the remaining exchange timeout when unset. Control <c>last</c> and status messages
        /// always use <paramref name="remainingTimeoutSeconds"/>, and <c>alive</c> uses the liveness interval.
        /// </summary>
        public static uint ComputeDataMessageExpirySeconds(TimeSpan? manualExpiry, uint remainingTimeoutSeconds)
        {
            if (remainingTimeoutSeconds == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(remainingTimeoutSeconds), "The remaining exchange timeout must be at least 1 second.");
            }

            if (manualExpiry is not TimeSpan expiry)
            {
                return remainingTimeoutSeconds;
            }

            if (expiry <= TimeSpan.Zero)
            {
                throw AkriMqttException.GetConfigurationInvalidException("MessageExpiry", expiry, "The message expiry must have a positive value.");
            }

            if (expiry.TotalSeconds > uint.MaxValue)
            {
                throw AkriMqttException.GetConfigurationInvalidException("MessageExpiry", expiry, $"The message expiry cannot be larger than {uint.MaxValue} seconds.");
            }

            uint rounded = Math.Max(1u, (uint)Math.Ceiling(expiry.TotalSeconds));
            return Math.Min(rounded, remainingTimeoutSeconds);
        }

        /// <summary>
        /// Validates a received streaming message against the ADR 25 wire contract for its direction. The message expiry is
        /// deliberately not checked: the broker decrements it and may forward 0.
        /// </summary>
        /// <remarks>
        /// A message for an unknown correlation is validated only if it can begin (or, for <c>last</c> and <c>Canceled</c>,
        /// be answered as) an exchange at the executor: a data entry, a <c>last</c>, a <c>Canceled</c> (<c>499</c>) status, or a
        /// message whose <c>__stream</c> is missing or unreadable. Every other unknown-correlation message — any message at the
        /// invoker, and an <c>alive</c> or non-<c>499</c> status at the executor — is discarded, never answered with a status,
        /// however malformed it is.
        /// </remarks>
        /// <param name="message">The received message.</param>
        /// <param name="isRequestDirection">True when received on the command topic (by the executor).</param>
        /// <param name="isKnownCorrelation">True when the correlation matches existing exchange state (active or tombstone).</param>
        public static StreamPacketValidationResult ValidateIncomingPacket(MqttApplicationMessage message, bool isRequestDirection, bool isKnownCorrelation)
        {
            ArgumentNullException.ThrowIfNull(message);

            if (message.CorrelationData == null || !GuidExtensions.TryParseBytes(message.CorrelationData, out Guid? parsedCorrelation) || parsedCorrelation == null)
            {
                return StreamPacketValidationResult.Discard(null, null);
            }

            Guid correlationId = parsedCorrelation.Value;

            List<MqttUserProperty> userProperties = message.UserProperties ?? [];
            string? streamValue = GetFirst(userProperties, StreamPropertyName);
            string[] streamParts = streamValue?.Split(':') ?? [];
            bool isHeaderParsed = TryParseStreamHeader(streamValue, isRequestDirection, out StreamHeader header, out string? streamError);
            StreamHeader? parsedHeader = isHeaderParsed ? header : null;

            // An unknown correlation can begin an exchange only at the executor, and never from an alive or a status other than
            // Canceled. The form is read lexically, so this holds even when the rest of the message is malformed.
            if (!isKnownCorrelation
                && (!isRequestDirection
                    || streamParts is ["c", _, AliveWord, ..]
                    || (streamParts is ["s", _, ..] && GetFirst(userProperties, AkriSystemProperties.Status) != CanceledStatusText)
                    || string.IsNullOrEmpty(message.ResponseTopic)))
            {
                return StreamPacketValidationResult.Discard(correlationId, parsedHeader);
            }

            // The s:<index> of a status reply references the offending message; 0 when its index is unreadable.
            uint diagnosticIndex = streamParts.Length >= 2 && TryParseCanonicalUInt32(streamParts[1], out uint readIndex) ? readIndex : 0;

            StreamPacketValidationResult Violation(uint statusCode, uint referenceIndex, string statusMessage, string? propertyName = null, string? propertyValue = null) =>
                StreamPacketValidationResult.Violated(correlationId, parsedHeader, new StreamProtocolViolation(statusCode, referenceIndex, statusMessage, propertyName, propertyValue));

            if (message.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtLeastOnce)
            {
                return Violation(StreamStatusCode.BadRequest, diagnosticIndex, $"Streaming messages must be published at QoS 1, but this one was published at {message.QualityOfServiceLevel}.");
            }

            // Unlike vanilla RPC, a missing version is not taken as 1.0.
            string? protocolVersion = GetFirst(userProperties, AkriSystemProperties.ProtocolVersion);
            if (string.IsNullOrEmpty(protocolVersion)
                || !ProtocolVersion.TryParseProtocolVersion(protocolVersion, out ProtocolVersion? parsedVersion)
                || parsedVersion == null
                || Array.IndexOf(StreamingVersion.SupportedMajorVersions, parsedVersion.MajorVersion) < 0)
            {
                bool isVersionMissing = string.IsNullOrEmpty(protocolVersion);
                return StreamPacketValidationResult.Violated(correlationId, parsedHeader, new StreamProtocolViolation(
                    StreamStatusCode.VersionNotSupported,
                    diagnosticIndex,
                    isVersionMissing
                        ? $"The streaming protocol version ({AkriSystemProperties.ProtocolVersion}) is missing."
                        : $"Unsupported streaming protocol version ({AkriSystemProperties.ProtocolVersion}) value provided: {protocolVersion}.",
                    AkriSystemProperties.ProtocolVersion,
                    isVersionMissing ? null : protocolVersion,
                    ProtocolVersion.ToString(StreamingVersion.SupportedMajorVersions),
                    protocolVersion ?? string.Empty));
            }

            if (!isHeaderParsed)
            {
                return Violation(StreamStatusCode.BadRequest, diagnosticIndex, streamError!, StreamPropertyName, streamValue);
            }

            uint index = header.Index;
            string? partition = GetFirst(userProperties, PartitionPropertyName);
            if (isRequestDirection)
            {
                if (string.IsNullOrEmpty(message.ResponseTopic))
                {
                    return Violation(StreamStatusCode.BadRequest, index, "A request-direction streaming message must carry a response topic.", ResponseTopicPropertyName);
                }

                if (string.IsNullOrEmpty(partition))
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"A request-direction streaming message must carry a non-empty {PartitionPropertyName} property.", PartitionPropertyName, partition);
                }
            }

            HybridLogicalClock? timestamp = null;
            if (header.Kind != StreamPacketKind.Status)
            {
                string? encodedTimestamp = GetFirst(userProperties, AkriSystemProperties.Timestamp);
                if (encodedTimestamp == null)
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"Data and control streaming messages must carry a {AkriSystemProperties.Timestamp} property.", AkriSystemProperties.Timestamp);
                }

                if (!TryDecodeTimestamp(encodedTimestamp, out timestamp))
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"The {AkriSystemProperties.Timestamp} property value '{encodedTimestamp}' is not a valid HLC timestamp.", AkriSystemProperties.Timestamp, encodedTimestamp);
                }
            }

            if (header.Kind != StreamPacketKind.Data)
            {
                string form = header.Kind == StreamPacketKind.Control ? "control" : "status";
                if (!message.Payload.IsEmpty)
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"A {form} streaming message must not carry a payload.");
                }

                if (!string.IsNullOrEmpty(message.ContentType))
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"A {form} streaming message must not carry a content type.", nameof(message.ContentType), message.ContentType);
                }

                if (message.PayloadFormatIndicator != MqttPayloadFormatIndicator.Unspecified)
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"A {form} streaming message must not carry a payload format indicator.", nameof(message.PayloadFormatIndicator), message.PayloadFormatIndicator.ToString());
                }
            }

            Dictionary<string, string> applicationProperties = new(StringComparer.Ordinal);
            string? firstApplicationProperty = null;
            foreach (MqttUserProperty property in userProperties)
            {
                if (IsApplicationUserPropertyName(property.Name) && applicationProperties.TryAdd(property.Name, property.Value))
                {
                    firstApplicationProperty ??= property.Name;
                }
            }

            uint? statusCode = null;
            string? statusMessage = null;
            string? applicationErrorCode = null;
            string? applicationErrorPayload = null;

            if (header.Kind == StreamPacketKind.Control && firstApplicationProperty != null)
            {
                return Violation(StreamStatusCode.BadRequest, index, $"A control streaming message must not carry application user properties, but it carries '{firstApplicationProperty}'.", firstApplicationProperty, applicationProperties[firstApplicationProperty]);
            }

            if (header.Kind == StreamPacketKind.Status)
            {
                string? encodedStatus = GetFirst(userProperties, AkriSystemProperties.Status);
                if (encodedStatus == null)
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"A status streaming message must carry a {AkriSystemProperties.Status} property.", AkriSystemProperties.Status);
                }

                if (!TryParseCanonicalUInt32(encodedStatus, out uint parsedStatus))
                {
                    return Violation(StreamStatusCode.BadRequest, index, $"The {AkriSystemProperties.Status} property value '{encodedStatus}' is not a canonical unsigned integer.", AkriSystemProperties.Status, encodedStatus);
                }

                statusCode = parsedStatus;
                statusMessage = GetFirst(userProperties, AkriSystemProperties.StatusMessage);

                if (parsedStatus == StreamStatusCode.Failed)
                {
                    applicationProperties.Remove(ApplicationErrorCodePropertyName, out applicationErrorCode);
                    applicationProperties.Remove(ApplicationErrorPayloadPropertyName, out applicationErrorPayload);

                    if (applicationErrorPayload != null && applicationErrorCode == null)
                    {
                        return Violation(StreamStatusCode.BadRequest, index, $"A {ApplicationErrorPayloadPropertyName} property requires a {ApplicationErrorCodePropertyName} property.", ApplicationErrorCodePropertyName);
                    }
                }

                if (parsedStatus != StreamStatusCode.Canceled)
                {
                    foreach (MqttUserProperty property in userProperties)
                    {
                        if (applicationProperties.TryGetValue(property.Name, out string? illegalValue))
                        {
                            return Violation(StreamStatusCode.BadRequest, index, $"A status streaming message with {AkriSystemProperties.Status} {parsedStatus} must not carry application user properties, but it carries '{property.Name}'.", property.Name, illegalValue);
                        }
                    }
                }
            }

            bool isData = header.Kind == StreamPacketKind.Data;
            return StreamPacketValidationResult.Valid(new StreamIncomingPacket
            {
                CorrelationId = correlationId,
                Header = header,
                ProtocolVersion = protocolVersion,
                Timestamp = timestamp,
                StatusCode = statusCode,
                StatusMessage = statusMessage,
                Partition = partition,
                ResponseTopic = message.ResponseTopic,
                SourceId = GetFirst(userProperties, AkriSystemProperties.SourceId),
                ContentType = isData ? message.ContentType : null,
                PayloadFormatIndicator = isData ? message.PayloadFormatIndicator : MqttPayloadFormatIndicator.Unspecified,
                Payload = isData ? message.Payload : ReadOnlySequence<byte>.Empty,
                ApplicationUserProperties = applicationProperties,
                ApplicationErrorCode = applicationErrorCode,
                ApplicationErrorPayload = applicationErrorPayload,
            });
        }

        /// <summary>
        /// Builds a data message: <c>__ts</c>, the payload with its content type and payload format indicator, and the entry's
        /// application user properties.
        /// </summary>
        public static MqttApplicationMessage CreateDataMessage(StreamRoute route, StreamHeader header, uint expirySeconds, HybridLogicalClock timestamp, SerializedPayloadContext payload, IReadOnlyDictionary<string, string>? userProperties)
        {
            MqttApplicationMessage message = CreateMessage(route, header, expirySeconds);
            message.AddUserProperty(AkriSystemProperties.Timestamp, timestamp.EncodeToString());
            message.Payload = payload.SerializedPayload;
            message.ContentType = payload.ContentType;
            message.PayloadFormatIndicator = payload.PayloadFormatIndicator;

            ValidateUserProperties(userProperties, null);
            foreach (KeyValuePair<string, string> property in userProperties ?? new Dictionary<string, string>())
            {
                message.AddUserProperty(property.Key, property.Value ?? string.Empty);
            }

            return message;
        }

        /// <summary>
        /// Builds a <c>last</c> or <c>alive</c> control message, which carries <c>__ts</c> and nothing else of its own.
        /// </summary>
        public static MqttApplicationMessage CreateControlMessage(StreamRoute route, StreamHeader header, uint expirySeconds, HybridLogicalClock timestamp)
        {
            MqttApplicationMessage message = CreateMessage(route, header, expirySeconds);
            message.AddUserProperty(AkriSystemProperties.Timestamp, timestamp.EncodeToString());
            return message;
        }

        /// <summary>
        /// Builds a status message: <c>__stat</c>, an optional <c>__stMsg</c>, a violation's diagnostics, the ADR 21 headers of a
        /// <c>Failed</c>, and the reason of a <c>Canceled</c>.
        /// </summary>
        public static MqttApplicationMessage CreateStatusMessage(StreamRoute route, StreamHeader header, uint expirySeconds, OutboundStatus status)
        {
            MqttApplicationMessage message = CreateMessage(route, header, expirySeconds);
            message.AddUserProperty(AkriSystemProperties.Status, status.StatusCode.ToString(CultureInfo.InvariantCulture));
            AddIfSet(message, AkriSystemProperties.StatusMessage, status.StatusMessage ?? status.Violation?.StatusMessage);
            AddIfSet(message, AkriSystemProperties.InvalidPropertyName, status.Violation?.InvalidPropertyName);
            AddIfSet(message, AkriSystemProperties.InvalidPropertyValue, status.Violation?.InvalidPropertyValue);
            AddIfSet(message, AkriSystemProperties.SupportedMajorProtocolVersions, status.Violation?.SupportedMajorProtocolVersions);
            AddIfSet(message, AkriSystemProperties.RequestedProtocolVersion, status.Violation?.RequestedProtocolVersion);
            AddIfSet(message, ApplicationErrorCodePropertyName, status.ApplicationErrorCode);
            AddIfSet(message, ApplicationErrorPayloadPropertyName, status.ApplicationErrorPayload);
            foreach (KeyValuePair<string, string> property in status.UserProperties ?? new Dictionary<string, string>())
            {
                message.AddUserProperty(property.Key, property.Value ?? string.Empty);
            }

            return message;
        }

        /// <summary>
        /// Rejects application user property names that are empty or reserved for the protocol (<c>__</c>) or the broker (<c>$</c>).
        /// </summary>
        public static void ValidateUserProperties(IReadOnlyDictionary<string, string>? userProperties, string? commandName)
        {
            foreach (string name in userProperties?.Keys ?? [])
            {
                if (string.IsNullOrEmpty(name) || !IsApplicationUserPropertyName(name))
                {
                    throw AkriMqttException.GetArgumentInvalidException(
                        commandName,
                        "userProperties",
                        name,
                        $"User property '{name}' is invalid: names must not be empty or start with '{ProtocolReservedPrefix}' or '{BrokerReservedPrefix}', which are reserved for the protocol and the broker.");
                }
            }
        }

        /// <summary>
        /// True for a user property name that belongs to the application: neither protocol-reserved (<c>__</c>) nor broker-reserved (<c>$</c>).
        /// </summary>
        public static bool IsApplicationUserPropertyName(string name) =>
            !name.StartsWith(ProtocolReservedPrefix, StringComparison.Ordinal)
            && !name.StartsWith(BrokerReservedPrefix, StringComparison.Ordinal);

        // Every streaming message is QoS 1 with __protVer, __stream, the correlation data and a positive expiry; a request-direction
        // one also carries the response topic, $partition and __srcId. None carries $high_priority or __apErr.
        private static MqttApplicationMessage CreateMessage(StreamRoute route, StreamHeader header, uint expirySeconds)
        {
            MqttApplicationMessage message = new(route.Topic, MqttQualityOfServiceLevel.AtLeastOnce)
            {
                CorrelationData = route.CorrelationId.ToByteArray(),
                MessageExpiryInterval = expirySeconds,
                ResponseTopic = route.ResponseTopic,
            };

            message.AddUserProperty(AkriSystemProperties.ProtocolVersion, StreamingVersion.VersionString);
            message.AddUserProperty(StreamPropertyName, FormatStreamHeader(header));
            AddIfSet(message, PartitionPropertyName, route.Partition);
            AddIfSet(message, AkriSystemProperties.SourceId, route.SourceId);
            return message;
        }

        private static void AddIfSet(MqttApplicationMessage message, string name, string? value)
        {
            if (value != null)
            {
                message.AddUserProperty(name, value);
            }
        }

        private static string? GetFirst(List<MqttUserProperty> userProperties, string name)
        {
            foreach (MqttUserProperty property in userProperties)
            {
                if (property.Name.Equals(name, StringComparison.Ordinal))
                {
                    return property.Value;
                }
            }

            return null;
        }

        private static bool TryDecodeTimestamp(string encoded, [NotNullWhen(true)] out HybridLogicalClock? timestamp)
        {
            try
            {
                timestamp = HybridLogicalClock.DecodeFromString(AkriSystemProperties.Timestamp, encoded);
                return true;
            }
            catch (Exception ex) when (ex is AkriMqttException or ArgumentException or FormatException or OverflowException)
            {
                timestamp = null;
                return false;
            }
        }
    }
}
