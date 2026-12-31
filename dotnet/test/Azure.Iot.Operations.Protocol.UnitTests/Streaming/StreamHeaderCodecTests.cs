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

        private const string P = "3f2c8a1e-5b7d-4e9a-a6c1-0d8b2f4e7a91";

        private static readonly string Timestamp = new HybridLogicalClock().EncodeToString();
        private static readonly Utf8JsonSerializer Serializer = new();

        [Theory]
        [InlineData($"c:0:first:{P}:10", true, "First", 0u, 10u, null)]
        [InlineData($"c:0:first:{P}:7200:10", true, "First", 0u, 7200u, 10u)]
        [InlineData($"d:0:{P}", true, "Data", 0u, null, null)]
        [InlineData($"d:4294967295:{P}", false, "Data", uint.MaxValue, null, null)]
        [InlineData($"c:7:last:{P}", false, "Last", 7u, null, null)]
        [InlineData($"c:7:alive:{P}", true, "Alive", 7u, null, null)]
        [InlineData("s:3", false, "Status", 3u, null, null)]
        public void DecodesEachForm(string stream, bool fromInvoker, string formName, uint index, uint? timeout, uint? liveness)
        {
            StreamForm form = Enum.Parse<StreamForm>(formName);
            StreamPacket<string> packet = Decode(stream, fromInvoker);

            Assert.Null(packet.Violation);
            Assert.Equal(form, packet.Form);
            Assert.Equal(index, packet.Index);
            Assert.Equal(form == StreamForm.Status ? Guid.Empty : Guid.Parse(P), packet.ProducerId);
            Assert.Equal(timeout, packet.Timeout);
            Assert.Equal(liveness, packet.Liveness);
            Assert.Equal(fromInvoker ? "clients/inv/t" : null, packet.ResponseTopic);
            Assert.Equal(form == StreamForm.Data ? "x" : null, packet.Payload);
            Assert.Equal(form == StreamForm.Status ? 499 : 0, packet.Status);
            Assert.Equal(form == StreamForm.Status ? null : Timestamp, packet.Timestamp?.EncodeToString());
        }

        [Theory]
        [InlineData("d")]
        [InlineData("d:0")]
        [InlineData($"d::{P}")]
        [InlineData($"d:01:{P}")]
        [InlineData($"d:-1:{P}")]
        [InlineData($"d:+1:{P}")]
        [InlineData($"d: 1:{P}")]
        [InlineData($"d:1.0:{P}")]
        [InlineData($"d:0x1:{P}")]
        [InlineData($"d:\u0663:{P}")]
        [InlineData($"d:4294967296:{P}")]
        [InlineData($"d:0:{P}:10")]
        [InlineData("d:0:not-a-guid")]
        [InlineData("d:0:3F2C8A1E-5B7D-4E9A-A6C1-0D8B2F4E7A91")]
        [InlineData("d:0:3f2c8a1e5b7d4e9aa6c10d8b2f4e7a91")]
        [InlineData("d:0:{3f2c8a1e-5b7d-4e9a-a6c1-0d8b2f4e7a91}")]
        [InlineData($"D:0:{P}")]
        [InlineData($"x:0:{P}")]
        [InlineData("c:0")]
        [InlineData($"c:0:end:{P}")]
        [InlineData($"c:0:LAST:{P}")]
        [InlineData($"c:last:0:{P}")]
        [InlineData("c:7:last")]
        [InlineData($"c:7:last:{P}:10")]
        [InlineData($"c:0:first:{P}")]
        [InlineData($"c:1:first:{P}:10")]
        [InlineData($"c:0:first:{P}:0")]
        [InlineData($"c:0:first:{P}:010")]
        [InlineData($"c:0:first:{P}:10:0")]
        [InlineData($"c:0:first:{P}:10:5:1")]
        [InlineData("s:0:")]
        [InlineData("s:0:10")]
        public void MalformedStreamIsBadRequestAboutIndexZero(string stream)
        {
            StreamPacket<string> packet = Decode(stream, fromInvoker: false);

            Assert.Null(packet.Form);
            Assert.Equal(0u, packet.Index);
            AssertViolation(packet, 400, 0, AkriSystemProperties.Stream, stream);
        }

        [Fact]
        public void ViolationFoundBeforeTheStreamCheckStillRepliesAboutIndexZeroWhenStreamIsUnreadable()
        {
            Assert.Equal(0u, Decode("d:07", fromInvoker: false, m => Remove(m, "__protVer")).Violation?.Index);
            Assert.Equal(0u, Decode("d:07", fromInvoker: true, m => m.ResponseTopic = null).Violation?.Index);
        }

        [Fact]
        public void OnlyAnInvokerSendsFirst()
        {
            AssertViolation(Decode($"c:0:first:{P}:10", fromInvoker: false), 400, 0, AkriSystemProperties.Stream, $"c:0:first:{P}:10");
        }

        [Fact]
        public void MissingStreamIsBadRequestWithoutValue()
        {
            StreamPacket<string> packet = Decode($"d:0:{P}", fromInvoker: false, m => Remove(m, AkriSystemProperties.Stream));

            AssertViolation(packet, 400, 0, AkriSystemProperties.Stream, null);
        }

        [Theory]
        [InlineData(null, null)]
        [InlineData("2.0", "2.0")]
        [InlineData("abc", "abc")]
        public void UnsupportedOrMissingVersionIs505(string? version, string? requested)
        {
            StreamPacket<string> packet = Decode($"d:4:{P}", fromInvoker: false, m => Replace(m, "__protVer", version));

            Assert.Equal(505, packet.Violation?.Code);
            Assert.Equal(4u, packet.Violation!.Index);
            Assert.Equal("1", packet.Violation.Properties!["__supProtMajVer"]);
            Assert.Equal(requested, packet.Violation.Properties.GetValueOrDefault("__requestProtVer"));
        }

        [Fact]
        public void LaterMinorVersionIsAccepted()
        {
            Assert.Null(Decode($"d:0:{P}", fromInvoker: false, m => Replace(m, "__protVer", "1.7")).Violation);
        }

        [Fact]
        public void QosZeroIsBadRequest()
        {
            StreamPacket<string> packet = Decode($"c:2:alive:{P}", fromInvoker: false, m => m.QualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce);

            AssertViolation(packet, 400, 2, "QoS", "0");
        }

        [Theory]
        [InlineData($"d:1:{P}", "not-a-timestamp")]
        [InlineData($"c:1:alive:{P}", "1:2")]
        [InlineData($"d:1:{P}", "1e300:00000:node")]
        [InlineData($"c:1:last:{P}", "253402300800000:00000:node")]
        public void InvalidTimestampIsBadRequest(string stream, string timestamp)
        {
            StreamPacket<string> packet = Decode(stream, fromInvoker: false, m => Replace(m, AkriSystemProperties.Timestamp, timestamp));

            AssertViolation(packet, 400, 1, AkriSystemProperties.Timestamp, timestamp);
        }

        [Theory]
        [InlineData($"c:0:first:{P}:10", true)]
        [InlineData($"d:1:{P}", false)]
        [InlineData($"c:1:last:{P}", false)]
        [InlineData("s:0", false)]
        public void TimestampIsOptional(string stream, bool fromInvoker)
        {
            StreamPacket<string> packet = Decode(stream, fromInvoker, m => Remove(m, AkriSystemProperties.Timestamp));

            Assert.Null(packet.Violation);
            Assert.Null(packet.Timestamp);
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
        [InlineData($"c:1:last:{P}")]
        [InlineData($"c:1:alive:{P}")]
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
            StreamPacket<string> packet = Decode($"d:2:{P}", fromInvoker: false, m => m.ContentType = "text/plain");

            AssertViolation(packet, 415, 2, "Content Type", "text/plain");
        }

        [Fact]
        public void UndeserializablePayloadIsBadRequest()
        {
            StreamPacket<string> packet = Decode($"d:2:{P}", fromInvoker: false, m => m.Payload = new(Encoding.UTF8.GetBytes("{")));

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
            StreamPacket<string> packet = Decode($"d:0:{P}", fromInvoker: true, m => m.ResponseTopic = responseTopic);

            Assert.Null(packet.ResponseTopic);
            AssertViolation(packet, 400, 0, "Response Topic", responseTopic);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(new byte[] { 1, 2, 3 })]
        public void UnusableCorrelationIsDiscarded(byte[]? correlation)
        {
            Assert.Null(StreamHeaderCodec.Decode<string>(Message($"d:0:{P}", fromInvoker: false, m => m.CorrelationData = correlation), fromInvoker: false, Serializer));
        }

        [Fact]
        public void ApplicationErrorFlagIsIgnored()
        {
            Assert.Null(Decode($"d:0:{P}", fromInvoker: false, m => m.AddUserProperty(AkriSystemProperties.IsApplicationError, "true")).Violation);
        }

        [Fact]
        public void FormatsStreamValues()
        {
            Guid producerId = Guid.Parse(P);

            Assert.Equal($"c:0:first:{P}:10", StreamHeaderCodec.FormatFirst(producerId, 10, null));
            Assert.Equal($"c:0:first:{P}:7200:10", StreamHeaderCodec.FormatFirst(producerId, 7200, 10));
            Assert.Equal($"d:3:{P}", StreamHeaderCodec.FormatData(3, producerId));
            Assert.Equal($"c:4:last:{P}", StreamHeaderCodec.FormatControl(4, last: true, producerId));
            Assert.Equal($"c:1:alive:{P}", StreamHeaderCodec.FormatControl(1, last: false, producerId));
            Assert.Equal("s:0", StreamHeaderCodec.FormatStatus(0));
        }

        [Fact]
        public void BuiltMessagesDecode()
        {
            byte[] correlation = Guid.NewGuid().ToByteArray();
            MqttApplicationMessage data = StreamHeaderCodec.Create("t", correlation, StreamHeaderCodec.FormatData(9, Guid.Parse(P)), 12);
            StreamHeaderCodec.AddRequestProperties(data, "clients/inv/t", "inv");
            StreamHeaderCodec.AddPayload(data, Serializer.ToBytes("x"), new() { ["k"] = "v" });
            data.AddUserProperty(AkriSystemProperties.Timestamp, Timestamp);

            StreamPacket<string> packet = Decode(data, fromInvoker: true);

            Assert.Null(packet.Violation);
            Assert.Equal(StreamForm.Data, packet.Form);
            Assert.Equal(9u, packet.Index);
            Assert.Equal("x", packet.Payload);
            Assert.Equal(new Guid(correlation), packet.CorrelationId);
            Assert.Equal(12u, data.MessageExpiryInterval);
            Assert.Equal("inv", StreamHeaderCodec.GetProperty(data, "$partition"));
            Assert.Equal("inv", StreamHeaderCodec.GetProperty(data, "__srcId"));
            Assert.Equal(new Dictionary<string, string> { ["k"] = "v" }, StreamHeaderCodec.GetUserData(data));

            MqttApplicationMessage status = StreamHeaderCodec.Create("t", correlation, StreamHeaderCodec.FormatStatus(3), 1);
            StreamHeaderCodec.AddStatus(status, new StatusReply(429, 3, "full", new() { ["extra"] = "1" }));

            StreamPacket<string> statusPacket = Decode(status, fromInvoker: false);

            Assert.Null(statusPacket.Violation);
            Assert.Equal(StreamForm.Status, statusPacket.Form);
            Assert.Equal(3u, statusPacket.Index);
            Assert.Equal(429, statusPacket.Status);
            Assert.Equal("full", StreamHeaderCodec.GetProperty(status, AkriSystemProperties.StatusMessage));
            Assert.Equal("1", StreamHeaderCodec.GetProperty(status, "extra"));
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

            Assert.Equal(new Dictionary<string, string> { ["AppErrCode"] = "e", ["k"] = "v" }, StreamHeaderCodec.GetUserData(message));
        }

        [Theory]
        [InlineData(0, 1u)]
        [InlineData(100, 1u)]
        [InlineData(1000, 1u)]
        [InlineData(1001, 2u)]
        [InlineData(4_294_967_000, 4_294_967u)]
        public void WholeSecondsRoundsUpAndIsNeverZero(long milliseconds, uint expected)
        {
            Assert.Equal(expected, StreamHeaderCodec.ToWholeSeconds(TimeSpan.FromMilliseconds(milliseconds)));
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
