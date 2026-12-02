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

        public StreamPacketKind Kind => Header.Kind;

        public uint Index => Header.Index;

        public StreamControlWord? ControlWord => Header.ControlWord;

        public uint? TimeoutSeconds => Header.TimeoutSeconds;

        public uint? LivenessIntervalSeconds => Header.LivenessIntervalSeconds;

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
        private StreamPacketValidationResult(StreamPacketDisposition disposition, Guid? correlationId, StreamHeader? parsedHeader, StreamIncomingPacket? packet, StreamProtocolViolation? violation, string? discardReason)
        {
            Disposition = disposition;
            CorrelationId = correlationId;
            ParsedHeader = parsedHeader;
            Packet = packet;
            Violation = violation;
            DiscardReason = discardReason;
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

        public string? DiscardReason { get; }

        [MemberNotNullWhen(true, nameof(Packet))]
        public bool IsValid => Disposition == StreamPacketDisposition.Valid;

        [MemberNotNullWhen(true, nameof(Violation))]
        public bool IsProtocolViolation => Disposition == StreamPacketDisposition.ProtocolViolation;

        internal static StreamPacketValidationResult Valid(StreamIncomingPacket packet) =>
            new(StreamPacketDisposition.Valid, packet.CorrelationId, packet.Header, packet, null, null);

        internal static StreamPacketValidationResult Discard(Guid? correlationId, StreamHeader? parsedHeader, string reason) =>
            new(StreamPacketDisposition.DiscardSilently, correlationId, parsedHeader, null, null, reason);

        internal static StreamPacketValidationResult Violated(Guid correlationId, StreamHeader? parsedHeader, StreamProtocolViolation violation) =>
            new(StreamPacketDisposition.ProtocolViolation, correlationId, parsedHeader, null, violation, null);
    }

    /// <summary>
    /// Everything needed to build one outgoing streaming PUBLISH with <see cref="StreamHeaderCodec.BuildOutgoingMessage"/>.
    /// </summary>
    internal sealed class StreamOutgoingPacket
    {
        public required string Topic { get; init; }

        public required byte[] CorrelationData { get; init; }

        public required StreamHeader Header { get; init; }

        /// <summary>True for invoker → executor (command topic); false for executor → invoker (response topic).</summary>
        public required bool IsRequestDirection { get; init; }

        /// <summary>The MQTT message expiry interval; must be at least 1 (see <see cref="StreamHeaderCodec.ComputeDataMessageExpirySeconds"/>).</summary>
        public required uint MessageExpirySeconds { get; init; }

        /// <summary>Required on the request direction.</summary>
        public string? ResponseTopic { get; init; }

        /// <summary>The <c>$partition</c> value (the invoker's client id); required on the request direction.</summary>
        public string? Partition { get; init; }

        /// <summary>The optional <c>__srcId</c>; emitted on the request direction only.</summary>
        public string? SourceId { get; init; }

        /// <summary>The producer's HLC timestamp; required on data and control messages, not emitted on status messages.</summary>
        public HybridLogicalClock? Timestamp { get; init; }

        public ReadOnlySequence<byte> Payload { get; init; } = ReadOnlySequence<byte>.Empty;

        public string? ContentType { get; init; }

        public MqttPayloadFormatIndicator PayloadFormatIndicator { get; init; }

        /// <summary>Application user properties; allowed on data messages and on <c>499</c> status messages only.</summary>
        public IReadOnlyDictionary<string, string>? UserProperties { get; init; }

        /// <summary>The <c>__stat</c> value; required on status messages unless <see cref="Violation"/> supplies it.</summary>
        public uint? StatusCode { get; init; }

        public string? StatusMessage { get; init; }

        /// <summary>ADR 21 <c>AppErrCode</c>; allowed on a <c>500</c> status only.</summary>
        public string? ApplicationErrorCode { get; init; }

        /// <summary>ADR 21 <c>AppErrPayload</c>; allowed on a <c>500</c> status only, and only with <see cref="ApplicationErrorCode"/>.</summary>
        public string? ApplicationErrorPayload { get; init; }

        /// <summary>A protocol violation to report; supplies the status code and diagnostic properties of a status message.</summary>
        public StreamProtocolViolation? Violation { get; init; }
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

        private const int MaxUInt32Digits = 10;

        /// <summary>
        /// Parses an ADR 25 <c>&lt;uint&gt;</c>: decimal digits only, no sign or whitespace, no leading zeros (except <c>"0"</c>),
        /// and at most <see cref="uint.MaxValue"/>.
        /// </summary>
        public static bool TryParseCanonicalUInt32(string? text, out uint value)
        {
            value = 0;
            if (string.IsNullOrEmpty(text) || text.Length > MaxUInt32Digits)
            {
                return false;
            }

            if (text[0] == '0' && text.Length > 1)
            {
                return false;
            }

            ulong accumulator = 0;
            foreach (char ch in text)
            {
                if (ch is < '0' or > '9')
                {
                    return false;
                }

                accumulator = (accumulator * 10) + (uint)(ch - '0');
            }

            if (accumulator > uint.MaxValue)
            {
                return false;
            }

            value = (uint)accumulator;
            return true;
        }

        public static string FormatCanonicalUInt32(uint value) => value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Encodes a <c>__stream</c> value. Direction rules are not checked here; <see cref="BuildOutgoingMessage"/> checks them.
        /// </summary>
        public static string FormatStreamHeader(StreamHeader header)
        {
            StringBuilder builder = new();
            switch (header.Kind)
            {
                case StreamPacketKind.Data:
                    EnsureNoControlWord(header);
                    builder.Append("d:").Append(FormatCanonicalUInt32(header.Index));
                    break;
                case StreamPacketKind.Control:
                    string word = header.ControlWord switch
                    {
                        StreamControlWord.Last => LastWord,
                        StreamControlWord.Alive => AliveWord,
                        _ => throw new ArgumentException("A control __stream value requires a known control word.", nameof(header)),
                    };
                    builder.Append("c:").Append(FormatCanonicalUInt32(header.Index)).Append(':').Append(word);
                    break;
                case StreamPacketKind.Status:
                    EnsureNoControlWord(header);
                    builder.Append("s:").Append(FormatCanonicalUInt32(header.Index));
                    break;
                default:
                    throw new ArgumentException($"Unknown __stream kind '{header.Kind}'.", nameof(header));
            }

            if (header.TimeoutSeconds is uint timeout)
            {
                builder.Append(':').Append(FormatCanonicalUInt32(timeout));
                if (header.LivenessIntervalSeconds is uint liveness)
                {
                    builder.Append(':').Append(FormatCanonicalUInt32(liveness));
                }
            }
            else if (header.LivenessIntervalSeconds != null)
            {
                throw new ArgumentException("A __stream liveness interval requires a timeout length.", nameof(header));
            }

            return builder.ToString();
        }

        /// <summary>
        /// Parses a <c>__stream</c> value and applies the direction rules: request-direction values must carry a
        /// <c>timeout_length</c> of at least 1 and, when present, a <c>liveness_interval</c> of at least 1; response-direction
        /// values must carry neither.
        /// </summary>
        public static bool TryParseStreamHeader(string? value, bool isRequestDirection, out StreamHeader header) =>
            TryParseStreamHeader(value, isRequestDirection, out header, out _);

        /// <inheritdoc cref="TryParseStreamHeader(string?, bool, out StreamHeader)"/>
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
        /// Best-effort index of a (possibly malformed) <c>__stream</c> value, for the <c>s:&lt;index&gt;</c> of a status reply;
        /// <c>0</c> when no index can be read.
        /// </summary>
        public static uint GetDiagnosticIndex(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return 0;
            }

            string[] parts = value.Split(':');
            return parts.Length >= 2 && TryParseCanonicalUInt32(parts[1], out uint index) ? index : 0;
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
                return StreamPacketValidationResult.Discard(null, null, "The message has missing or invalid correlation data.");
            }

            Guid correlationId = parsedCorrelation.Value;

            List<MqttUserProperty> userProperties = message.UserProperties ?? [];
            string? streamValue = GetFirst(userProperties, StreamPropertyName);
            bool isHeaderParsed = TryParseStreamHeader(streamValue, isRequestDirection, out StreamHeader header, out string? streamError);
            StreamHeader? parsedHeader = isHeaderParsed ? header : null;

            if (!isKnownCorrelation)
            {
                if (!isRequestDirection)
                {
                    return StreamPacketValidationResult.Discard(correlationId, parsedHeader, "The invoker never takes over an exchange, so a response-direction message for an unknown correlation is discarded.");
                }

                if (IsAliveStreamValue(streamValue))
                {
                    return StreamPacketValidationResult.Discard(correlationId, parsedHeader, "An alive for an unknown correlation never begins an exchange.");
                }

                if (IsStatusStreamValue(streamValue) && GetFirst(userProperties, AkriSystemProperties.Status) != CanceledStatusText)
                {
                    return StreamPacketValidationResult.Discard(correlationId, parsedHeader, $"A status other than {StreamStatusCode.Canceled} for an unknown correlation never begins an exchange.");
                }

                if (string.IsNullOrEmpty(message.ResponseTopic))
                {
                    return StreamPacketValidationResult.Discard(correlationId, parsedHeader, "A request-direction message for an unknown correlation has no response topic.");
                }
            }

            uint diagnosticIndex = GetDiagnosticIndex(streamValue);

            StreamPacketValidationResult Violation(uint statusCode, uint referenceIndex, string statusMessage, string? propertyName = null, string? propertyValue = null) =>
                StreamPacketValidationResult.Violated(correlationId, parsedHeader, new StreamProtocolViolation(statusCode, referenceIndex, statusMessage, propertyName, propertyValue));

            if (message.QualityOfServiceLevel != MqttQualityOfServiceLevel.AtLeastOnce)
            {
                return Violation(StreamStatusCode.BadRequest, diagnosticIndex, $"Streaming messages must be published at QoS 1, but this one was published at {message.QualityOfServiceLevel}.");
            }

            string? protocolVersion = GetFirst(userProperties, AkriSystemProperties.ProtocolVersion);
            string supportedMajorVersions = ProtocolVersion.ToString(StreamingVersion.SupportedMajorVersions);
            if (string.IsNullOrEmpty(protocolVersion))
            {
                return StreamPacketValidationResult.Violated(correlationId, parsedHeader, new StreamProtocolViolation(
                    StreamStatusCode.VersionNotSupported,
                    diagnosticIndex,
                    $"The streaming protocol version ({AkriSystemProperties.ProtocolVersion}) is missing.",
                    AkriSystemProperties.ProtocolVersion,
                    null,
                    supportedMajorVersions,
                    string.Empty));
            }

            if (!ProtocolVersion.TryParseProtocolVersion(protocolVersion, out ProtocolVersion? parsedVersion) || parsedVersion == null)
            {
                return StreamPacketValidationResult.Violated(correlationId, parsedHeader, new StreamProtocolViolation(
                    StreamStatusCode.VersionNotSupported,
                    diagnosticIndex,
                    $"Unparsable streaming protocol version ({AkriSystemProperties.ProtocolVersion}) value provided: {protocolVersion}.",
                    AkriSystemProperties.ProtocolVersion,
                    protocolVersion,
                    supportedMajorVersions,
                    protocolVersion));
            }

            if (Array.IndexOf(StreamingVersion.SupportedMajorVersions, parsedVersion.MajorVersion) < 0)
            {
                return StreamPacketValidationResult.Violated(correlationId, parsedHeader, new StreamProtocolViolation(
                    StreamStatusCode.VersionNotSupported,
                    diagnosticIndex,
                    $"Unsupported streaming protocol version ({AkriSystemProperties.ProtocolVersion}) value provided: {protocolVersion}.",
                    AkriSystemProperties.ProtocolVersion,
                    protocolVersion,
                    supportedMajorVersions,
                    protocolVersion));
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
        /// Builds an outgoing streaming PUBLISH at QoS 1 carrying <c>__protVer</c>, <c>__stream</c>, the correlation data, and the
        /// message expiry; the response topic, <c>$partition</c>, and <c>__srcId</c> on the request direction; and <c>__ts</c> on
        /// data and control messages. It never sets <c>$high_priority</c> or <c>__apErr</c>.
        /// </summary>
        public static MqttApplicationMessage BuildOutgoingMessage(StreamOutgoingPacket packet)
        {
            ArgumentNullException.ThrowIfNull(packet);

            if (string.IsNullOrEmpty(packet.Topic))
            {
                throw new ArgumentException("A streaming message requires a topic.", nameof(packet));
            }

            if (packet.CorrelationData == null || packet.CorrelationData.Length == 0)
            {
                throw new ArgumentException("A streaming message requires correlation data.", nameof(packet));
            }

            if (packet.MessageExpirySeconds == 0)
            {
                throw new ArgumentException("A streaming message requires a positive message expiry.", nameof(packet));
            }

            string streamValue = FormatStreamHeader(packet.Header);
            if (!TryParseStreamHeader(streamValue, packet.IsRequestDirection, out _, out string? streamError))
            {
                throw new ArgumentException(streamError, nameof(packet));
            }

            MqttApplicationMessage message = new(packet.Topic, MqttQualityOfServiceLevel.AtLeastOnce)
            {
                CorrelationData = packet.CorrelationData,
                MessageExpiryInterval = packet.MessageExpirySeconds,
            };

            message.AddUserProperty(AkriSystemProperties.ProtocolVersion, StreamingVersion.VersionString);
            message.AddUserProperty(StreamPropertyName, streamValue);

            if (packet.IsRequestDirection)
            {
                if (string.IsNullOrEmpty(packet.ResponseTopic))
                {
                    throw new ArgumentException("A request-direction streaming message requires a response topic.", nameof(packet));
                }

                if (string.IsNullOrEmpty(packet.Partition))
                {
                    throw new ArgumentException($"A request-direction streaming message requires a {PartitionPropertyName} value.", nameof(packet));
                }

                message.ResponseTopic = packet.ResponseTopic;
                message.AddUserProperty(PartitionPropertyName, packet.Partition);
                if (packet.SourceId != null)
                {
                    message.AddUserProperty(AkriSystemProperties.SourceId, packet.SourceId);
                }
            }

            if (packet.Header.Kind == StreamPacketKind.Status)
            {
                AddStatusProperties(message, packet);
                return message;
            }

            if (packet.StatusCode != null || packet.StatusMessage != null || packet.Violation != null || packet.ApplicationErrorCode != null || packet.ApplicationErrorPayload != null)
            {
                throw new ArgumentException("Status properties are allowed on status messages only.", nameof(packet));
            }

            if (packet.Timestamp == null)
            {
                throw new ArgumentException("Data and control streaming messages require an HLC timestamp.", nameof(packet));
            }

            message.AddUserProperty(AkriSystemProperties.Timestamp, packet.Timestamp.EncodeToString());

            if (packet.Header.Kind == StreamPacketKind.Data)
            {
                message.Payload = packet.Payload;
                message.ContentType = packet.ContentType;
                message.PayloadFormatIndicator = packet.PayloadFormatIndicator;
                AddApplicationUserProperties(message, packet.UserProperties);
            }
            else
            {
                EnsureNoPayload(packet);
                if (packet.UserProperties is { Count: > 0 })
                {
                    throw new ArgumentException("Control streaming messages must not carry application user properties.", nameof(packet));
                }
            }

            return message;
        }

        /// <summary>
        /// True for a user property name that belongs to the application: neither protocol-reserved (<c>__</c>) nor broker-reserved (<c>$</c>).
        /// </summary>
        public static bool IsApplicationUserPropertyName(string name) =>
            !name.StartsWith(ProtocolReservedPrefix, StringComparison.Ordinal)
            && !name.StartsWith(BrokerReservedPrefix, StringComparison.Ordinal);

        private static void AddStatusProperties(MqttApplicationMessage message, StreamOutgoingPacket packet)
        {
            EnsureNoPayload(packet);

            uint statusCode;
            if (packet.Violation != null)
            {
                if (packet.StatusCode != null && packet.StatusCode != packet.Violation.StatusCode)
                {
                    throw new ArgumentException("The status code disagrees with the reported violation.", nameof(packet));
                }

                statusCode = packet.Violation.StatusCode;
            }
            else
            {
                statusCode = packet.StatusCode ?? throw new ArgumentException("A status streaming message requires a status code.", nameof(packet));
            }

            message.AddUserProperty(AkriSystemProperties.Status, FormatCanonicalUInt32(statusCode));

            string? statusMessage = packet.StatusMessage ?? packet.Violation?.StatusMessage;
            if (statusMessage != null)
            {
                message.AddUserProperty(AkriSystemProperties.StatusMessage, statusMessage);
            }

            if (packet.Violation is StreamProtocolViolation violation)
            {
                if (violation.InvalidPropertyName != null)
                {
                    message.AddUserProperty(AkriSystemProperties.InvalidPropertyName, violation.InvalidPropertyName);
                }

                if (violation.InvalidPropertyValue != null)
                {
                    message.AddUserProperty(AkriSystemProperties.InvalidPropertyValue, violation.InvalidPropertyValue);
                }

                if (violation.SupportedMajorProtocolVersions != null)
                {
                    message.AddUserProperty(AkriSystemProperties.SupportedMajorProtocolVersions, violation.SupportedMajorProtocolVersions);
                }

                if (violation.RequestedProtocolVersion != null)
                {
                    message.AddUserProperty(AkriSystemProperties.RequestedProtocolVersion, violation.RequestedProtocolVersion);
                }
            }

            if (packet.ApplicationErrorCode != null || packet.ApplicationErrorPayload != null)
            {
                if (statusCode != StreamStatusCode.Failed)
                {
                    throw new ArgumentException($"Application error properties are allowed on a {StreamStatusCode.Failed} status only.", nameof(packet));
                }

                if (packet.ApplicationErrorCode == null)
                {
                    throw new ArgumentException($"{ApplicationErrorPayloadPropertyName} requires {ApplicationErrorCodePropertyName}.", nameof(packet));
                }

                message.AddUserProperty(ApplicationErrorCodePropertyName, packet.ApplicationErrorCode);
                if (packet.ApplicationErrorPayload != null)
                {
                    message.AddUserProperty(ApplicationErrorPayloadPropertyName, packet.ApplicationErrorPayload);
                }
            }

            if (packet.UserProperties is { Count: > 0 })
            {
                if (statusCode != StreamStatusCode.Canceled)
                {
                    throw new ArgumentException($"Application user properties are allowed on a {StreamStatusCode.Canceled} status only.", nameof(packet));
                }

                AddApplicationUserProperties(message, packet.UserProperties);
            }
        }

        private static void AddApplicationUserProperties(MqttApplicationMessage message, IReadOnlyDictionary<string, string>? userProperties)
        {
            if (userProperties == null)
            {
                return;
            }

            foreach (KeyValuePair<string, string> property in userProperties)
            {
                if (string.IsNullOrEmpty(property.Key))
                {
                    throw AkriMqttException.GetArgumentInvalidException(null, "userProperties", property.Key, "User property names must not be empty.");
                }

                if (!IsApplicationUserPropertyName(property.Key))
                {
                    throw AkriMqttException.GetArgumentInvalidException(
                        null,
                        "userProperties",
                        property.Key,
                        $"User property '{property.Key}' uses a reserved prefix; names starting with '{ProtocolReservedPrefix}' or '{BrokerReservedPrefix}' are reserved for the protocol and the broker.");
                }

                message.AddUserProperty(property.Key, property.Value ?? string.Empty);
            }
        }

        private static void EnsureNoPayload(StreamOutgoingPacket packet)
        {
            if (!packet.Payload.IsEmpty || !string.IsNullOrEmpty(packet.ContentType) || packet.PayloadFormatIndicator != MqttPayloadFormatIndicator.Unspecified)
            {
                throw new ArgumentException("Only data streaming messages may carry a payload, content type, or payload format indicator.", nameof(packet));
            }
        }

        private static void EnsureNoControlWord(StreamHeader header)
        {
            if (header.ControlWord != null)
            {
                throw new ArgumentException("Only control __stream values carry a control word.", nameof(header));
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

        // Classifies a (possibly malformed) __stream value lexically, so an unknown-correlation alive or status is recognized
        // even when the rest of the message is malformed.
        private static bool IsAliveStreamValue(string? value)
        {
            string[]? parts = value?.Split(':');
            return parts is { Length: >= 3 } && parts[0] == "c" && parts[2] == AliveWord;
        }

        private static bool IsStatusStreamValue(string? value) =>
            value != null && value.StartsWith("s:", StringComparison.Ordinal);
    }
}
