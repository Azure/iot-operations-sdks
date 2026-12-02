// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Events;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class StreamingErrorsTests
    {
        private const string CommandName = "readHistory";
        private static readonly Guid CorrelationId = Guid.NewGuid();

        [Fact]
        public void FailedReceivedWithAppErrCode_IsRemoteApplicationError()
        {
            StreamingApplicationException error = StreamingErrors.ApplicationErrorReceived("sourceOffline", "{\"tag\":1}", "Historian lost.", CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.ExecutionException, isRemote: true);
            Assert.Equal("sourceOffline", error.ErrorCode);
            Assert.Equal("{\"tag\":1}", error.ErrorPayload);
            Assert.Equal("Historian lost.", error.Message);
        }

        [Fact]
        public void FailedReceivedWithoutAppErrCode_IsRemoteExecutionError()
        {
            AkriMqttException error = StreamingErrors.ExecutionErrorReceived("handler threw", CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.ExecutionException, isRemote: true);
            Assert.IsNotType<StreamingApplicationException>(error);
            Assert.Equal("handler threw", error.Message);
        }

        [Fact]
        public void LocalStreamFailure_ReportsLocalApplicationErrorWithExchangeMetadata()
        {
            StreamingApplicationException raised = new("badContinuationPoint", "{\"at\":3}", "bad continuation point");

            AkriMqttException error = StreamingErrors.LocalStreamFailure(raised, CorrelationId, CommandName);

            StreamingApplicationException appError = Assert.IsType<StreamingApplicationException>(error);
            AssertMetadata(appError, AkriMqttErrorKind.UnknownError, isRemote: false);
            Assert.Equal("badContinuationPoint", appError.ErrorCode);
            Assert.Equal("{\"at\":3}", appError.ErrorPayload);
            Assert.Equal("bad continuation point", appError.Message);
            Assert.Null(appError.InnerException);
        }

        [Fact]
        public void LocalStreamFailure_PreservesApplicationErrorInnerException()
        {
            InvalidOperationException inner = new("historian offline");
            StreamingApplicationException raised = new("sourceOffline", null, "source offline", inner);

            StreamingApplicationException appError = Assert.IsType<StreamingApplicationException>(
                StreamingErrors.LocalStreamFailure(raised, CorrelationId, CommandName));

            AssertMetadata(appError, AkriMqttErrorKind.UnknownError, isRemote: false);
            Assert.Same(inner, appError.InnerException);
        }

        [Fact]
        public void LocalStreamFailure_WrapsOtherExceptionsAsLocalUnknownError()
        {
            InvalidOperationException raised = new("source enumerator threw");

            AkriMqttException error = StreamingErrors.LocalStreamFailure(raised, CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.UnknownError, isRemote: false);
            Assert.Same(raised, error.InnerException);
            Assert.Equal(raised.Message, error.Message);
        }

        [Fact]
        public void LocalStreamFailure_WrapsDownstreamAkriErrorsAsLocalUnknownError()
        {
            Guid downstreamCorrelationId = Guid.NewGuid();
            AkriMqttException[] downstreamErrors =
            [
                new AkriMqttException("downstream timed out")
                {
                    Kind = AkriMqttErrorKind.Timeout,
                    IsShallow = false,
                    IsRemote = true,
                    CorrelationId = downstreamCorrelationId,
                    CommandName = "downstreamCommand",
                },
                new StreamingApplicationException("downstreamFailed", isRemote: true)
                {
                    CorrelationId = downstreamCorrelationId,
                    CommandName = "downstreamCommand",
                },
            ];

            foreach (AkriMqttException downstream in downstreamErrors)
            {
                AkriMqttException error = StreamingErrors.LocalStreamFailure(downstream, CorrelationId, CommandName);

                Assert.IsNotType<StreamingApplicationException>(error);
                AssertMetadata(error, AkriMqttErrorKind.UnknownError, isRemote: false);
                Assert.Same(downstream, error.InnerException);
            }
        }

        [Fact]
        public void LocalStreamFailure_RejectsNullError()
        {
            Assert.Throws<ArgumentNullException>(() => StreamingErrors.LocalStreamFailure(null!, CorrelationId));
        }

        [Fact]
        public void BrokerRejected_IsLocalMqttErrorWithReasonCode()
        {
            AkriMqttException error = StreamingErrors.BrokerRejected(MqttClientPublishReasonCode.QuotaExceeded, "response entry", CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.MqttError, isRemote: false);
            Assert.Contains(nameof(MqttClientPublishReasonCode.QuotaExceeded), error.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BadRequest_MapsHeaderFieldsToKind(bool isRemote)
        {
            AkriMqttException invalidHeader = StreamingErrors.BadRequest(isRemote, CorrelationId, headerName: "__stream", headerValue: "x:1", commandName: CommandName);
            AssertMetadata(invalidHeader, AkriMqttErrorKind.HeaderInvalid, isRemote);
            Assert.Equal("__stream", invalidHeader.HeaderName);
            Assert.Equal("x:1", invalidHeader.HeaderValue);

            AkriMqttException missingHeader = StreamingErrors.BadRequest(isRemote, CorrelationId, headerName: "__stream", commandName: CommandName);
            AssertMetadata(missingHeader, AkriMqttErrorKind.HeaderMissing, isRemote);
            Assert.Equal("__stream", missingHeader.HeaderName);
            Assert.Null(missingHeader.HeaderValue);

            AkriMqttException invalidPayload = StreamingErrors.BadRequest(isRemote, CorrelationId, "bad payload", commandName: CommandName);
            AssertMetadata(invalidPayload, AkriMqttErrorKind.PayloadInvalid, isRemote);
            Assert.Null(invalidPayload.HeaderName);
            Assert.Equal("bad payload", invalidPayload.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnsupportedMediaType_IsInvalidContentTypeHeader(bool isRemote)
        {
            AkriMqttException error = StreamingErrors.UnsupportedMediaType(isRemote, CorrelationId, "application/xml", commandName: CommandName);

            AssertMetadata(error, AkriMqttErrorKind.HeaderInvalid, isRemote);
            Assert.Equal("Content Type", error.HeaderName);
            Assert.Equal("application/xml", error.HeaderValue);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void UnsupportedVersion_CarriesVersions(bool isRemote)
        {
            AkriMqttException error = StreamingErrors.UnsupportedVersion(isRemote, CorrelationId, "9.0", [1], commandName: CommandName);

            AssertMetadata(error, AkriMqttErrorKind.UnsupportedVersion, isRemote);
            Assert.Equal("9.0", error.ProtocolVersion);
            Assert.Equal(new[] { 1 }, error.SupportedMajorProtocolVersions);
        }

        [Fact]
        public void ProtocolViolationMessages_DistinguishRemoteFromLocal()
        {
            Assert.StartsWith("The peer reported", StreamingErrors.BadRequest(true, CorrelationId).Message, StringComparison.Ordinal);
            Assert.DoesNotContain("peer", StreamingErrors.BadRequest(false, CorrelationId).Message, StringComparison.Ordinal);
        }

        [Fact]
        public void Overflow_LocalAndReceived()
        {
            StreamOverflowException local = StreamingErrors.OverflowLocal(7, CorrelationId, CommandName);
            AssertMetadata(local, AkriMqttErrorKind.StateInvalid, isRemote: false);
            Assert.Equal(7u, local.Index);

            StreamOverflowException received = StreamingErrors.OverflowReceived(9, "buffer full", CorrelationId, CommandName);
            AssertMetadata(received, AkriMqttErrorKind.StateInvalid, isRemote: true);
            Assert.Equal(9u, received.Index);
            Assert.Equal("buffer full", received.Message);
        }

        [Fact]
        public void Canceled_LocalAndByPeer()
        {
            AssertMetadata(StreamingErrors.CanceledLocally(CorrelationId, CommandName), AkriMqttErrorKind.Cancellation, isRemote: false);

            AkriMqttException byPeer = StreamingErrors.CanceledByPeer(CorrelationId, "operator stopped backfill", CommandName);
            AssertMetadata(byPeer, AkriMqttErrorKind.Cancellation, isRemote: true);
            Assert.Equal("operator stopped backfill", byPeer.Message);
        }

        [Fact]
        public void IncompleteSent_ReportsExpectedAndActualIndex()
        {
            StreamIncompleteException error = StreamingErrors.IncompleteSent(3, 5, producerChanged: false, CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.StateInvalid, isRemote: false);
            Assert.Equal(3u, error.ExpectedIndex);
            Assert.Equal(5u, error.ActualIndex);
            Assert.False(error.ProducerChanged);
            Assert.Contains("expected index 3", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void IncompleteSent_ReportsProducerChange()
        {
            StreamIncompleteException error = StreamingErrors.IncompleteSent(null, 2, producerChanged: true, CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.StateInvalid, isRemote: false);
            Assert.Null(error.ExpectedIndex);
            Assert.True(error.ProducerChanged);
            Assert.Contains("producer changed", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void IncompleteReceived_IsRemoteWithStatusIndexAndMessage()
        {
            StreamIncompleteException error = StreamingErrors.IncompleteReceived(4, "expected index 2", CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.StateInvalid, isRemote: true);
            Assert.Equal(4u, error.ActualIndex);
            Assert.Null(error.ExpectedIndex);
            Assert.Equal("expected index 2", error.Message);
        }

        [Fact]
        public void ExchangeTimeout_NamesExchangeTimeout()
        {
            AkriMqttException error = StreamingErrors.ExchangeTimeout(TimeSpan.FromSeconds(30), CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.Timeout, isRemote: false);
            Assert.Equal("ExchangeTimeout", error.TimeoutName);
            Assert.Equal(TimeSpan.FromSeconds(30), error.TimeoutValue);
        }

        [Fact]
        public void LivenessTimeout_NamesLivenessIntervalAndIsLocal()
        {
            AkriMqttException error = StreamingErrors.LivenessTimeout(TimeSpan.FromSeconds(5), CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.Timeout, isRemote: false);
            Assert.Equal("LivenessInterval", error.TimeoutName);
            Assert.Equal(TimeSpan.FromSeconds(5), error.TimeoutValue);
            Assert.Contains("15 s", error.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void UnresponsiveReceived_NamesLivenessIntervalAndIsRemote()
        {
            AkriMqttException error = StreamingErrors.UnresponsiveReceived(TimeSpan.FromSeconds(5), "silent for 15 s", CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.Timeout, isRemote: true);
            Assert.Equal("LivenessInterval", error.TimeoutName);
            Assert.Equal(TimeSpan.FromSeconds(5), error.TimeoutValue);
            Assert.Equal("silent for 15 s", error.Message);
        }

        [Fact]
        public void NoAvailablePeer_IsLocalMqttError()
        {
            NoAvailableStreamingExecutorException noExecutor = StreamingErrors.NoAvailableStreamingExecutor(CorrelationId, CommandName);
            AssertMetadata(noExecutor, AkriMqttErrorKind.MqttError, isRemote: false);

            NoAvailableStreamingInvokerException noInvoker = StreamingErrors.NoAvailableStreamingInvoker(CorrelationId, CommandName);
            AssertMetadata(noInvoker, AkriMqttErrorKind.MqttError, isRemote: false);
        }

        [Fact]
        public void UnknownStatusReceived_IsRemoteUnknownErrorWithCodeAndMessage()
        {
            AkriMqttException error = StreamingErrors.UnknownStatusReceived("418", "teapot", CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.UnknownError, isRemote: true);
            Assert.Equal("__stat", error.HeaderName);
            Assert.Equal("418", error.HeaderValue);
            Assert.Contains("418", error.Message, StringComparison.Ordinal);
            Assert.Contains("teapot", error.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("400", true)]
        [InlineData("408", true)]
        [InlineData("412", true)]
        [InlineData("415", true)]
        [InlineData("429", true)]
        [InlineData("499", true)]
        [InlineData("500", true)]
        [InlineData("505", true)]
        [InlineData("418", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsRecognizedStatusCode_MatchesAdrTable(string? statusCode, bool expected)
        {
            Assert.Equal(expected, StreamingErrors.IsRecognizedStatusCode(statusCode));
        }

        [Fact]
        public void SessionLost_IsLocalMqttErrorWrappingCause()
        {
            InvalidOperationException cause = new("session expired");
            MqttClientDisconnectedEventArgs args = new(true, null, MqttClientDisconnectReason.NormalDisconnection, "expired", null, cause);

            AkriMqttException error = StreamingErrors.SessionLost(args, CorrelationId, CommandName);

            AssertMetadata(error, AkriMqttErrorKind.MqttError, isRemote: false);
            Assert.Same(cause, error.InnerException);
            Assert.Contains("expired", error.Message, StringComparison.Ordinal);

            AkriMqttException withoutArgs = StreamingErrors.SessionLost(null, CorrelationId, CommandName);
            AssertMetadata(withoutArgs, AkriMqttErrorKind.MqttError, isRemote: false);
            Assert.Null(withoutArgs.InnerException);
        }

        [Fact]
        public void StreamingExceptions_AreCatchableAsAkriMqttException()
        {
            Exception[] errors =
            [
                new StreamingApplicationException("code"),
                new StreamOverflowException(1),
                new StreamIncompleteException("incomplete"),
                new NoAvailableStreamingExecutorException(),
                new NoAvailableStreamingInvokerException(),
            ];

            foreach (Exception error in errors)
            {
                AkriMqttException akriError = Assert.IsAssignableFrom<AkriMqttException>(error);
                Assert.False(akriError.IsShallow);
                Assert.False(akriError.IsRemote);
                Assert.Null(akriError.CorrelationId);
            }
        }

        [Fact]
        public void StreamingExceptionConstructors_SetKindsAndDefaults()
        {
            StreamingApplicationException appError = new("code");
            Assert.Equal(AkriMqttErrorKind.UnknownError, appError.Kind);
            Assert.False(appError.IsRemote);
            Assert.Null(appError.ErrorPayload);

            StreamingApplicationException remoteAppError = new("code", isRemote: true);
            Assert.Equal(AkriMqttErrorKind.ExecutionException, remoteAppError.Kind);
            Assert.True(remoteAppError.IsRemote);
            Assert.Contains("'code'", appError.Message, StringComparison.Ordinal);

            StreamOverflowException overflow = new(3);
            Assert.Equal(AkriMqttErrorKind.StateInvalid, overflow.Kind);
            Assert.Contains("entry 3", overflow.Message, StringComparison.Ordinal);

            Assert.Equal(AkriMqttErrorKind.StateInvalid, new StreamIncompleteException("x").Kind);
            Assert.Equal(AkriMqttErrorKind.MqttError, new NoAvailableStreamingExecutorException().Kind);
            Assert.Equal(AkriMqttErrorKind.MqttError, new NoAvailableStreamingInvokerException().Kind);
        }

        [Fact]
        public void StreamingExceptionConstructors_AllowRemoteInitializer()
        {
            StreamingApplicationException appError = new("code", "payload", "msg") { IsRemote = true };
            Assert.True(appError.IsRemote);

            StreamOverflowException overflow = new(2, "msg") { IsRemote = true };
            Assert.True(overflow.IsRemote);
        }

        [Fact]
        public void StreamingApplicationException_RejectsNullErrorCode()
        {
            ArgumentNullException ex = Assert.Throws<ArgumentNullException>(() => new StreamingApplicationException(null!));
            Assert.Equal("errorCode", ex.ParamName);
        }

        private static void AssertMetadata(AkriMqttException error, AkriMqttErrorKind kind, bool isRemote)
        {
            Assert.Equal(kind, error.Kind);
            Assert.False(error.IsShallow);
            Assert.Equal(isRemote, error.IsRemote);
            Assert.Equal(CorrelationId, error.CorrelationId);
            Assert.Equal(CommandName, error.CommandName);
        }
    }
}
