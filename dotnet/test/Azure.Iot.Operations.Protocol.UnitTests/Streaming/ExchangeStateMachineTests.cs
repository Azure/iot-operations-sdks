// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    internal static class ExchangeTestPackets
    {
        public static readonly DateTime BaseTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static HybridLogicalClock Ts(string nodeId, int milliseconds, int counter = 0) =>
            new(BaseTime.AddMilliseconds(milliseconds), counter, nodeId);

        public static StreamIncomingPacket Data(Guid correlationId, uint index, HybridLogicalClock ts, uint? timeoutSeconds = 10, uint? livenessSeconds = null) =>
            new()
            {
                CorrelationId = correlationId,
                Header = StreamHeader.ForData(index, timeoutSeconds, livenessSeconds),
                ProtocolVersion = "1.0",
                Timestamp = ts,
            };

        public static StreamIncomingPacket Last(Guid correlationId, uint index, HybridLogicalClock ts, uint? timeoutSeconds = 10) =>
            new()
            {
                CorrelationId = correlationId,
                Header = StreamHeader.ForControl(index, StreamControlWord.Last, timeoutSeconds),
                ProtocolVersion = "1.0",
                Timestamp = ts,
            };

        public static StreamIncomingPacket Alive(Guid correlationId, uint index, HybridLogicalClock ts, uint? timeoutSeconds = 10) =>
            new()
            {
                CorrelationId = correlationId,
                Header = StreamHeader.ForControl(index, StreamControlWord.Alive, timeoutSeconds),
                ProtocolVersion = "1.0",
                Timestamp = ts,
            };

        public static StreamIncomingPacket Status(Guid correlationId, uint statusCode, uint index = 0, uint? timeoutSeconds = 10, IReadOnlyDictionary<string, string>? userProperties = null) =>
            new()
            {
                CorrelationId = correlationId,
                Header = StreamHeader.ForStatus(index, timeoutSeconds),
                ProtocolVersion = "1.0",
                StatusCode = statusCode,
                ApplicationUserProperties = userProperties ?? new Dictionary<string, string>(),
            };
    }

    public class ExchangeStateMachineTests
    {
        private static readonly Guid CorrelationId = Guid.NewGuid();

        private static ExchangeStateMachine Invoker(bool strict = false) => new(isExecutor: false, strict, CorrelationId, "cmd");

        private static ExchangeStateMachine Executor(bool strict = false) => new(isExecutor: true, strict, CorrelationId, "cmd");

        private static HybridLogicalClock Ts(string nodeId, int milliseconds) => ExchangeTestPackets.Ts(nodeId, milliseconds);

        [Fact]
        public async Task CompletesWhenOwnLastPrecedesPeersLast()
        {
            ExchangeStateMachine sm = Invoker();

            Assert.True(sm.MarkProducedLast());
            Assert.Equal(ExchangeState.Active, sm.State);
            Assert.Equal(HeartbeatKind.RepeatLast, sm.GetHeartbeatKind());
            Assert.False(sm.MarkProducedLast());

            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e", 1)).Action);
            InboundDecision last = sm.OnLast(1, Ts("e", 2));

            Assert.Equal(InboundAction.ConsumedStreamClosed, last.Action);
            Assert.Equal(ConsumedStreamSignal.CloseGracefully, last.ConsumedStream);
            Assert.True(last.BecameTerminal);
            Assert.Equal(ExchangeState.Completed, sm.State);
            Assert.Null(last.Error);
            await sm.Completion;
            Assert.Equal(HeartbeatKind.None, sm.GetHeartbeatKind());
        }

        [Fact]
        public async Task CompletesWhenPeersLastPrecedesOwnLast()
        {
            ExchangeStateMachine sm = Executor();

            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("i", 1)).Action);
            InboundDecision last = sm.OnLast(1, Ts("i", 2));
            Assert.Equal(ConsumedStreamSignal.CloseGracefully, last.ConsumedStream);
            Assert.False(last.BecameTerminal);
            Assert.Equal(ExchangeState.Active, sm.State);
            Assert.False(sm.Completion.IsCompleted);

            Assert.True(sm.MarkProducedLast());
            Assert.Equal(ExchangeState.Completed, sm.State);
            await sm.Completion;
        }

        [Fact]
        public async Task CancelingCompletesWhenBothStreamsClose()
        {
            // TLA+ Fix 5a: own last went out before the cancellation, then the peer's last arrives before any Canceled.
            ExchangeStateMachine sm = Invoker();
            Assert.True(sm.MarkProducedLast());
            Assert.Equal(CancelInitiation.Initiated, sm.TryInitiateCancel());
            Assert.Equal(ExchangeState.Canceling, sm.State);

            InboundDecision last = sm.OnLast(0, Ts("e", 1));

            Assert.True(last.BecameTerminal);
            Assert.Equal(ExchangeState.Completed, sm.State);
            await sm.Completion;

            // The completed tombstone never answers a late Canceled.
            Assert.Equal(InboundAction.Ignore, sm.OnStatus(StreamStatusCode.Canceled).Action);
        }

        [Fact]
        public async Task CancelingKeepsConsumingAndBecomesCanceledOwnOnPeersAnswer()
        {
            ExchangeStateMachine sm = Invoker();
            Dictionary<string, string> reason = new() { ["why"] = "no longer needed" };

            Assert.Equal(CancelInitiation.Initiated, sm.TryInitiateCancel(reason));
            Assert.Equal(CancelInitiation.AlreadyCanceling, sm.TryInitiateCancel());
            Assert.Equal("no longer needed", sm.OutgoingCancellationUserProperties!["why"]);
            Assert.Equal(HeartbeatKind.ReissueCanceled, sm.GetHeartbeatKind());
            Assert.False(sm.CanProduce);
            Assert.False(sm.MarkProducedLast());

            // Entries sent before the peer saw the cancellation are still delivered, and its last still closes the stream.
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e", 1)).Action);
            InboundDecision last = sm.OnLast(1, Ts("e", 2));
            Assert.Equal(ConsumedStreamSignal.CloseGracefully, last.ConsumedStream);
            Assert.Equal(ExchangeState.Canceling, sm.State);

            InboundDecision answer = sm.OnStatus(StreamStatusCode.Canceled);
            Assert.Equal(InboundAction.NoReply, answer.Action);
            Assert.Null(answer.ReplyStatusCode);
            Assert.Equal(ConsumedStreamSignal.None, answer.ConsumedStream);
            Assert.Equal(ExchangeState.CanceledOwn, sm.State);
            Assert.True(sm.IsCanceled);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sm.Completion);

            // Never answer a further Canceled, or the two sides would answer each other forever.
            Assert.Equal(InboundAction.Ignore, sm.OnStatus(StreamStatusCode.Canceled).Action);
            Assert.Equal(CancelInitiation.AlreadyTerminal, sm.TryInitiateCancel());
        }

        [Fact]
        public async Task PeerCancellationIsAnsweredAndReansweredFromTombstone()
        {
            ExchangeStateMachine sm = Executor();
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("i", 1)).Action);
            Dictionary<string, string> reason = new() { ["reason"] = "user" };

            InboundDecision decision = sm.OnStatus(StreamStatusCode.Canceled, userProperties: reason);

            Assert.Equal(InboundAction.ReplyCanceled, decision.Action);
            Assert.Equal(StreamStatusCode.Canceled, decision.ReplyStatusCode);
            Assert.True(decision.BecameTerminal);
            Assert.Equal(ConsumedStreamSignal.Fault, decision.ConsumedStream);
            AkriMqttException error = Assert.IsType<AkriMqttException>(decision.Error);
            Assert.Equal(AkriMqttErrorKind.Cancellation, error.Kind);
            Assert.True(error.IsRemote);
            Assert.Equal(ExchangeState.CanceledByPeer, sm.State);
            Assert.Equal("user", sm.GetCancellationRequestUserProperties()!["reason"]);
            Assert.False(sm.CanProduce);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sm.Completion);

            // A re-issued cancellation whose answer was lost is answered again, and the tombstone ignores everything else.
            Assert.Equal(InboundAction.ReplyCanceled, sm.OnStatus(StreamStatusCode.Canceled).Action);
            Assert.Equal(InboundAction.ReplyCanceled, sm.OnStatus(StreamStatusCode.Canceled).Action);
            Assert.Equal(InboundAction.Ignore, sm.OnData(1, Ts("i", 2)).Action);
            Assert.Equal(InboundAction.Ignore, sm.OnLast(2, Ts("i", 3)).Action);
            Assert.Equal(InboundAction.Ignore, sm.OnStatus(StreamStatusCode.Failed).Action);
            Assert.Equal(ExchangeState.CanceledByPeer, sm.State);
        }

        [Fact]
        public void DuplicateDataIsAcknowledgedNotSurfaced()
        {
            ExchangeStateMachine sm = Invoker();

            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e", 1)).Action);
            Assert.Equal(InboundAction.AckDuplicate, sm.OnData(0, Ts("e", 1)).Action);

            // A restarted producer reusing an index with a new node ID is new data in permissive mode.
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e2", 1)).Action);

            // A redelivery after last is still a duplicate, never a sequencing violation.
            sm.OnLast(1, Ts("e2", 2));
            Assert.Equal(InboundAction.AckDuplicate, sm.OnData(0, Ts("e2", 1)).Action);
            Assert.Equal(ExchangeState.Active, sm.State);
        }

        [Fact]
        public void NewDataAfterLastIsBadRequest()
        {
            ExchangeStateMachine sm = Invoker();
            sm.OnData(0, Ts("e", 1));
            sm.OnLast(1, Ts("e", 2));

            InboundDecision decision = sm.OnData(1, Ts("e", 3));

            Assert.Equal(InboundAction.SendBadRequest, decision.Action);
            Assert.Equal(StreamStatusCode.BadRequest, decision.ReplyStatusCode);
            Assert.Equal(1u, decision.ReplyReferenceIndex);
            Assert.Equal(ExchangeState.Failed, sm.State);

            // The consumed stream already ended normally and keeps that end.
            Assert.Equal(ConsumedStreamSignal.None, decision.ConsumedStream);
            Assert.Null(sm.ConsumedStreamError);
            AkriMqttException error = Assert.IsType<AkriMqttException>(decision.Error);
            Assert.False(error.IsRemote);
            Assert.Equal(AkriMqttErrorKind.HeaderInvalid, error.Kind);
        }

        [Fact]
        public void LatePreTakeoverEntryAfterLastIsIgnoredNotBadRequest()
        {
            // TLA+ Fix 4: a takeover executor (first entry above index 0) reclaims an entry the crashed executor held unacknowledged.
            ExchangeStateMachine sm = Executor();
            Assert.Equal(InboundAction.AcceptData, sm.OnData(3, Ts("i", 10)).Action);
            Assert.Equal(InboundAction.AcceptData, sm.OnData(4, Ts("i", 11)).Action);
            Assert.Equal(ConsumedStreamSignal.CloseGracefully, sm.OnLast(5, Ts("i", 12)).ConsumedStream);

            Assert.Equal(InboundAction.IgnoreAndAck, sm.OnData(2, Ts("i", 5)).Action);
            Assert.Equal(InboundAction.AckDuplicate, sm.OnData(2, Ts("i", 5)).Action);
            Assert.Equal(ExchangeState.Active, sm.State);
        }

        [Fact]
        public void PreTakeoverEntryBeforeLastIsAccepted()
        {
            ExchangeStateMachine sm = Executor();
            Assert.Equal(InboundAction.AcceptData, sm.OnData(1, Ts("i", 10)).Action);
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("i", 5)).Action);
            Assert.Equal(InboundAction.AckDuplicate, sm.OnData(0, Ts("i", 5)).Action);
        }

        [Fact]
        public void ExecutorRejectsRequestLastAtIndexZero()
        {
            ExchangeStateMachine sm = Executor();

            InboundDecision decision = sm.OnLast(0, Ts("i", 1));

            Assert.Equal(InboundAction.SendBadRequest, decision.Action);
            Assert.Equal(StreamStatusCode.BadRequest, decision.ReplyStatusCode);
            Assert.Equal(ExchangeState.Failed, sm.State);
            Assert.Equal(ConsumedStreamSignal.Fault, decision.ConsumedStream);
        }

        [Fact]
        public void InvokerAcceptsEmptyResponseStream()
        {
            ExchangeStateMachine sm = Invoker();

            InboundDecision decision = sm.OnLast(0, Ts("e", 1));

            Assert.Equal(InboundAction.ConsumedStreamClosed, decision.Action);
            Assert.True(sm.ConsumedClosed);

            // A repeated last (post-last heartbeat) is ignored.
            Assert.Equal(InboundAction.Ignore, sm.OnLast(0, Ts("e", 2)).Action);
        }

        [Fact]
        public void StrictCompletenessDetectsLostEntry()
        {
            ExchangeStateMachine sm = Invoker(strict: true);
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e", 1)).Action);
            Assert.Equal(1u, sm.ExpectedIndex);

            InboundDecision decision = sm.OnData(2, Ts("e", 3));

            Assert.Equal(InboundAction.SendIncomplete, decision.Action);
            Assert.Equal(StreamStatusCode.Incomplete, decision.ReplyStatusCode);
            Assert.Equal(2u, decision.ReplyReferenceIndex);
            Assert.Equal(ExchangeState.Failed, sm.State);
            Assert.Equal(ConsumedStreamSignal.Fault, decision.ConsumedStream);
            StreamIncompleteException error = Assert.IsType<StreamIncompleteException>(decision.Error);
            Assert.Equal(1u, error.ExpectedIndex);
            Assert.Equal(2u, error.ActualIndex);
            Assert.False(error.ProducerChanged);
            Assert.False(error.IsRemote);
        }

        [Fact]
        public void StrictCompletenessDetectsProducerChange()
        {
            ExchangeStateMachine sm = Invoker(strict: true);
            sm.OnData(0, Ts("e1", 1));

            InboundDecision decision = sm.OnData(1, Ts("e2", 2));

            Assert.Equal(InboundAction.SendIncomplete, decision.Action);
            Assert.True(Assert.IsType<StreamIncompleteException>(decision.Error).ProducerChanged);
        }

        [Fact]
        public void StrictCompletenessLocksProducerOnAliveBeforeAnyData()
        {
            ExchangeStateMachine sm = Executor(strict: true);

            Assert.Equal(InboundAction.Ignore, sm.OnAlive(0, Ts("i1", 1)).Action);
            Assert.Equal("i1", sm.ExpectedNodeId);

            // A producer that restarted before sending any data is detected.
            Assert.Equal(InboundAction.SendIncomplete, sm.OnData(0, Ts("i2", 2)).Action);
        }

        [Fact]
        public void StrictCompletenessLocksProducerOnLast()
        {
            ExchangeStateMachine sm = Invoker(strict: true);

            Assert.Equal(InboundAction.ConsumedStreamClosed, sm.OnLast(0, Ts("e1", 1)).Action);
            Assert.Equal("e1", sm.ExpectedNodeId);

            // A repeated last from the same producer is ignored; one from another producer is not.
            Assert.Equal(InboundAction.Ignore, sm.OnLast(0, Ts("e1", 2)).Action);
            Assert.Equal(InboundAction.SendIncomplete, sm.OnLast(0, Ts("e2", 1)).Action);
        }

        [Fact]
        public void StrictCompletenessDetectsEntriesLostAtEndOfStream()
        {
            ExchangeStateMachine sm = Invoker(strict: true);
            sm.OnData(0, Ts("e", 1));

            InboundDecision decision = sm.OnLast(3, Ts("e", 4));

            Assert.Equal(InboundAction.SendIncomplete, decision.Action);
            Assert.Equal(3u, decision.ReplyReferenceIndex);
            Assert.False(sm.ConsumedClosed);
        }

        [Fact]
        public void StrictCompletenessIgnoresStaleRedeliveredAliveCount()
        {
            // TLA+ Fix 1: c:0:alive (ts 1) and d:0 (ts 2) are redelivered in order after a persistent-session reconnect.
            ExchangeStateMachine sm = Invoker(strict: true);
            Assert.Equal(InboundAction.Ignore, sm.OnAlive(0, Ts("e", 1)).Action);
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e", 2)).Action);

            Assert.Equal(InboundAction.Ignore, sm.OnAlive(0, Ts("e", 1)).Action);
            Assert.Equal(InboundAction.AckDuplicate, sm.OnData(0, Ts("e", 2)).Action);
            Assert.Equal(ExchangeState.Active, sm.State);

            // A fresh alive's count is checked: c:1:alive is right, c:0:alive later than every entry means one was lost.
            Assert.Equal(InboundAction.Ignore, sm.OnAlive(1, Ts("e", 3)).Action);
            Assert.Equal(InboundAction.SendIncomplete, sm.OnAlive(0, Ts("e", 4)).Action);
        }

        [Fact]
        public void StaleAliveFromAnotherProducerStillFailsStrictCompleteness()
        {
            ExchangeStateMachine sm = Invoker(strict: true);
            sm.OnData(0, Ts("e1", 2));

            Assert.Equal(InboundAction.SendIncomplete, sm.OnAlive(0, Ts("e2", 1)).Action);
        }

        [Fact]
        public void PermissiveModeAcceptsGapsAndProducerChanges()
        {
            ExchangeStateMachine sm = Invoker();
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e1", 1)).Action);
            Assert.Equal(InboundAction.AcceptData, sm.OnData(5, Ts("e1", 2)).Action);
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("e2", 1)).Action);
            Assert.Equal(InboundAction.Ignore, sm.OnAlive(9, Ts("e3", 1)).Action);
            Assert.Equal(InboundAction.ConsumedStreamClosed, sm.OnLast(1, Ts("e2", 2)).Action);
            Assert.Null(sm.ExpectedNodeId);
        }

        [Fact]
        public async Task FailedAfterConsumedLastFaultsOnlyCompletion()
        {
            // A replacement executor that does not know the response stream already closed sends Failed.
            ExchangeStateMachine sm = Invoker();
            sm.OnData(0, Ts("e1", 1));
            Assert.Equal(ConsumedStreamSignal.CloseGracefully, sm.OnLast(1, Ts("e1", 2)).ConsumedStream);
            Assert.Equal(ExchangeState.Active, sm.State);

            InboundDecision decision = sm.OnStatus(StreamStatusCode.Failed, statusMessage: "bad cp", applicationErrorCode: "BadContinuationPointInvalid", applicationErrorPayload: "{}");

            Assert.Equal(InboundAction.NoReply, decision.Action);
            Assert.True(decision.BecameTerminal);
            Assert.Equal(ExchangeState.Failed, sm.State);
            Assert.Equal(ConsumedStreamSignal.None, decision.ConsumedStream);
            Assert.Null(sm.ConsumedStreamError);
            StreamingApplicationException appError = await Assert.ThrowsAsync<StreamingApplicationException>(() => sm.Completion);
            Assert.Equal("BadContinuationPointInvalid", appError.ErrorCode);
            Assert.True(appError.IsRemote);
            Assert.Same(appError, sm.TerminalError);
        }

        [Fact]
        public async Task FailedBeforeLastFaultsConsumedStreamAndCompletion()
        {
            ExchangeStateMachine sm = Invoker();
            sm.OnData(0, Ts("e1", 1));

            InboundDecision decision = sm.OnStatus(StreamStatusCode.Failed, statusMessage: "handler threw");

            Assert.Equal(ConsumedStreamSignal.Fault, decision.ConsumedStream);
            AkriMqttException error = Assert.IsType<AkriMqttException>(decision.Error);
            Assert.Equal(AkriMqttErrorKind.ExecutionException, error.Kind);
            Assert.Same(error, sm.ConsumedStreamError);
            Assert.Same(error, await Assert.ThrowsAsync<AkriMqttException>(() => sm.Completion));
        }

        [Theory]
        [InlineData(StreamStatusCode.Unresponsive, nameof(ExchangeState.TimedOut))]
        [InlineData(StreamStatusCode.Overflow, nameof(ExchangeState.Failed))]
        [InlineData(StreamStatusCode.Incomplete, nameof(ExchangeState.Failed))]
        [InlineData(StreamStatusCode.BadRequest, nameof(ExchangeState.Failed))]
        [InlineData(StreamStatusCode.UnsupportedMediaType, nameof(ExchangeState.Failed))]
        [InlineData(StreamStatusCode.VersionNotSupported, nameof(ExchangeState.Failed))]
        [InlineData(999u, nameof(ExchangeState.Failed))]
        public void ReceivedTerminalStatusesEndTheExchangeWithoutReply(uint statusCode, string expectedState)
        {
            foreach (bool canceling in new[] { false, true })
            {
                ExchangeStateMachine sm = Invoker();
                if (canceling)
                {
                    sm.TryInitiateCancel();
                }

                InboundDecision decision = sm.OnStatus(statusCode, referenceIndex: 4, statusMessage: "peer says");

                Assert.Equal(InboundAction.NoReply, decision.Action);
                Assert.Null(decision.ReplyStatusCode);
                Assert.Equal(Enum.Parse<ExchangeState>(expectedState), sm.State);
                AkriMqttException error = Assert.IsAssignableFrom<AkriMqttException>(decision.Error);
                Assert.True(error.IsRemote);
                Assert.False(error.IsShallow);
                Assert.Equal(CorrelationId, error.CorrelationId);
            }
        }

        [Fact]
        public void ReceivedOverflowAndIncompleteCarryReferencedIndex()
        {
            ExchangeStateMachine overflow = Invoker();
            Assert.Equal(7u, Assert.IsType<StreamOverflowException>(overflow.OnStatus(StreamStatusCode.Overflow, 7).Error).Index);

            ExchangeStateMachine incomplete = Invoker();
            Assert.Equal(3u, Assert.IsType<StreamIncompleteException>(incomplete.OnStatus(StreamStatusCode.Incomplete, 3).Error).ActualIndex);

            ExchangeStateMachine unknown = Invoker();
            Assert.Equal("999", Assert.IsType<AkriMqttException>(unknown.OnStatus(999).Error).HeaderValue);
        }

        [Fact]
        public void BufferOverflowSendsOverflowStatus()
        {
            ExchangeStateMachine sm = Executor();
            Assert.Equal(InboundAction.AcceptData, sm.OnData(0, Ts("i", 1)).Action);

            InboundDecision decision = sm.OnBufferOverflow(0);

            Assert.Equal(InboundAction.SendOverflow, decision.Action);
            Assert.Equal(StreamStatusCode.Overflow, decision.ReplyStatusCode);
            Assert.Equal(ConsumedStreamSignal.Fault, decision.ConsumedStream);
            Assert.False(Assert.IsType<StreamOverflowException>(decision.Error).IsRemote);
            Assert.Equal(InboundAction.Ignore, sm.OnBufferOverflow(1).Action);
        }

        [Fact]
        public void LocalTimeoutsEndActiveAndCancelingExchanges()
        {
            ExchangeStateMachine active = Invoker();
            Assert.True(active.OnExchangeTimeout(TimeSpan.FromSeconds(10)));
            Assert.Equal(ExchangeState.TimedOut, active.State);
            Assert.True(active.HasTimedOut);
            Assert.Equal(StreamingErrors.ExchangeTimeoutName, Assert.IsType<AkriMqttException>(active.TerminalError).TimeoutName);
            Assert.False(active.OnExchangeTimeout(TimeSpan.FromSeconds(10)));

            ExchangeStateMachine canceling = Invoker();
            canceling.TryInitiateCancel();
            Assert.True(canceling.OnExchangeTimeout(TimeSpan.FromSeconds(10)));
            Assert.Equal(ExchangeState.CanceledOwn, canceling.State);

            ExchangeStateMachine silent = Executor();
            Assert.Equal(LivenessTimeoutOutcome.TimedOutSendUnresponsive, silent.OnLivenessTimeout(TimeSpan.FromSeconds(2)));
            Assert.Equal(StreamingErrors.LivenessTimeoutName, Assert.IsType<AkriMqttException>(silent.TerminalError).TimeoutName);
            Assert.Equal(LivenessTimeoutOutcome.AlreadyTerminal, silent.OnLivenessTimeout(TimeSpan.FromSeconds(2)));

            // A canceling side already announced its cancellation, so it sends no Unresponsive.
            ExchangeStateMachine silentCanceling = Executor();
            silentCanceling.TryInitiateCancel();
            Assert.Equal(LivenessTimeoutOutcome.CanceledOwn, silentCanceling.OnLivenessTimeout(TimeSpan.FromSeconds(2)));
            Assert.Equal(ExchangeState.CanceledOwn, silentCanceling.State);
        }

        [Fact]
        public void NoMatchingSubscribersEndsExchange()
        {
            ExchangeStateMachine invoker = Invoker();
            Assert.True(invoker.OnNoMatchingSubscribers());
            Assert.IsType<NoAvailableStreamingExecutorException>(invoker.TerminalError);
            Assert.Equal(ExchangeState.Failed, invoker.State);

            ExchangeStateMachine executor = Executor();
            Assert.True(executor.OnNoMatchingSubscribers());
            Assert.IsType<NoAvailableStreamingInvokerException>(executor.TerminalError);

            ExchangeStateMachine canceling = Invoker();
            canceling.TryInitiateCancel();
            Assert.True(canceling.OnNoMatchingSubscribers());
            Assert.Equal(ExchangeState.CanceledOwn, canceling.State);
            Assert.False(canceling.OnNoMatchingSubscribers());
        }

        [Fact]
        public void LocalStreamFailureSendsFailedOnlyBeforeOwnLast()
        {
            ExchangeStateMachine open = Executor();
            Assert.True(open.TryFailLocalStream(new InvalidOperationException("boom"), out bool sendOpen));
            Assert.True(sendOpen);
            Assert.Equal(ExchangeState.Failed, open.State);
            Assert.Equal(AkriMqttErrorKind.UnknownError, Assert.IsType<AkriMqttException>(open.TerminalError).Kind);
            Assert.False(open.TryFailLocalStream(new InvalidOperationException("again"), out _));

            ExchangeStateMachine closed = Executor();
            closed.MarkProducedLast();
            Assert.True(closed.TryFailLocalStream(new InvalidOperationException("boom"), out bool sendClosed));
            Assert.False(sendClosed);
            Assert.Equal(ExchangeState.Failed, closed.State);
        }

        [Fact]
        public async Task LocalStreamFailureWhileCancelingLeavesCancellationHandshakeIntact()
        {
            ExchangeStateMachine sm = Invoker();
            Assert.Equal(CancelInitiation.Initiated, sm.TryInitiateCancel());

            Assert.False(sm.TryFailLocalStream(new InvalidOperationException("boom"), out bool sendFailed));
            Assert.False(sendFailed);
            Assert.Equal(ExchangeState.Canceling, sm.State);
            Assert.Null(sm.TerminalError);
            Assert.False(sm.Completion.IsCompleted);

            Assert.Equal(InboundAction.NoReply, sm.OnStatus(StreamStatusCode.Canceled).Action);
            Assert.Equal(ExchangeState.CanceledOwn, sm.State);
            Assert.True(sm.IsCanceled);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sm.Completion);
        }

        [Fact]
        public void SessionLossFailsExchange()
        {
            ExchangeStateMachine sm = Invoker();
            Exception lost = StreamingErrors.SessionLost(null, CorrelationId);

            Assert.True(sm.OnSessionLost(lost));
            Assert.Same(lost, sm.TerminalError);
            Assert.False(sm.OnSessionLost(lost));
        }

        [Fact]
        public void TerminatedCallbackRunsOnceAndImmediatelyWhenAlreadyTerminal()
        {
            ExchangeStateMachine sm = Invoker();
            int calls = 0;
            sm.RegisterTerminatedCallback(_ => calls++);

            sm.OnExchangeTimeout(TimeSpan.FromSeconds(1));
            sm.OnExchangeTimeout(TimeSpan.FromSeconds(1));
            Assert.Equal(1, calls);

            sm.RegisterTerminatedCallback(_ => calls++);
            Assert.Equal(2, calls);
        }

        [Fact]
        public void OnPacketDispatchesByKind()
        {
            ExchangeStateMachine sm = Executor(strict: true);

            Assert.Equal(InboundAction.AcceptData, sm.OnPacket(ExchangeTestPackets.Data(CorrelationId, 0, Ts("i", 1))).Action);
            Assert.Equal(InboundAction.Ignore, sm.OnPacket(ExchangeTestPackets.Alive(CorrelationId, 1, Ts("i", 2))).Action);
            Assert.Equal(InboundAction.ConsumedStreamClosed, sm.OnPacket(ExchangeTestPackets.Last(CorrelationId, 1, Ts("i", 3))).Action);

            Dictionary<string, string> reason = new() { ["r"] = "v" };
            InboundDecision canceled = sm.OnPacket(ExchangeTestPackets.Status(CorrelationId, StreamStatusCode.Canceled, userProperties: reason));
            Assert.Equal(InboundAction.ReplyCanceled, canceled.Action);
            Assert.Equal("v", sm.GetCancellationRequestUserProperties()!["r"]);
        }

        [Fact]
        public async Task ConcurrentTerminationsProduceExactlyOneTerminalState()
        {
            for (int i = 0; i < 50; i++)
            {
                ExchangeStateMachine sm = Invoker();
                int terminations = 0;
                sm.RegisterTerminatedCallback(_ => Interlocked.Increment(ref terminations));

                await Task.WhenAll(
                    Task.Run(() => sm.OnStatus(StreamStatusCode.Canceled)),
                    Task.Run(() => sm.OnExchangeTimeout(TimeSpan.FromSeconds(1))),
                    Task.Run(() => sm.OnStatus(StreamStatusCode.Failed)),
                    Task.Run(() => sm.OnBufferOverflow(0)));

                Assert.Equal(1, terminations);
                Assert.True(sm.IsTerminal);
                Assert.True(sm.Completion.IsCompleted);
            }
        }
    }
}
