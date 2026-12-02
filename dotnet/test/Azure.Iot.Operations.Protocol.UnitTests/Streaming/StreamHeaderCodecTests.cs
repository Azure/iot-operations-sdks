// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Buffers;
using System.Text;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class StreamHeaderCodecTests
    {
        private const string CommandTopic = "rpc/command/backfill";
        private const string ResponseTopic = "clients/invoker-1/rpc/command/backfill";
        private const string InvokerClientId = "invoker-1";

        private static readonly Guid CorrelationId = Guid.NewGuid();

        #region Canonical <uint>

        [Theory]
        [InlineData("0", 0u)]
        [InlineData("1", 1u)]
        [InlineData("10", 10u)]
        [InlineData("1234567890", 1234567890u)]
        [InlineData("4294967295", uint.MaxValue)]
        public void TryParseCanonicalUInt32_AcceptsCanonicalValues(string text, uint expected)
        {
            Assert.True(StreamHeaderCodec.TryParseCanonicalUInt32(text, out uint value));
            Assert.Equal(expected, value);
            Assert.Equal(text, StreamHeaderCodec.FormatCanonicalUInt32(value));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("+1")]
        [InlineData("-1")]
        [InlineData(" 1")]
        [InlineData("1 ")]
        [InlineData("01")]
        [InlineData("00")]
        [InlineData("007")]
        [InlineData("4294967296")]
        [InlineData("9999999999")]
        [InlineData("10000000000")]
        [InlineData("1a")]
        [InlineData("0x1")]
        [InlineData("1.0")]
        [InlineData("1,000")]
        [InlineData("\u0661")] // Arabic-Indic digit one
        [InlineData("\uFF11")] // full-width digit one
        public void TryParseCanonicalUInt32_RejectsNonCanonicalValues(string? text)
        {
            Assert.False(StreamHeaderCodec.TryParseCanonicalUInt32(text, out uint value));
            Assert.Equal(0u, value);
        }

        #endregion

        #region __stream parsing and encoding

        [Theory]
        [InlineData("d:0:10", 'd', 0u, null, 10u, null)]
        [InlineData("d:5:7200:10", 'd', 5u, null, 7200u, 10u)]
        [InlineData("c:4:last:6", 'c', 4u, "last", 6u, null)]
        [InlineData("c:1:alive:7189:10", 'c', 1u, "alive", 7189u, 10u)]
        [InlineData("s:0:10", 's', 0u, null, 10u, null)]
        [InlineData("s:1:10:5", 's', 1u, null, 10u, 5u)]
        [InlineData("d:4294967295:4294967295:4294967295", 'd', uint.MaxValue, null, uint.MaxValue, uint.MaxValue)]
        public void TryParseStreamHeader_RequestDirection_AcceptsValidForms(string value, char tag, uint index, string? word, uint? timeout, uint? liveness)
        {
            Assert.True(StreamHeaderCodec.TryParseStreamHeader(value, isRequestDirection: true, out StreamHeader header, out string? error));
            Assert.Null(error);
            AssertHeader(header, tag, index, word, timeout, liveness);
            Assert.Equal(value, StreamHeaderCodec.FormatStreamHeader(header));
        }

        [Theory]
        [InlineData("d:0", 'd', 0u, null)]
        [InlineData("d:42", 'd', 42u, null)]
        [InlineData("c:7:last", 'c', 7u, "last")]
        [InlineData("c:0:last", 'c', 0u, "last")]
        [InlineData("c:7:alive", 'c', 7u, "alive")]
        [InlineData("s:3", 's', 3u, null)]
        public void TryParseStreamHeader_ResponseDirection_AcceptsValidForms(string value, char tag, uint index, string? word)
        {
            Assert.True(StreamHeaderCodec.TryParseStreamHeader(value, isRequestDirection: false, out StreamHeader header, out string? error));
            Assert.Null(error);
            AssertHeader(header, tag, index, word, null, null);
            Assert.Equal(value, StreamHeaderCodec.FormatStreamHeader(header));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("d")]
        [InlineData("d:")]
        [InlineData("x:0:10")]
        [InlineData("D:0:10")]
        [InlineData("d::10")]
        [InlineData("d:01:10")]
        [InlineData("d:-1:10")]
        [InlineData("d:4294967296:10")]
        [InlineData("d:0")] // timeout missing
        [InlineData("d:0:0")] // timeout 0
        [InlineData("d:0:010")]
        [InlineData("d:0:+10")]
        [InlineData("d:0: 10")]
        [InlineData("d:0:10:")]
        [InlineData("d:0:10:0")] // liveness 0
        [InlineData("d:0:10:3:1")] // extra segment
        [InlineData("c:4:last")] // timeout missing
        [InlineData("c:4:6")] // control word missing
        [InlineData("c:4")]
        [InlineData("c:4:cancel:6")]
        [InlineData("c:4:LAST:6")]
        [InlineData("c:4:last:0")]
        [InlineData("c:4:alive:6:0")]
        [InlineData("c:4:last:6:1:2")]
        [InlineData("s:0")] // timeout missing
        [InlineData("s:0:0")]
        [InlineData("s:0:10:3:1")]
        [InlineData("s:x:10")]
        public void TryParseStreamHeader_RequestDirection_RejectsInvalidValues(string? value)
        {
            Assert.False(StreamHeaderCodec.TryParseStreamHeader(value, isRequestDirection: true, out _, out string? error));
            Assert.False(string.IsNullOrEmpty(error));
        }

        [Theory]
        [InlineData("d:0:10")]
        [InlineData("d:0:10:5")]
        [InlineData("c:7:last:5")]
        [InlineData("c:7:alive:1:1")]
        [InlineData("s:3:10")]
        [InlineData("s:3:0")]
        [InlineData("c:7")]
        [InlineData("c:7:cancel")]
        [InlineData("d:01")]
        [InlineData("d:1:")]
        public void TryParseStreamHeader_ResponseDirection_RejectsInvalidValues(string value)
        {
            Assert.False(StreamHeaderCodec.TryParseStreamHeader(value, isRequestDirection: false, out _, out string? error));
            Assert.False(string.IsNullOrEmpty(error));
        }

        [Fact]
        public void FormatStreamHeader_RejectsInconsistentHeaders()
        {
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.FormatStreamHeader(new StreamHeader(StreamPacketKind.Control, 1)));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.FormatStreamHeader(new StreamHeader(StreamPacketKind.Data, 1, StreamControlWord.Last)));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.FormatStreamHeader(new StreamHeader(StreamPacketKind.Status, 1, StreamControlWord.Alive)));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.FormatStreamHeader(StreamHeader.ForData(1, null, 5)));
        }

        [Theory]
        [InlineData(null, 0u)]
        [InlineData("", 0u)]
        [InlineData("garbage", 0u)]
        [InlineData("d:7:10", 7u)]
        [InlineData("d:7", 7u)]
        [InlineData("c:9:bogus:3", 9u)]
        [InlineData("x:12:abc", 12u)]
        [InlineData("d:01:10", 0u)]
        [InlineData("d:4294967296", 0u)]
        [InlineData("d::10", 0u)]
        public void GetDiagnosticIndex_IsBestEffort(string? value, uint expected)
        {
            Assert.Equal(expected, StreamHeaderCodec.GetDiagnosticIndex(value));
        }

        #endregion

        #region Timeout and expiry math

        [Fact]
        public void TryComputeRemainingTimeoutSeconds_ElapsedBudget_ReturnsFalse()
        {
            Assert.False(StreamHeaderCodec.TryComputeRemainingTimeoutSeconds(TimeSpan.Zero, out uint zero));
            Assert.Equal(0u, zero);
            Assert.False(StreamHeaderCodec.TryComputeRemainingTimeoutSeconds(TimeSpan.FromSeconds(-3), out uint negative));
            Assert.Equal(0u, negative);
        }

        [Theory]
        [InlineData(1L, 1u)] // one tick
        [InlineData(TimeSpan.TicksPerMillisecond, 1u)]
        [InlineData(TimeSpan.TicksPerSecond, 1u)]
        [InlineData(TimeSpan.TicksPerSecond + 1, 2u)]
        [InlineData(TimeSpan.TicksPerSecond * 10, 10u)]
        [InlineData((TimeSpan.TicksPerSecond * 10) - 1, 10u)]
        [InlineData(TimeSpan.TicksPerSecond * 4294967295L, uint.MaxValue)]
        [InlineData(TimeSpan.TicksPerSecond * 4294967300L, uint.MaxValue)]
        [InlineData(long.MaxValue, uint.MaxValue)]
        public void TryComputeRemainingTimeoutSeconds_RoundsUpAndClamps(long ticks, uint expected)
        {
            Assert.True(StreamHeaderCodec.TryComputeRemainingTimeoutSeconds(TimeSpan.FromTicks(ticks), out uint seconds));
            Assert.Equal(expected, seconds);
        }

        [Theory]
        [InlineData(10u)]
        [InlineData(1u)]
        public void ComputeDataMessageExpirySeconds_Unset_UsesRemainingTimeout(uint remaining)
        {
            Assert.Equal(remaining, StreamHeaderCodec.ComputeDataMessageExpirySeconds(null, remaining));
        }

        [Theory]
        [InlineData(1L, 10u, 1u)] // one tick rounds up to 1 second
        [InlineData(TimeSpan.TicksPerSecond * 2 + TimeSpan.TicksPerMillisecond * 100, 10u, 3u)]
        [InlineData(TimeSpan.TicksPerSecond * 5, 10u, 5u)]
        [InlineData(TimeSpan.TicksPerSecond * 30, 10u, 10u)] // capped at the remaining timeout
        [InlineData(TimeSpan.TicksPerSecond * 9 + 1, 9u, 9u)] // rounding up never exceeds the cap
        [InlineData(TimeSpan.TicksPerSecond * 4294967295L, uint.MaxValue, uint.MaxValue)]
        public void ComputeDataMessageExpirySeconds_RoundsUpAndCaps(long manualTicks, uint remaining, uint expected)
        {
            Assert.Equal(expected, StreamHeaderCodec.ComputeDataMessageExpirySeconds(TimeSpan.FromTicks(manualTicks), remaining));
        }

        [Theory]
        [InlineData(0L)]
        [InlineData(-1L)]
        [InlineData(TimeSpan.TicksPerSecond * 4294967296L)]
        public void ComputeDataMessageExpirySeconds_InvalidManualExpiry_ThrowsConfigurationInvalid(long manualTicks)
        {
            AkriMqttException ex = Assert.Throws<AkriMqttException>(() => StreamHeaderCodec.ComputeDataMessageExpirySeconds(TimeSpan.FromTicks(manualTicks), 10));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, ex.Kind);
            Assert.True(ex.IsShallow);
            Assert.False(ex.IsRemote);
        }

        [Fact]
        public void ComputeDataMessageExpirySeconds_ZeroRemainingTimeout_Throws()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => StreamHeaderCodec.ComputeDataMessageExpirySeconds(null, 0));
        }

        #endregion

        #region Incoming validation: correlation, QoS, version, __stream, routing, __ts

        [Fact]
        public void Validate_RequestData_IsValidAndExtractsEverything()
        {
            HybridLogicalClock hlc = new(DateTime.UtcNow, 3, "node-a");
            MqttApplicationMessage message = RequestMessage("d:2:10:5", hlc);
            message.Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("{}"));
            message.ContentType = "application/json";
            message.PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData;
            message.AddUserProperty(AkriSystemProperties.SourceId, InvokerClientId);
            message.AddUserProperty("color", "blue");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorCodePropertyName, "ItemFailed");
            message.AddUserProperty("__future", "ignored");
            message.AddUserProperty("$broker", "ignored");
            message.MessageExpiryInterval = 0; // the broker may forward 0; receivers never check expiry

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            StreamIncomingPacket packet = result.Packet;
            Assert.Equal(CorrelationId, packet.CorrelationId);
            Assert.Equal(StreamPacketKind.Data, packet.Kind);
            Assert.Equal(2u, packet.Index);
            Assert.Equal(10u, packet.TimeoutSeconds);
            Assert.Equal(5u, packet.LivenessIntervalSeconds);
            Assert.Equal("1.0", packet.ProtocolVersion);
            Assert.Equal(hlc, packet.Timestamp);
            Assert.Equal(InvokerClientId, packet.Partition);
            Assert.Equal(ResponseTopic, packet.ResponseTopic);
            Assert.Equal(InvokerClientId, packet.SourceId);
            Assert.Equal("application/json", packet.ContentType);
            Assert.Equal(MqttPayloadFormatIndicator.CharacterData, packet.PayloadFormatIndicator);
            Assert.Equal("{}", Encoding.UTF8.GetString(packet.Payload.ToArray()));
            Assert.Null(packet.StatusCode);
            Assert.Equal(2, packet.ApplicationUserProperties.Count);
            Assert.Equal("blue", packet.ApplicationUserProperties["color"]);
            Assert.Equal("ItemFailed", packet.ApplicationUserProperties[StreamHeaderCodec.ApplicationErrorCodePropertyName]);
        }

        [Fact]
        public void Validate_ResponseData_IsValidWithoutRoutingProperties()
        {
            MqttApplicationMessage message = ResponseMessage("d:0", new HybridLogicalClock(nodeId: "node-b"));

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Null(result.Packet.TimeoutSeconds);
            Assert.Null(result.Packet.Partition);
            Assert.Null(result.Packet.ResponseTopic);
        }

        [Fact]
        public void Validate_MissingCorrelationData_IsDiscardedSilently()
        {
            MqttApplicationMessage message = RequestMessage("d:0:10", new HybridLogicalClock());
            message.CorrelationData = null;

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            Assert.Equal(StreamPacketDisposition.DiscardSilently, result.Disposition);
            Assert.Null(result.CorrelationId);
            Assert.NotNull(result.DiscardReason);
        }

        [Fact]
        public void Validate_NonGuidCorrelationData_IsDiscardedSilently()
        {
            MqttApplicationMessage message = ResponseMessage("d:0", new HybridLogicalClock());
            message.CorrelationData = [1, 2, 3, 4, 5, 6, 7, 8];

            Assert.Equal(StreamPacketDisposition.DiscardSilently, StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true).Disposition);
        }

        [Fact]
        public void Validate_UnknownCorrelationRequestWithoutResponseTopic_IsDiscardedSilently()
        {
            MqttApplicationMessage message = RequestMessage("d:0:10", new HybridLogicalClock());
            message.ResponseTopic = null;

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            Assert.Equal(StreamPacketDisposition.DiscardSilently, result.Disposition);
            Assert.Equal(CorrelationId, result.CorrelationId);
        }

        [Fact]
        public void Validate_KnownCorrelationRequestWithoutResponseTopic_IsBadRequest()
        {
            MqttApplicationMessage message = RequestMessage("d:3:10", new HybridLogicalClock());
            message.ResponseTopic = null;

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true), 400, 3);
            Assert.Equal(StreamHeaderCodec.ResponseTopicPropertyName, violation.InvalidPropertyName);
        }

        [Theory]
        [InlineData(MqttQualityOfServiceLevel.AtMostOnce)]
        [InlineData(MqttQualityOfServiceLevel.ExactlyOnce)]
        public void Validate_NonQos1_IsBadRequestReferencingIndex(MqttQualityOfServiceLevel qos)
        {
            MqttApplicationMessage message = RequestMessage("d:6:10", new HybridLogicalClock());
            message.QualityOfServiceLevel = qos;

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            AssertViolation(result, 400, 6);
            Assert.Equal(CorrelationId, result.CorrelationId);
        }

        [Fact]
        public void Validate_MissingProtocolVersion_IsVersionNotSupported()
        {
            MqttApplicationMessage message = RequestMessage("d:4:10", new HybridLogicalClock());
            RemoveUserProperty(message, AkriSystemProperties.ProtocolVersion);

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true), 505, 4);
            Assert.Equal("1", violation.SupportedMajorProtocolVersions);
            Assert.Equal(string.Empty, violation.RequestedProtocolVersion);
            Assert.Equal(AkriSystemProperties.ProtocolVersion, violation.InvalidPropertyName);
        }

        [Theory]
        [InlineData("0.1")]
        [InlineData("2.0")]
        [InlineData("abc")]
        [InlineData("1")]
        [InlineData("1.0.0")]
        public void Validate_BadProtocolVersion_IsVersionNotSupported(string version)
        {
            MqttApplicationMessage message = ResponseMessage("d:0", new HybridLogicalClock());
            RemoveUserProperty(message, AkriSystemProperties.ProtocolVersion);
            message.AddUserProperty(AkriSystemProperties.ProtocolVersion, version);

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 505, 0);
            Assert.Equal("1", violation.SupportedMajorProtocolVersions);
            Assert.Equal(version, violation.RequestedProtocolVersion);
        }

        [Fact]
        public void Validate_LaterMinorVersion_IsAccepted()
        {
            MqttApplicationMessage message = ResponseMessage("d:0", new HybridLogicalClock());
            RemoveUserProperty(message, AkriSystemProperties.ProtocolVersion);
            message.AddUserProperty(AkriSystemProperties.ProtocolVersion, "1.7");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal("1.7", result.Packet.ProtocolVersion);
        }

        [Fact]
        public void Validate_MissingStreamProperty_IsBadRequestAtIndexZero()
        {
            MqttApplicationMessage message = RequestMessage(null, new HybridLogicalClock());

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true), 400, 0);
            Assert.Equal(StreamHeaderCodec.StreamPropertyName, violation.InvalidPropertyName);
        }

        [Theory]
        [InlineData("d:9", true, 9u)] // request without timeout
        [InlineData("d:9:0", true, 9u)]
        [InlineData("c:2:cancel:5", true, 2u)]
        [InlineData("d:01:5", true, 0u)]
        [InlineData("d:9:10", false, 9u)] // response with timeout
        [InlineData("bogus", false, 0u)]
        public void Validate_MalformedStreamProperty_IsBadRequestWithBestEffortIndex(string value, bool isRequestDirection, uint expectedIndex)
        {
            MqttApplicationMessage message = isRequestDirection ? RequestMessage(value, new HybridLogicalClock()) : ResponseMessage(value, new HybridLogicalClock());

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection, isKnownCorrelation: true), 400, expectedIndex);
            Assert.Equal(StreamHeaderCodec.StreamPropertyName, violation.InvalidPropertyName);
            Assert.Equal(value, violation.InvalidPropertyValue);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void Validate_RequestWithoutPartition_IsBadRequest(string? partition)
        {
            MqttApplicationMessage message = RequestMessage("s:0:10", null, partition: partition);
            message.AddUserProperty(AkriSystemProperties.Status, "499");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true), 400, 0);
            Assert.Equal(StreamHeaderCodec.PartitionPropertyName, violation.InvalidPropertyName);
        }

        [Theory]
        [InlineData("d:1")]
        [InlineData("c:1:last")]
        [InlineData("c:1:alive")]
        public void Validate_DataOrControlWithoutTimestamp_IsBadRequest(string value)
        {
            MqttApplicationMessage message = ResponseMessage(value, null);

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 1);
            Assert.Equal(AkriSystemProperties.Timestamp, violation.InvalidPropertyName);
        }

        [Theory]
        [InlineData("d:1:10")]
        [InlineData("c:1:last:10")]
        public void Validate_DataOrControlWithMalformedTimestamp_IsBadRequest(string value)
        {
            MqttApplicationMessage message = RequestMessage(value, null);
            message.AddUserProperty(AkriSystemProperties.Timestamp, "not-an-hlc");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true), 400, 1);
            Assert.Equal(AkriSystemProperties.Timestamp, violation.InvalidPropertyName);
            Assert.Equal("not-an-hlc", violation.InvalidPropertyValue);
        }

        [Fact]
        public void Validate_ApErrIsAcceptedAndIgnored()
        {
            MqttApplicationMessage data = ResponseMessage("d:0", new HybridLogicalClock());
            data.AddUserProperty(AkriSystemProperties.IsApplicationError, "true");
            MqttApplicationMessage status = ResponseMessage("s:0", null);
            status.AddUserProperty(AkriSystemProperties.Status, "500");
            status.AddUserProperty(AkriSystemProperties.IsApplicationError, "true");

            StreamPacketValidationResult dataResult = StreamHeaderCodec.ValidateIncomingPacket(data, isRequestDirection: false, isKnownCorrelation: true);
            StreamPacketValidationResult statusResult = StreamHeaderCodec.ValidateIncomingPacket(status, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(dataResult.IsValid);
            Assert.Empty(dataResult.Packet.ApplicationUserProperties);
            Assert.True(statusResult.IsValid);
            Assert.Empty(statusResult.Packet.ApplicationUserProperties);
        }

        #endregion

        #region Incoming validation: control and status rules

        [Theory]
        [InlineData("c:3:last", "last")]
        [InlineData("c:3:alive", "alive")]
        public void Validate_Control_IsValid(string value, string word)
        {
            HybridLogicalClock hlc = new(nodeId: "node-c");
            MqttApplicationMessage message = ResponseMessage(value, hlc);
            message.AddUserProperty("__future", "x");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal(StreamPacketKind.Control, result.Packet.Kind);
            Assert.Equal(word == "last" ? StreamControlWord.Last : StreamControlWord.Alive, result.Packet.ControlWord);
            Assert.Equal(hlc, result.Packet.Timestamp);
            Assert.Empty(result.Packet.ApplicationUserProperties);
        }

        [Theory]
        [InlineData("c:3:last")]
        [InlineData("s:3")]
        public void Validate_ControlOrStatusWithPayload_IsBadRequest(string value)
        {
            MqttApplicationMessage message = ControlOrStatus(value);
            message.Payload = new ReadOnlySequence<byte>([1]);

            AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 3);
        }

        [Theory]
        [InlineData("c:3:alive")]
        [InlineData("s:3")]
        public void Validate_ControlOrStatusWithContentType_IsBadRequest(string value)
        {
            MqttApplicationMessage message = ControlOrStatus(value);
            message.ContentType = "application/json";

            AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 3);
        }

        [Theory]
        [InlineData("c:3:last")]
        [InlineData("s:3")]
        public void Validate_ControlOrStatusWithPayloadFormatIndicator_IsBadRequest(string value)
        {
            MqttApplicationMessage message = ControlOrStatus(value);
            message.PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData;

            AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 3);
        }

        [Theory]
        [InlineData("c:3:last")]
        [InlineData("c:3:alive")]
        public void Validate_ControlWithApplicationUserProperty_IsBadRequest(string value)
        {
            MqttApplicationMessage message = ControlOrStatus(value);
            message.AddUserProperty("reason", "because");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 3);
            Assert.Equal("reason", violation.InvalidPropertyName);
            Assert.Equal("because", violation.InvalidPropertyValue);
        }

        [Fact]
        public void Validate_StatusWithoutStat_IsBadRequest()
        {
            MqttApplicationMessage message = ResponseMessage("s:2", null);

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 2);
            Assert.Equal(AkriSystemProperties.Status, violation.InvalidPropertyName);
        }

        [Theory]
        [InlineData("0499")]
        [InlineData("+499")]
        [InlineData("499 ")]
        [InlineData("abc")]
        [InlineData("")]
        public void Validate_StatusWithNonCanonicalStat_IsBadRequest(string stat)
        {
            MqttApplicationMessage message = ResponseMessage("s:2", null);
            message.AddUserProperty(AkriSystemProperties.Status, stat);

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 2);
            Assert.Equal(AkriSystemProperties.Status, violation.InvalidPropertyName);
            Assert.Equal(stat, violation.InvalidPropertyValue);
        }

        [Theory]
        [InlineData(400u)]
        [InlineData(408u)]
        [InlineData(412u)]
        [InlineData(429u)]
        [InlineData(777u)] // unrecognized codes are still well formed
        public void Validate_Status_IsValidAndExtractsStatus(uint stat)
        {
            MqttApplicationMessage message = RequestMessage("s:1:10", null);
            message.AddUserProperty(AkriSystemProperties.Status, stat.ToString(System.Globalization.CultureInfo.InvariantCulture));
            message.AddUserProperty(AkriSystemProperties.StatusMessage, "details");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal(StreamPacketKind.Status, result.Packet.Kind);
            Assert.Equal(stat, result.Packet.StatusCode);
            Assert.Equal("details", result.Packet.StatusMessage);
            Assert.Null(result.Packet.Timestamp);
        }

        [Theory]
        [InlineData(400u)]
        [InlineData(412u)]
        [InlineData(408u)]
        public void Validate_NonCancelStatusWithApplicationUserProperty_IsBadRequest(uint stat)
        {
            MqttApplicationMessage message = ResponseMessage("s:4", null);
            message.AddUserProperty(AkriSystemProperties.Status, stat.ToString(System.Globalization.CultureInfo.InvariantCulture));
            message.AddUserProperty("reason", "x");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 4);
            Assert.Equal("reason", violation.InvalidPropertyName);
        }

        [Fact]
        public void Validate_CancelStatus_ExtractsReasonUserProperties()
        {
            MqttApplicationMessage message = RequestMessage("s:0:10", null);
            message.AddUserProperty(AkriSystemProperties.Status, "499");
            message.AddUserProperty("reason", "user closed the dialog");
            message.AddUserProperty("operator", "alice");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorCodePropertyName, "NotAnError");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal(StreamStatusCode.Canceled, result.Packet.StatusCode);
            Assert.Equal(3, result.Packet.ApplicationUserProperties.Count);
            Assert.Equal("user closed the dialog", result.Packet.ApplicationUserProperties["reason"]);
            Assert.Equal("alice", result.Packet.ApplicationUserProperties["operator"]);
            Assert.Null(result.Packet.ApplicationErrorCode);
            Assert.False(result.Packet.ApplicationUserProperties.ContainsKey(StreamHeaderCodec.PartitionPropertyName));
        }

        [Fact]
        public void Validate_FailedStatusWithApplicationError_ExtractsCodeAndPayload()
        {
            MqttApplicationMessage message = ResponseMessage("s:0", null);
            message.AddUserProperty(AkriSystemProperties.Status, "500");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorCodePropertyName, "BadContinuationPointInvalid");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorPayloadPropertyName, "{\"node\":\"ns=2;s=x\"}");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal(StreamStatusCode.Failed, result.Packet.StatusCode);
            Assert.Equal("BadContinuationPointInvalid", result.Packet.ApplicationErrorCode);
            Assert.Equal("{\"node\":\"ns=2;s=x\"}", result.Packet.ApplicationErrorPayload);
            Assert.Empty(result.Packet.ApplicationUserProperties);
        }

        [Fact]
        public void Validate_FailedStatusWithCodeOnly_IsValid()
        {
            MqttApplicationMessage message = ResponseMessage("s:0", null);
            message.AddUserProperty(AkriSystemProperties.Status, "500");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorCodePropertyName, "Code");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal("Code", result.Packet.ApplicationErrorCode);
            Assert.Null(result.Packet.ApplicationErrorPayload);
        }

        [Fact]
        public void Validate_FailedStatusWithoutApplicationError_IsExecutionFailure()
        {
            MqttApplicationMessage message = ResponseMessage("s:0", null);
            message.AddUserProperty(AkriSystemProperties.Status, "500");
            message.AddUserProperty(AkriSystemProperties.StatusMessage, "handler threw");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Null(result.Packet.ApplicationErrorCode);
            Assert.Equal("handler threw", result.Packet.StatusMessage);
        }

        [Fact]
        public void Validate_FailedStatusWithPayloadButNoCode_IsBadRequest()
        {
            MqttApplicationMessage message = ResponseMessage("s:0", null);
            message.AddUserProperty(AkriSystemProperties.Status, "500");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorPayloadPropertyName, "{}");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 0);
            Assert.Equal(StreamHeaderCodec.ApplicationErrorCodePropertyName, violation.InvalidPropertyName);
        }

        [Fact]
        public void Validate_FailedStatusWithOtherApplicationUserProperty_IsBadRequest()
        {
            MqttApplicationMessage message = ResponseMessage("s:0", null);
            message.AddUserProperty(AkriSystemProperties.Status, "500");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorCodePropertyName, "Code");
            message.AddUserProperty("extra", "x");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 0);
            Assert.Equal("extra", violation.InvalidPropertyName);
        }

        [Fact]
        public void Validate_NonFailedStatusWithApplicationErrorCode_IsBadRequest()
        {
            MqttApplicationMessage message = ResponseMessage("s:0", null);
            message.AddUserProperty(AkriSystemProperties.Status, "408");
            message.AddUserProperty(StreamHeaderCodec.ApplicationErrorCodePropertyName, "Code");

            StreamProtocolViolation violation = AssertViolation(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true), 400, 0);
            Assert.Equal(StreamHeaderCodec.ApplicationErrorCodePropertyName, violation.InvalidPropertyName);
        }

        #endregion

        #region Incoming validation: unknown correlation and parsed header context

        [Theory]
        [InlineData("d:0", null, "none")]
        [InlineData("c:0:last", null, "none")]
        [InlineData("c:2:alive", null, "none")]
        [InlineData("s:0", "500", "none")]
        [InlineData("s:0", "499", "none")]
        [InlineData("s:0", "412", "none")]
        [InlineData("d:0", null, "qos0")]
        [InlineData("d:0", null, "badProtVer")]
        [InlineData("d:0", null, "noProtVer")]
        [InlineData("c:1:last", null, "noTs")]
        [InlineData("c:1:last", null, "strayProperty")]
        [InlineData("s:0", "400", "payload")]
        [InlineData("s:0", null, "none")]
        [InlineData("d:9:10", null, "none")] // response with timeout
        [InlineData("bogus", null, "none")]
        [InlineData(null, null, "none")]
        public void Validate_UnknownCorrelationResponse_IsAlwaysDiscarded(string? stream, string? stat, string mutation)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: false, stream, stat, mutation);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: false);

            AssertDiscarded(result);
            AssertParsedHeader(result, stream, isRequestDirection: false);
        }

        [Theory]
        [InlineData("c:1:alive:10:5", "none")]
        [InlineData("c:1:alive:10", "noTs")]
        [InlineData("c:1:alive:10", "qos0")]
        [InlineData("c:1:alive:10", "badProtVer")]
        [InlineData("c:1:alive:10", "noProtVer")]
        [InlineData("c:1:alive:10", "strayProperty")]
        [InlineData("c:1:alive:10", "payload")]
        [InlineData("c:1:alive:10", "noPartition")]
        [InlineData("c:1:alive:10", "noResponseTopic")]
        [InlineData("c:1:alive", "none")] // timeout missing
        [InlineData("c:01:alive:10", "none")] // non-canonical index
        public void Validate_UnknownCorrelationRequestAlive_IsDiscarded(string stream, string mutation)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, stream, null, mutation);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            AssertDiscarded(result);
            AssertParsedHeader(result, stream, isRequestDirection: true);
        }

        [Theory]
        [InlineData("s:0:10", "500", "none")]
        [InlineData("s:0:10", "408", "none")]
        [InlineData("s:0:10", "412", "none")]
        [InlineData("s:0:10", "429", "none")]
        [InlineData("s:0:10", "400", "none")]
        [InlineData("s:0:10", null, "none")]
        [InlineData("s:0:10", "0499", "none")] // not canonical, so not a Canceled
        [InlineData("s:0:10", "500", "badProtVer")]
        [InlineData("s:0:10", "500", "noProtVer")]
        [InlineData("s:0:10", "408", "qos0")]
        [InlineData("s:0:10", "412", "payload")]
        [InlineData("s:0:10", "429", "strayProperty")]
        [InlineData("s:0:10", "500", "noPartition")]
        [InlineData("s:0", "500", "none")] // timeout missing
        public void Validate_UnknownCorrelationRequestNonCanceledStatus_IsDiscarded(string stream, string? stat, string mutation)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, stream, stat, mutation);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            AssertDiscarded(result);
            AssertParsedHeader(result, stream, isRequestDirection: true);
        }

        [Fact]
        public void Validate_UnknownCorrelationRequestCanceled_IsAccepted()
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, "s:0:10:5", "499", "none");
            message.AddUserProperty("reason", "user closed the dialog");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            Assert.True(result.IsValid);
            Assert.Equal(StreamStatusCode.Canceled, result.Packet.StatusCode);
            Assert.Equal(StreamHeader.ForStatus(0, 10, 5), result.ParsedHeader);
            Assert.Equal("user closed the dialog", result.Packet.ApplicationUserProperties["reason"]);
        }

        [Theory]
        [InlineData("s:0:10", "qos0", 400u)]
        [InlineData("s:0:10", "badProtVer", 505u)]
        [InlineData("s:0:10", "noProtVer", 505u)]
        [InlineData("s:0:10", "payload", 400u)]
        [InlineData("s:0:10", "noPartition", 400u)]
        [InlineData("s:0", "none", 400u)] // timeout missing
        [InlineData("s:01:10", "none", 400u)] // non-canonical index
        public void Validate_UnknownCorrelationRequestMalformedCanceled_IsProtocolViolation(string stream, string mutation, uint expectedStatus)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, stream, "499", mutation);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            AssertViolation(result, expectedStatus, 0);
            AssertParsedHeader(result, stream, isRequestDirection: true);
        }

        [Theory]
        [InlineData("d:0:10")]
        [InlineData("d:4:10:5")] // takeover; strict completeness is decided by the caller
        [InlineData("c:2:last:10")] // Incomplete is decided by the caller
        [InlineData("c:0:last:10")] // a request stream with no entries is decided by the caller
        public void Validate_UnknownCorrelationRequestDataOrLast_IsValid(string stream)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, stream, null, "none");

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            Assert.True(result.IsValid);
            AssertParsedHeader(result, stream, isRequestDirection: true);
        }

        [Theory]
        [InlineData("d:0:10", "qos0", 400u, 0u)]
        [InlineData("d:3:10", "badProtVer", 505u, 3u)]
        [InlineData("d:3:10", "noProtVer", 505u, 3u)]
        [InlineData("d:0:10", "noTs", 400u, 0u)]
        [InlineData("d:0:10", "noPartition", 400u, 0u)]
        [InlineData("d:5", "none", 400u, 5u)] // timeout missing
        [InlineData("c:2:last:10", "qos0", 400u, 2u)]
        [InlineData("c:2:last:10", "badProtVer", 505u, 2u)]
        [InlineData("c:2:last:10", "noTs", 400u, 2u)]
        [InlineData("c:2:last:10", "payload", 400u, 2u)]
        [InlineData("c:2:last:10", "strayProperty", 400u, 2u)]
        [InlineData("c:2:last", "none", 400u, 2u)] // timeout missing
        [InlineData(null, "none", 400u, 0u)]
        [InlineData("", "none", 400u, 0u)]
        [InlineData("bogus", "none", 400u, 0u)]
        [InlineData("s", "none", 400u, 0u)]
        [InlineData("c:2:cancel:10", "none", 400u, 2u)]
        [InlineData("x:1:alive:10", "none", 400u, 1u)]
        public void Validate_UnknownCorrelationRequestDataLastOrUnreadableStream_IsValidated(string? stream, string mutation, uint expectedStatus, uint expectedIndex)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, stream, null, mutation);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: false);

            AssertViolation(result, expectedStatus, expectedIndex);
            AssertParsedHeader(result, stream, isRequestDirection: true);
        }

        [Theory]
        [InlineData("c:1:alive:10", null, "qos0", 400u)]
        [InlineData("c:1:alive:10", null, "noTs", 400u)]
        [InlineData("s:0:10", "500", "badProtVer", 505u)]
        [InlineData("s:0:10", null, "none", 400u)]
        public void Validate_KnownCorrelationRequestMalformedAliveOrStatus_IsProtocolViolation(string stream, string? stat, string mutation, uint expectedStatus)
        {
            MqttApplicationMessage message = BuildMessage(isRequestDirection: true, stream, stat, mutation);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            AssertViolation(result, expectedStatus, StreamHeaderCodec.GetDiagnosticIndex(stream));
            AssertParsedHeader(result, stream, isRequestDirection: true);
        }

        [Fact]
        public void Validate_ProtocolViolation_ExposesParsedHeader()
        {
            MqttApplicationMessage message = RequestMessage("d:6:10:5", new HybridLogicalClock());
            message.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);

            AssertViolation(result, 400, 6);
            Assert.Equal(StreamHeader.ForData(6, 10, 5), result.ParsedHeader);
        }

        [Fact]
        public void Validate_ValidPacket_ExposesParsedHeader()
        {
            MqttApplicationMessage message = ResponseMessage("c:4:last", new HybridLogicalClock());

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);

            Assert.True(result.IsValid);
            Assert.Equal(StreamHeader.ForControl(4, StreamControlWord.Last), result.ParsedHeader);
            Assert.Equal(result.Packet.Header, result.ParsedHeader);
        }

        #endregion

        #region Outgoing builder

        [Fact]
        public void Build_RequestData_CarriesAllRequiredProperties()
        {
            HybridLogicalClock hlc = new(DateTime.UtcNow, 1, "node-a");
            MqttApplicationMessage message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = CommandTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForData(0, 7200, 10),
                IsRequestDirection = true,
                MessageExpirySeconds = 30,
                ResponseTopic = ResponseTopic,
                Partition = InvokerClientId,
                SourceId = InvokerClientId,
                Timestamp = hlc,
                Payload = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("payload")),
                ContentType = "text/plain",
                PayloadFormatIndicator = MqttPayloadFormatIndicator.CharacterData,
                UserProperties = new Dictionary<string, string> { ["color"] = "blue" },
            });

            Assert.Equal(CommandTopic, message.Topic);
            Assert.Equal(MqttQualityOfServiceLevel.AtLeastOnce, message.QualityOfServiceLevel);
            Assert.Equal(CorrelationId.ToByteArray(), message.CorrelationData);
            Assert.Equal(30u, message.MessageExpiryInterval);
            Assert.Equal(ResponseTopic, message.ResponseTopic);
            Assert.Equal("text/plain", message.ContentType);
            Assert.Equal(MqttPayloadFormatIndicator.CharacterData, message.PayloadFormatIndicator);
            Assert.Equal("payload", message.ConvertPayloadToString());
            Assert.Equal("1.0", GetUserProperty(message, AkriSystemProperties.ProtocolVersion));
            Assert.Equal(StreamingVersion.VersionString, GetUserProperty(message, AkriSystemProperties.ProtocolVersion));
            Assert.Equal("d:0:7200:10", GetUserProperty(message, StreamHeaderCodec.StreamPropertyName));
            Assert.Equal(InvokerClientId, GetUserProperty(message, StreamHeaderCodec.PartitionPropertyName));
            Assert.Equal(InvokerClientId, GetUserProperty(message, AkriSystemProperties.SourceId));
            Assert.Equal(hlc.EncodeToString(), GetUserProperty(message, AkriSystemProperties.Timestamp));
            Assert.Equal("blue", GetUserProperty(message, "color"));
            AssertNoForbiddenProperties(message);

            StreamPacketValidationResult roundTrip = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);
            Assert.True(roundTrip.IsValid);
            Assert.Equal("blue", roundTrip.Packet.ApplicationUserProperties["color"]);
        }

        [Fact]
        public void Build_ResponseControl_OmitsRequestOnlyProperties()
        {
            MqttApplicationMessage message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = ResponseTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForControl(7, StreamControlWord.Last),
                IsRequestDirection = false,
                MessageExpirySeconds = 12,
                Timestamp = new HybridLogicalClock(nodeId: "node-b"),
            });

            Assert.Equal("c:7:last", GetUserProperty(message, StreamHeaderCodec.StreamPropertyName));
            Assert.Null(message.ResponseTopic);
            Assert.Null(GetUserProperty(message, StreamHeaderCodec.PartitionPropertyName));
            Assert.Null(GetUserProperty(message, AkriSystemProperties.SourceId));
            Assert.True(message.Payload.IsEmpty);
            Assert.Null(message.ContentType);
            AssertNoForbiddenProperties(message);
            Assert.True(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true).IsValid);
        }

        [Fact]
        public void Build_RequestAlive_RoundTrips()
        {
            MqttApplicationMessage message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = CommandTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForControl(1, StreamControlWord.Alive, 7189, 10),
                IsRequestDirection = true,
                MessageExpirySeconds = 10,
                ResponseTopic = ResponseTopic,
                Partition = InvokerClientId,
                Timestamp = new HybridLogicalClock(nodeId: "node-a"),
            });

            Assert.Equal("c:1:alive:7189:10", GetUserProperty(message, StreamHeaderCodec.StreamPropertyName));
            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);
            Assert.True(result.IsValid);
            Assert.Equal(StreamControlWord.Alive, result.Packet.ControlWord);
        }

        [Fact]
        public void Build_FailedStatus_CarriesApplicationErrorAndRoundTrips()
        {
            MqttApplicationMessage message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = ResponseTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForStatus(0),
                IsRequestDirection = false,
                MessageExpirySeconds = 5,
                StatusCode = StreamStatusCode.Failed,
                StatusMessage = "boom",
                ApplicationErrorCode = "Code",
                ApplicationErrorPayload = "{}",
                Timestamp = new HybridLogicalClock(),
            });

            Assert.Equal("s:0", GetUserProperty(message, StreamHeaderCodec.StreamPropertyName));
            Assert.Equal("500", GetUserProperty(message, AkriSystemProperties.Status));
            Assert.Equal("boom", GetUserProperty(message, AkriSystemProperties.StatusMessage));
            Assert.Equal("Code", GetUserProperty(message, StreamHeaderCodec.ApplicationErrorCodePropertyName));
            Assert.Equal("{}", GetUserProperty(message, StreamHeaderCodec.ApplicationErrorPayloadPropertyName));
            Assert.Null(GetUserProperty(message, AkriSystemProperties.Timestamp));
            AssertNoForbiddenProperties(message);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: false, isKnownCorrelation: true);
            Assert.True(result.IsValid);
            Assert.Equal("Code", result.Packet.ApplicationErrorCode);
            Assert.Equal("{}", result.Packet.ApplicationErrorPayload);
        }

        [Fact]
        public void Build_CancelStatus_CarriesReasonUserPropertiesAndRoundTrips()
        {
            MqttApplicationMessage message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = CommandTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForStatus(0, 42),
                IsRequestDirection = true,
                MessageExpirySeconds = 42,
                ResponseTopic = ResponseTopic,
                Partition = InvokerClientId,
                StatusCode = StreamStatusCode.Canceled,
                UserProperties = new Dictionary<string, string> { ["reason"] = "shutdown" },
            });

            Assert.Equal("s:0:42", GetUserProperty(message, StreamHeaderCodec.StreamPropertyName));
            Assert.Equal("499", GetUserProperty(message, AkriSystemProperties.Status));
            AssertNoForbiddenProperties(message);

            StreamPacketValidationResult result = StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true);
            Assert.True(result.IsValid);
            Assert.Equal("shutdown", result.Packet.ApplicationUserProperties["reason"]);
        }

        [Fact]
        public void Build_VersionViolationStatus_CarriesVersionDiagnostics()
        {
            MqttApplicationMessage incoming = ResponseMessage("d:3", new HybridLogicalClock());
            RemoveUserProperty(incoming, AkriSystemProperties.ProtocolVersion);
            incoming.AddUserProperty(AkriSystemProperties.ProtocolVersion, "2.0");
            StreamPacketValidationResult validation = StreamHeaderCodec.ValidateIncomingPacket(incoming, isRequestDirection: false, isKnownCorrelation: true);
            Assert.True(validation.IsProtocolViolation);

            MqttApplicationMessage message = StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = CommandTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForStatus(validation.Violation.ReferenceIndex, 9),
                IsRequestDirection = true,
                MessageExpirySeconds = 9,
                ResponseTopic = ResponseTopic,
                Partition = InvokerClientId,
                Violation = validation.Violation,
            });

            Assert.Equal("s:3:9", GetUserProperty(message, StreamHeaderCodec.StreamPropertyName));
            Assert.Equal("505", GetUserProperty(message, AkriSystemProperties.Status));
            Assert.Equal("1", GetUserProperty(message, AkriSystemProperties.SupportedMajorProtocolVersions));
            Assert.Equal("2.0", GetUserProperty(message, AkriSystemProperties.RequestedProtocolVersion));
            Assert.Equal(AkriSystemProperties.ProtocolVersion, GetUserProperty(message, AkriSystemProperties.InvalidPropertyName));
            Assert.NotNull(GetUserProperty(message, AkriSystemProperties.StatusMessage));
            AssertNoForbiddenProperties(message);
            Assert.True(StreamHeaderCodec.ValidateIncomingPacket(message, isRequestDirection: true, isKnownCorrelation: true).IsValid);
        }

        [Theory]
        [InlineData("__custom")]
        [InlineData("__stream")]
        [InlineData("$partition")]
        [InlineData("$high_priority")]
        public void Build_ReservedUserPropertyName_Throws(string name)
        {
            AkriMqttException ex = Assert.Throws<AkriMqttException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket
            {
                Topic = ResponseTopic,
                CorrelationData = CorrelationId.ToByteArray(),
                Header = StreamHeader.ForData(0),
                IsRequestDirection = false,
                MessageExpirySeconds = 5,
                Timestamp = new HybridLogicalClock(),
                UserProperties = new Dictionary<string, string> { [name] = "x" },
            }));
            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, ex.Kind);
        }

        [Fact]
        public void Build_InvalidCombinations_Throw()
        {
            byte[] correlation = CorrelationId.ToByteArray();
            HybridLogicalClock hlc = new();

            // Request direction without a timeout, and response direction with one.
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = CommandTopic, CorrelationData = correlation, Header = StreamHeader.ForData(0), IsRequestDirection = true, MessageExpirySeconds = 5, ResponseTopic = ResponseTopic, Partition = InvokerClientId, Timestamp = hlc }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForData(0, 5), IsRequestDirection = false, MessageExpirySeconds = 5, Timestamp = hlc }));

            // Request direction without routing properties.
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = CommandTopic, CorrelationData = correlation, Header = StreamHeader.ForData(0, 5), IsRequestDirection = true, MessageExpirySeconds = 5, ResponseTopic = ResponseTopic, Timestamp = hlc }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = CommandTopic, CorrelationData = correlation, Header = StreamHeader.ForData(0, 5), IsRequestDirection = true, MessageExpirySeconds = 5, Partition = InvokerClientId, Timestamp = hlc }));

            // Zero expiry, missing timestamp on data/control.
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForData(0), IsRequestDirection = false, MessageExpirySeconds = 0, Timestamp = hlc }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForControl(0, StreamControlWord.Last), IsRequestDirection = false, MessageExpirySeconds = 5 }));

            // Control with payload or user properties.
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForControl(0, StreamControlWord.Last), IsRequestDirection = false, MessageExpirySeconds = 5, Timestamp = hlc, Payload = new ReadOnlySequence<byte>([1]) }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForControl(0, StreamControlWord.Alive), IsRequestDirection = false, MessageExpirySeconds = 5, Timestamp = hlc, UserProperties = new Dictionary<string, string> { ["a"] = "b" } }));

            // Status without a code, with a content type, with user properties on a non-cancel, or with AppErr on a non-failure.
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForStatus(0), IsRequestDirection = false, MessageExpirySeconds = 5 }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForStatus(0), IsRequestDirection = false, MessageExpirySeconds = 5, StatusCode = 499, ContentType = "text/plain" }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForStatus(0), IsRequestDirection = false, MessageExpirySeconds = 5, StatusCode = 500, UserProperties = new Dictionary<string, string> { ["a"] = "b" } }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForStatus(0), IsRequestDirection = false, MessageExpirySeconds = 5, StatusCode = 408, ApplicationErrorCode = "Code" }));
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForStatus(0), IsRequestDirection = false, MessageExpirySeconds = 5, StatusCode = 500, ApplicationErrorPayload = "{}" }));

            // Status properties on a data message.
            Assert.Throws<ArgumentException>(() => StreamHeaderCodec.BuildOutgoingMessage(new StreamOutgoingPacket { Topic = ResponseTopic, CorrelationData = correlation, Header = StreamHeader.ForData(0), IsRequestDirection = false, MessageExpirySeconds = 5, Timestamp = hlc, StatusCode = 500 }));
        }

        #endregion

        #region Helpers

        private static void AssertHeader(StreamHeader header, char tag, uint index, string? word, uint? timeout, uint? liveness)
        {
            StreamPacketKind expectedKind = tag switch
            {
                'd' => StreamPacketKind.Data,
                'c' => StreamPacketKind.Control,
                _ => StreamPacketKind.Status,
            };
            StreamControlWord? expectedWord = word switch
            {
                "last" => StreamControlWord.Last,
                "alive" => StreamControlWord.Alive,
                _ => null,
            };

            Assert.Equal(expectedKind, header.Kind);
            Assert.Equal(index, header.Index);
            Assert.Equal(expectedWord, header.ControlWord);
            Assert.Equal(timeout, header.TimeoutSeconds);
            Assert.Equal(liveness, header.LivenessIntervalSeconds);
        }

        private static StreamProtocolViolation AssertViolation(StreamPacketValidationResult result, uint expectedStatus, uint expectedIndex)
        {
            Assert.True(result.IsProtocolViolation, $"Expected a protocol violation but got {result.Disposition}.");
            Assert.Null(result.Packet);
            Assert.Equal(CorrelationId, result.CorrelationId);
            Assert.Equal(expectedStatus, result.Violation.StatusCode);
            Assert.Equal(expectedIndex, result.Violation.ReferenceIndex);
            Assert.False(string.IsNullOrEmpty(result.Violation.StatusMessage));
            return result.Violation;
        }

        private static void AssertNoForbiddenProperties(MqttApplicationMessage message)
        {
            Assert.Null(GetUserProperty(message, "$high_priority"));
            Assert.Null(GetUserProperty(message, AkriSystemProperties.IsApplicationError));
        }

        private static void AssertDiscarded(StreamPacketValidationResult result)
        {
            Assert.Equal(StreamPacketDisposition.DiscardSilently, result.Disposition);
            Assert.False(result.IsValid);
            Assert.False(result.IsProtocolViolation);
            Assert.Null(result.Packet);
            Assert.Null(result.Violation);
            Assert.Equal(CorrelationId, result.CorrelationId);
            Assert.False(string.IsNullOrEmpty(result.DiscardReason));
        }

        private static void AssertParsedHeader(StreamPacketValidationResult result, string? stream, bool isRequestDirection)
        {
            if (StreamHeaderCodec.TryParseStreamHeader(stream, isRequestDirection, out StreamHeader expected))
            {
                Assert.Equal(expected, result.ParsedHeader);
            }
            else
            {
                Assert.Null(result.ParsedHeader);
            }
        }

        /// <summary>
        /// Builds a message for <paramref name="stream"/> (with an HLC timestamp unless it is a status) and an optional
        /// <c>__stat</c>, then applies one named defect.
        /// </summary>
        private static MqttApplicationMessage BuildMessage(bool isRequestDirection, string? stream, string? stat, string mutation)
        {
            HybridLogicalClock? timestamp = stream != null && stream.StartsWith('s') ? null : new HybridLogicalClock();
            MqttApplicationMessage message = isRequestDirection ? RequestMessage(stream, timestamp) : ResponseMessage(stream, timestamp);
            if (stat != null)
            {
                message.AddUserProperty(AkriSystemProperties.Status, stat);
            }

            switch (mutation)
            {
                case "none":
                    break;
                case "qos0":
                    message.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
                    break;
                case "badProtVer":
                    RemoveUserProperty(message, AkriSystemProperties.ProtocolVersion);
                    message.AddUserProperty(AkriSystemProperties.ProtocolVersion, "2.0");
                    break;
                case "noProtVer":
                    RemoveUserProperty(message, AkriSystemProperties.ProtocolVersion);
                    break;
                case "noTs":
                    RemoveUserProperty(message, AkriSystemProperties.Timestamp);
                    break;
                case "noPartition":
                    RemoveUserProperty(message, StreamHeaderCodec.PartitionPropertyName);
                    break;
                case "noResponseTopic":
                    message.ResponseTopic = null;
                    break;
                case "payload":
                    message.Payload = new ReadOnlySequence<byte>([1]);
                    break;
                case "strayProperty":
                    message.AddUserProperty("reason", "stray");
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "Unknown mutation.");
            }

            return message;
        }

        private static MqttApplicationMessage RequestMessage(string? stream, HybridLogicalClock? timestamp, string? partition = InvokerClientId)
        {
            MqttApplicationMessage message = BaseMessage(CommandTopic, stream, timestamp);
            message.ResponseTopic = ResponseTopic;
            if (partition != null)
            {
                message.AddUserProperty(StreamHeaderCodec.PartitionPropertyName, partition);
            }

            return message;
        }

        private static MqttApplicationMessage ResponseMessage(string? stream, HybridLogicalClock? timestamp) =>
            BaseMessage(ResponseTopic, stream, timestamp);

        private static MqttApplicationMessage ControlOrStatus(string stream)
        {
            bool isStatus = stream.StartsWith('s');
            MqttApplicationMessage message = ResponseMessage(stream, isStatus ? null : new HybridLogicalClock());
            if (isStatus)
            {
                message.AddUserProperty(AkriSystemProperties.Status, "412");
            }

            return message;
        }

        private static MqttApplicationMessage BaseMessage(string topic, string? stream, HybridLogicalClock? timestamp)
        {
            MqttApplicationMessage message = new(topic, MqttQualityOfServiceLevel.AtLeastOnce)
            {
                CorrelationData = CorrelationId.ToByteArray(),
                MessageExpiryInterval = 10,
            };
            message.AddUserProperty(AkriSystemProperties.ProtocolVersion, "1.0");
            if (stream != null)
            {
                message.AddUserProperty(StreamHeaderCodec.StreamPropertyName, stream);
            }

            if (timestamp != null)
            {
                message.AddUserProperty(AkriSystemProperties.Timestamp, timestamp.EncodeToString());
            }

            return message;
        }

        private static void RemoveUserProperty(MqttApplicationMessage message, string name) =>
            message.UserProperties!.RemoveAll(p => p.Name == name);

        private static string? GetUserProperty(MqttApplicationMessage message, string name) =>
            message.UserProperties?.FirstOrDefault(p => p.Name == name)?.Value;

        #endregion
    }
}
