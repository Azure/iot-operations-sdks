// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.JSON;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class StreamHeaderCodecTests
    {
        private const string InvalidName = "__propName";
        private const string InvalidValue = "__propVal";

        private static readonly string Timestamp = new HybridLogicalClock().EncodeToString();
        private static readonly Utf8JsonSerializer Serializer = new();

        [Theory]
        [InlineData("d:0", false, "Data", 0u, null, null)]
        [InlineData("d:4294967295", false, "Data", uint.MaxValue, null, null)]
        [InlineData("c:7:last", false, "Last", 7u, null, null)]
        [InlineData("c:7:alive", false, "Alive", 7u, null, null)]
        [InlineData("s:3", false, "Status", 3u, null, null)]
        [InlineData("d:0:10", true, "Data", 0u, 10u, null)]
        [InlineData("c:4:last:6", true, "Last", 4u, 6u, null)]
        [InlineData("c:1:alive:7189:10", true, "Alive", 1u, 7189u, 10u)]
        [InlineData("s:0:10:5", true, "Status", 0u, 10u, 5u)]
        public void DecodesEachForm(string stream, bool fromInvoker, string formName, uint index, uint? timeout, uint? liveness)
        {
            StreamForm form = Enum.Parse<StreamForm>(formName);
            StreamPacket<string> packet = Decode(stream, fromInvoker);

            Assert.Null(packet.Violation);
            Assert.Equal(form, packet.Form);
            Assert.Equal(index, packet.Index);
            Assert.Equal(timeout, packet.Timeout);
            Assert.Equal(liveness, packet.Liveness);
            Assert.Equal(fromInvoker ? "clients/inv/t" : null, packet.ResponseTopic);
            Assert.Equal(form == StreamForm.Data ? "x" : null, packet.Payload);
            Assert.Equal(form == StreamForm.Status ? 499 : 0, packet.Status);
            Assert.Equal(form == StreamForm.Status ? null : Timestamp, packet.Timestamp?.EncodeToString());
        }

        [Theory]
        [InlineData("d")]
        [InlineData("d:")]
        [InlineData("d:01")]
        [InlineData("d:00")]
        [InlineData("d:-1")]
        [InlineData("d:+1")]
        [InlineData("d: 1")]
        [InlineData("d:1 ")]
        [InlineData("d:1.0")]
        [InlineData("d:0x1")]
        [InlineData("d:\u0663")]
        [InlineData("d:4294967296")]
        [InlineData("D:0")]
        [InlineData("x:0")]
        [InlineData("c:0")]
        [InlineData("c:0:end")]
        [InlineData("c:0:LAST")]
        [InlineData("c:last:0")]
        [InlineData("s:0:")]
        [InlineData("d:0:1:2:3")]
        [InlineData("d:7:x")]
        [InlineData("c:7:last:01")]
        public void MalformedStreamIsBadRequestAboutIndexZero(string stream)
        {
            StreamPacket<string> packet = Decode(stream, fromInvoker: false);

            Assert.Null(packet.Form);
            Assert.Equal(0u, packet.Index);
            AssertViolation(packet, 400, 0, AkriSystemProperties.Stream, stream);
        }

        [Theory]
        [InlineData("d:7:x")]
        [InlineData("d:07")]
        public void ViolationFoundBeforeTheStreamCheckStillRepliesAboutIndexZeroWhenStreamIsUnreadable(string stream)
        {
            Assert.Equal(0u, Decode(stream, fromInvoker: false, m => Remove(m, "__protVer")).Violation?.Index);
            Assert.Equal(0u, Decode(stream, fromInvoker: true, m => m.ResponseTopic = null).Violation?.Index);
        }

        [Theory]
        [InlineData("d:5", true, 5u)]
        [InlineData("d:5:10", false, 5u)]
        [InlineData("c:2:last:10:7", false, 2u)]
        [InlineData("d:5:0", true, 5u)]
        [InlineData("d:5:10:0", true, 5u)]
        public void DirectionFieldsMustMatchTheDirection(string stream, bool fromInvoker, uint index)
        {
            AssertViolation(Decode(stream, fromInvoker), 400, index, AkriSystemProperties.Stream, stream);
        }

        [Fact]
        public void MissingStreamIsBadRequestWithoutValue()
        {
            StreamPacket<string> packet = Decode("d:0", fromInvoker: false, m => Remove(m, AkriSystemProperties.Stream));

            AssertViolation(packet, 400, 0, AkriSystemProperties.Stream, null);
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("2.0", "2.0")]
        [InlineData("abc", "abc")]
        public void UnsupportedOrMissingVersionIs505(string? version, string? requested)
        {
            StreamPacket<string> packet = Decode("d:4", fromInvoker: false, m => Replace(m, "__protVer", version));

            Assert.Equal(505, packet.Violation?.Code);
            Assert.Equal(4u, packet.Violation!.Index);
            Assert.Equal("1", packet.Violation.Properties!["__supProtMajVer"]);
            Assert.Equal(requested, packet.Violation.Properties.GetValueOrDefault("__requestProtVer"));
        }

        [Fact]
        public void LaterMinorVersionIsAccepted()
        {
            Assert.Null(Decode("d:0", fromInvoker: false, m => Replace(m, "__protVer", "1.7")).Violation);
        }

        [Fact]
        public void QosZeroIsBadRequest()
        {
            StreamPacket<string> packet = Decode("c:2:alive", fromInvoker: false, m => m.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce);

            AssertViolation(packet, 400, 2, "QoS", "0");
        }

        [Theory]
        [InlineData("d:1", null)]
        [InlineData("c:1:last", null)]
        [InlineData("c:1:alive", null)]
        [InlineData("d:1", "not-a-timestamp")]
        [InlineData("c:1:alive", "1:2")]
        [InlineData("d:1", "1e300:00000:node")]
        [InlineData("c:1:last", "253402300800000:00000:node")]
        public void DataAndControlNeedAValidTimestamp(string stream, string? timestamp)
        {
            StreamPacket<string> packet = Decode(stream, fromInvoker: false, m => Replace(m, AkriSystemProperties.Timestamp, timestamp));

            AssertViolation(packet, 400, 1, AkriSystemProperties.Timestamp, timestamp);
        }

        [Fact]
        public void StatusNeedsNoTimestamp()
        {
            Assert.Null(Decode("s:0", fromInvoker: false, m => Remove(m, AkriSystemProperties.Timestamp)).Violation);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("4x")]
        [InlineData("0499")]
        [InlineData("-1")]
        public void StatusNeedsAValidCode(string? status)
        {
            StreamPacket<string> packet = Decode("s:3", fromInvoker: false, m => Replace(m, AkriSystemProperties.Status, status));

            AssertViolation(packet, 400, 3, AkriSystemProperties.Status, status);
        }

        [Theory]
        [InlineData("c:1:last")]
        [InlineData("c:1:alive")]
        [InlineData("s:1")]
        public void ControlAndStatusCarryNoPayload(string stream)
        {
            StreamPacket<string> packet = Decode(stream, fromInvoker: false, m => m.Payload = new(Encoding.UTF8.GetBytes("\"x\"")));

            Assert.Equal(400, packet.Violation?.Code);
            Assert.Equal(1u, packet.Violation!.Index);
            Assert.Null(packet.Violation.Properties);
        }

        [Fact]
        public void UnsupportedContentTypeIs415()
        {
            StreamPacket<string> packet = Decode("d:2", fromInvoker: false, m => m.ContentType = "text/plain");

            AssertViolation(packet, 415, 2, "Content Type", "text/plain");
        }

        [Fact]
        public void UndeserializablePayloadIsBadRequest()
        {
            StreamPacket<string> packet = Decode("d:2", fromInvoker: false, m => m.Payload = new(Encoding.UTF8.GetBytes("{")));

            Assert.Equal(400, packet.Violation?.Code);
            Assert.Equal(2u, packet.Violation!.Index);
            Assert.Null(packet.Violation.Properties);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("clients/+/t")]
        [InlineData("")]
        public void RequestDirectionNeedsAValidResponseTopic(string? responseTopic)
        {
            StreamPacket<string> packet = Decode("d:0:10", fromInvoker: true, m => m.ResponseTopic = responseTopic);

            Assert.Null(packet.ResponseTopic);
            AssertViolation(packet, 400, 0, "Response Topic", responseTopic);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(new byte[] { 1, 2, 3 })]
        public void UnusableCorrelationIsDiscarded(byte[]? correlation)
        {
            Assert.Null(StreamHeaderCodec.Decode<string>(Message("d:0", fromInvoker: false, m => m.CorrelationData = correlation), fromInvoker: false, Serializer));
        }

        [Fact]
        public void ApplicationErrorFlagIsIgnored()
        {
            Assert.Null(Decode("d:0", fromInvoker: false, m => m.AddUserProperty(AkriSystemProperties.IsApplicationError, "true")).Violation);
        }

        [Theory]
        [InlineData("d", 3u, null, null, "d:3")]
        [InlineData("d", 0u, 10u, null, "d:0:10")]
        [InlineData("last", 4u, 6u, null, "c:4:last:6")]
        [InlineData("alive", 1u, 7189u, 10u, "c:1:alive:7189:10")]
        [InlineData("s", 0u, 10u, null, "s:0:10")]
        public void FormatsStreamValues(string kind, uint index, uint? timeout, uint? liveness, string expected)
        {
            string value = kind switch
            {
                "d" => StreamHeaderCodec.Data(index, timeout, liveness),
                "s" => StreamHeaderCodec.Status(index, timeout, liveness),
                _ => StreamHeaderCodec.Control(index, kind == "last", timeout, liveness),
            };

            Assert.Equal(expected, value);
        }

        [Fact]
        public void BuiltMessagesDecode()
        {
            byte[] correlation = Guid.NewGuid().ToByteArray();
            MqttApplicationMessage data = StreamHeaderCodec.Create("t", correlation, StreamHeaderCodec.Data(9, 30, 5), 12);
            StreamHeaderCodec.AddRequestProperties(data, "clients/inv/t", "inv");
            StreamHeaderCodec.AddPayload(data, Serializer.ToBytes("x"), new() { ["k"] = "v" });
            data.AddUserProperty(AkriSystemProperties.Timestamp, Timestamp);

            StreamPacket<string> packet = Decode(data, fromInvoker: true);

            Assert.Null(packet.Violation);
            Assert.Equal(StreamForm.Data, packet.Form);
            Assert.Equal(9u, packet.Index);
            Assert.Equal(30u, packet.Timeout);
            Assert.Equal(5u, packet.Liveness);
            Assert.Equal("x", packet.Payload);
            Assert.Equal(new Guid(correlation), packet.CorrelationId);
            Assert.Equal(12u, data.MessageExpiryInterval);
            Assert.Equal("inv", StreamHeaderCodec.Property(data, "$partition"));
            Assert.Equal("inv", StreamHeaderCodec.Property(data, "__srcId"));
            Assert.Equal(new Dictionary<string, string> { ["k"] = "v" }, StreamHeaderCodec.UserData(data));

            MqttApplicationMessage status = StreamHeaderCodec.Create("t", correlation, StreamHeaderCodec.Status(3, null, null), 1);
            StreamHeaderCodec.AddStatus(status, new StatusReply(429, 3, "full", new() { ["extra"] = "1" }));

            StreamPacket<string> statusPacket = Decode(status, fromInvoker: false);

            Assert.Null(statusPacket.Violation);
            Assert.Equal(StreamForm.Status, statusPacket.Form);
            Assert.Equal(3u, statusPacket.Index);
            Assert.Equal(429, statusPacket.Status);
            Assert.Equal("full", StreamHeaderCodec.Property(status, AkriSystemProperties.StatusMessage));
            Assert.Equal("1", StreamHeaderCodec.Property(status, "extra"));
        }

        [Theory]
        [InlineData("__custom")]
        [InlineData("$custom")]
        public void ReservedUserPropertyNamesAreRejected(string name)
        {
            MqttApplicationMessage message = new("t");

            AkriMqttException error = Assert.Throws<AkriMqttException>(() => StreamHeaderCodec.AddUserProperties(message, new() { [name] = "v" }));

            Assert.Equal(AkriMqttErrorKind.ConfigurationInvalid, error.Kind);
            Assert.Null(message.UserProperties);
        }

        [Fact]
        public void UserDataExcludesReservedNames()
        {
            MqttApplicationMessage message = new("t");
            message.AddUserProperty(AkriSystemProperties.Stream, "d:0");
            message.AddUserProperty("$partition", "p");
            message.AddUserProperty("AppErrCode", "e");
            message.AddUserProperty("k", "v");

            Assert.Equal(new Dictionary<string, string> { ["AppErrCode"] = "e", ["k"] = "v" }, StreamHeaderCodec.UserData(message));
        }

        [Theory]
        [InlineData(0, 1u)]
        [InlineData(100, 1u)]
        [InlineData(1000, 1u)]
        [InlineData(1001, 2u)]
        [InlineData(4_294_967_000, 4_294_967u)]
        public void WholeSecondsRoundsUpAndIsNeverZero(long milliseconds, uint expected)
        {
            Assert.Equal(expected, StreamHeaderCodec.WholeSeconds(TimeSpan.FromMilliseconds(milliseconds)));
        }

        [Fact]
        public void FailedReplyCarriesTheApplicationErrorHeaders()
        {
            StatusReply withPayload = StreamHeaderCodec.FailedReply(new StreamingApplicationException("code", "{}", "msg"));
            StatusReply withoutPayload = StreamHeaderCodec.FailedReply(new StreamingApplicationException("code"));
            StatusReply execution = StreamHeaderCodec.FailedReply(StreamingErrors.StreamFailed(new InvalidOperationException("boom")));

            Assert.Equal(500, withPayload.Code);
            Assert.Equal(0u, withPayload.Index);
            Assert.Equal("msg", withPayload.Message);
            Assert.Equal(new Dictionary<string, string> { ["AppErrCode"] = "code", ["AppErrPayload"] = "{}" }, withPayload.Properties);
            Assert.Equal(new Dictionary<string, string> { ["AppErrCode"] = "code" }, withoutPayload.Properties);
            Assert.Equal(500, execution.Code);
            Assert.Equal("boom", execution.Message);
            Assert.Null(execution.Properties);
        }

        private static StreamPacket<string> Decode(string stream, bool fromInvoker, Action<MqttApplicationMessage>? edit = null)
        {
            return Decode(Message(stream, fromInvoker, edit), fromInvoker);
        }

        private static StreamPacket<string> Decode(MqttApplicationMessage message, bool fromInvoker)
        {
            return StreamHeaderCodec.Decode<string>(message, fromInvoker, Serializer)!;
        }

        // A valid message of the form the __stream value names; edit then breaks one thing.
        private static MqttApplicationMessage Message(string stream, bool fromInvoker, Action<MqttApplicationMessage>? edit = null)
        {
            MqttApplicationMessage message = new("t", MqttQualityOfServiceLevel.AtLeastOnce)
            {
                CorrelationData = Guid.NewGuid().ToByteArray(),
                ResponseTopic = fromInvoker ? "clients/inv/t" : null,
            };

            message.AddUserProperty("__protVer", "1.0");
            message.AddUserProperty(AkriSystemProperties.Stream, stream);
            if (stream.StartsWith('s'))
            {
                message.AddUserProperty(AkriSystemProperties.Status, "499");
            }
            else
            {
                message.AddUserProperty(AkriSystemProperties.Timestamp, Timestamp);
            }

            if (stream.StartsWith('d'))
            {
                StreamHeaderCodec.AddPayload(message, Serializer.ToBytes("x"), []);
            }

            edit?.Invoke(message);
            return message;
        }

        private static void Remove(MqttApplicationMessage message, string name)
        {
            message.UserProperties!.RemoveAll(p => p.Name == name);
        }

        private static void Replace(MqttApplicationMessage message, string name, string? value)
        {
            Remove(message, name);
            if (value != null)
            {
                message.AddUserProperty(name, value);
            }
        }

        private static void AssertViolation(StreamPacket<string> packet, int code, uint index, string? name, string? value)
        {
            Assert.NotNull(packet.Violation);
            Assert.Equal(code, packet.Violation.Code);
            Assert.Equal(index, packet.Violation.Index);
            Assert.Equal(name, packet.Violation.Properties?.GetValueOrDefault(InvalidName));
            Assert.Equal(value, packet.Violation.Properties?.GetValueOrDefault(InvalidValue));
        }
    }
}
