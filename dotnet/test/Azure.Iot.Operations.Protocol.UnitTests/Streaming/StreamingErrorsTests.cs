// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.JSON;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class StreamingErrorsTests
    {
        public static TheoryData<int, uint, string[], Type, AkriMqttErrorKind> ReceivedStatuses => new()
        {
            { 500, 0, ["__stMsg=boom", "AppErrCode=sourceOffline", "AppErrPayload={}"], typeof(StreamingApplicationException), AkriMqttErrorKind.ExecutionException },
            { 500, 0, ["__stMsg=boom"], typeof(AkriMqttException), AkriMqttErrorKind.ExecutionException },
            { 400, 2, ["__propName=__ts", "__propVal=x"], typeof(AkriMqttException), AkriMqttErrorKind.HeaderInvalid },
            { 400, 2, ["__propName=__stream"], typeof(AkriMqttException), AkriMqttErrorKind.HeaderMissing },
            { 400, 2, [], typeof(AkriMqttException), AkriMqttErrorKind.PayloadInvalid },
            { 415, 2, ["__propName=Content Type", "__propVal=text/plain"], typeof(AkriMqttException), AkriMqttErrorKind.HeaderInvalid },
            { 505, 0, ["__supProtMajVer=1 2", "__requestProtVer=3.0"], typeof(AkriMqttException), AkriMqttErrorKind.UnsupportedVersion },
            { 429, 7, [], typeof(StreamOverflowException), AkriMqttErrorKind.StateInvalid },
            { 499, 0, ["reason=done"], typeof(AkriMqttException), AkriMqttErrorKind.Cancellation },
            { 412, 1, ["__stMsg=lost"], typeof(StreamIncompleteException), AkriMqttErrorKind.StateInvalid },
            { 408, 0, [], typeof(AkriMqttException), AkriMqttErrorKind.Timeout },
            { 503, 0, [], typeof(NoAvailableStreamingExecutorException), AkriMqttErrorKind.MqttError },
            { 418, 0, [], typeof(AkriMqttException), AkriMqttErrorKind.UnknownError },
        };

        [Theory]
        [MemberData(nameof(ReceivedStatuses))]
        public void ReceivedStatusMapsToTheErrorTable(int code, uint index, string[] properties, Type type, AkriMqttErrorKind kind)
        {
            MqttApplicationMessage message = new("t");
            foreach (string property in properties)
            {
                string[] pair = property.Split('=', 2);
                message.AddUserProperty(pair[0], pair[1]);
            }

            AkriMqttException error = StreamingErrors.FromStatus(code, index, message);

            Assert.IsType(type, error);
            Assert.Equal(kind, error.Kind);
            Assert.True(error.IsRemote);
            Assert.False(error.IsShallow);
            switch (error)
            {
                case StreamingApplicationException application:
                    Assert.Equal("sourceOffline", application.ErrorCode);
                    Assert.Equal("{}", application.ErrorPayload);
                    Assert.Equal("boom", application.Message);
                    break;
                case StreamOverflowException overflow:
                    Assert.Equal(index, overflow.Index);
                    break;
                case StreamIncompleteException incomplete:
                    Assert.Null(incomplete.ExpectedIndex);
                    Assert.Equal(index, incomplete.ActualIndex);
                    Assert.False(incomplete.ProducerChanged);
                    Assert.Equal("lost", incomplete.Message);
                    break;
            }

            if (code == 505)
            {
                Assert.Equal("3.0", error.ProtocolVersion);
                Assert.Equal(new[] { 1, 2 }, error.SupportedMajorProtocolVersions);
            }
            else if (code is 400 or 415)
            {
                Assert.Equal(properties.FirstOrDefault(p => p.StartsWith("__propName="))?.Split('=')[1], error.HeaderName);
                Assert.Equal(properties.FirstOrDefault(p => p.StartsWith("__propVal="))?.Split('=')[1], error.HeaderValue);
            }
            else if (code == 408)
            {
                Assert.Equal("LivenessInterval", error.TimeoutName);
            }
        }

        // A violation this side detects is reported to its own application with the same kind the peer will report.
        [Theory]
        [InlineData("d:1", "__ts", null, AkriMqttErrorKind.HeaderMissing)]
        [InlineData("d:1", "__ts", "bad", AkriMqttErrorKind.HeaderInvalid)]
        [InlineData("d:1", "__protVer", "2.0", AkriMqttErrorKind.UnsupportedVersion)]
        [InlineData("d:1", "content", "text/plain", AkriMqttErrorKind.HeaderInvalid)]
        [InlineData("d:1", "payload", "{", AkriMqttErrorKind.PayloadInvalid)]
        public void LocalViolationKindMatchesTheRemoteOne(string stream, string broken, string? value, AkriMqttErrorKind kind)
        {
            MqttApplicationMessage message = new("t") { CorrelationData = Guid.NewGuid().ToByteArray() };
            message.AddUserProperty("__protVer", broken == "__protVer" ? value! : "1.0");
            message.AddUserProperty(AkriSystemProperties.Stream, stream);
            if (broken != "__ts" || value != null)
            {
                message.AddUserProperty(AkriSystemProperties.Timestamp, broken == "__ts" ? value! : new HybridLogicalClock().EncodeToString());
            }

            message.ContentType = broken == "content" ? value : "application/json";
            message.Payload = new(System.Text.Encoding.UTF8.GetBytes(broken == "payload" ? value! : "\"x\""));

            StatusReply reply = StreamHeaderCodec.Decode<string>(message, fromInvoker: false, new Utf8JsonSerializer())!.Violation!;
            AkriMqttException local = StreamingErrors.ProtocolViolation(reply.Code, reply.Message, name => reply.Properties?.GetValueOrDefault(name), isRemote: false);

            MqttApplicationMessage status = new("t");
            StreamHeaderCodec.AddStatus(status, reply);
            AkriMqttException remote = StreamingErrors.FromStatus(reply.Code, reply.Index, status);

            Assert.Equal(kind, local.Kind);
            Assert.False(local.IsRemote);
            Assert.Equal(kind, remote.Kind);
            Assert.Equal((local.HeaderName, local.HeaderValue), (remote.HeaderName, remote.HeaderValue));
        }

        [Fact]
        public void OwnStreamFailureWrapsOnlyNonAkriErrors()
        {
            InvalidOperationException cause = new("Upload source closed.");
            StreamingApplicationException application = new("code");

            AkriMqttException wrapped = StreamingErrors.StreamFailed(cause);

            Assert.Equal((AkriMqttErrorKind.ExecutionException, false, "Upload source closed."), (wrapped.Kind, wrapped.IsRemote, wrapped.Message));
            Assert.Same(cause, wrapped.InnerException);
            Assert.Same(application, StreamingErrors.StreamFailed(application));
        }

        [Fact]
        public void PublishFailureNamesTheReasonCodeOrTheException()
        {
            AkriMqttException rejected = StreamingErrors.PublishFailed(MqttClientPublishReasonCode.NotAuthorized, null);
            InvalidOperationException cause = new("not connected");
            AkriMqttException thrown = StreamingErrors.PublishFailed(null, cause);

            Assert.Equal(AkriMqttErrorKind.MqttError, rejected.Kind);
            Assert.Contains("NotAuthorized", rejected.Message);
            Assert.Null(rejected.InnerException);
            Assert.Equal(AkriMqttErrorKind.MqttError, thrown.Kind);
            Assert.Same(cause, thrown.InnerException);
        }
    }
}
