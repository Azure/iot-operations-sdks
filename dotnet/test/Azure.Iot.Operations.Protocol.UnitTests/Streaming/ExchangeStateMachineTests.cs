// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using Azure.Iot.Operations.Protocol.Models;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.UnitTests.Serializers.JSON;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    // Rows drive one side's state machine through a sequence of steps and check what each step decides.
    //
    // Steps: d<i>@<clock>, last<i>@<clock>, alive<i>@<clock> are the peer's data and control messages (clock as in
    // HlcDeduplicatorTests); s<code>[+<reason>] is a peer status, with an optional cancellation reason; bad<i> is data with an
    // unsupported version; noresp is data without a response topic. On the executor the first message goes through Begin, and a
    // "busy:" prefix marks the executor as at capacity. Local events: cancel, closed (this side's last was sent), ovf<i>, T
    // (exchange timeout), L (liveness timeout), nms (no matching subscribers), fail (no reply), failr (with a Failed reply), abort,
    // hb (next heartbeat).
    //
    // Outcomes: deliver, close, - (nothing), <code>/<index> (status reply), and for hb: Alive, RepeatedLast, Status (a re-issued
    // Canceled) or Heartbeat (nothing to send).
    public class ExchangeStateMachineTests
    {
        private static readonly Utf8JsonSerializer Serializer = new();

        [Theory]
        // Exchange completion: graceful only when both streams have closed, in either order.
        [InlineData("inv", false, "closed d0@E1 d1@E2 last2@E3", "- deliver deliver close", "Completed")]
        [InlineData("inv", false, "d0@E1 last1@E2 closed", "deliver close -", "Completed")]
        [InlineData("inv", false, "d0@E1 last1@E2", "deliver close", "Active")]
        [InlineData("inv", false, "last0@E1", "close", "Active")]
        // De-duplication by index and timestamp; a restarted producer reuses an index with a new timestamp.
        [InlineData("inv", false, "d0@E1 d0@E1 d1@E2 d0@E1", "deliver - deliver -", "Active")]
        [InlineData("inv", false, "d0@E1 d1@E2 d0@F1", "deliver deliver deliver", "Active")]
        // last receipt: new data after last is a violation, a redelivery or a repeated last is not.
        [InlineData("inv", false, "d0@E1 last1@E2 d1@E3", "deliver close 400/1", "Failed")]
        [InlineData("inv", false, "d0@E1 last1@E2 d0@E1", "deliver close -", "Active")]
        [InlineData("inv", false, "d0@E1 last1@E2 last1@E3", "deliver close -", "Active")]
        [InlineData("inv", false, "d0@E1 d1@E2 last1@E3", "deliver deliver close", "Active")]
        // Strict completeness: a lost entry, a missing tail, or a changed producer.
        [InlineData("inv", true, "d0@E1 d2@E3", "deliver 412/2", "Failed")]
        [InlineData("inv", true, "d0@E1 d1@F1", "deliver 412/1", "Failed")]
        [InlineData("inv", true, "d0@E1 d1@E2 last1@E3", "deliver deliver 412/1", "Failed")]
        [InlineData("inv", true, "d0@E1 last1@F1", "deliver 412/1", "Failed")]
        [InlineData("inv", true, "alive0@E1 d0@F1", "- 412/0", "Failed")]
        [InlineData("inv", true, "d0@E1 alive0@E2", "deliver 412/0", "Failed")]
        [InlineData("inv", true, "d0@E1 alive1@E2 d1@E3 last2@E4", "deliver - deliver close", "Active")]
        // TLA+ repro 1 (fix 1): a redelivered alive older than accepted data does not fail a healthy strict stream.
        [InlineData("inv", true, "alive0@E1 d0@E2 alive0@E1 d0@E2", "- deliver - -", "Active")]
        // Receiving a cancellation, in every state.
        [InlineData("inv", false, "d0@E1 s499", "deliver 499/0", "Canceled")]
        [InlineData("inv", false, "s499 s499", "499/0 499/0", "Canceled")]
        [InlineData("inv", false, "cancel s499 s499", "499/0 - -", "Canceled")]
        [InlineData("inv", false, "T s499", "- -", "TimedOut")]
        // Sending a cancellation: canceling still consumes; it ends on the answer, a timeout, or no subscriber.
        [InlineData("inv", false, "cancel d0@E1 last1@E2", "499/0 deliver close", "Canceling")]
        [InlineData("inv", false, "cancel cancel", "499/0 499/0", "Canceling")]
        [InlineData("inv", false, "cancel T", "499/0 -", "Canceled")]
        [InlineData("inv", false, "cancel nms", "499/0 -", "Canceled")]
        [InlineData("inv", false, "cancel s500", "499/0 -", "Failed")]
        [InlineData("inv", false, "cancel s408", "499/0 -", "TimedOut")]
        [InlineData("inv", false, "T cancel", "- -", "TimedOut")]
        // TLA+ repro 5a (fix 5): canceling after this side's last, the peer's last completes the exchange.
        [InlineData("inv", false, "closed cancel last0@E1", "- 499/0 close", "Completed")]
        // TLA+ repro 5b (fix 5): both canceled, this side's answer was dropped; the peer ignores re-issues, and this side ends
        // canceled at its liveness timeout without sending Unresponsive.
        [InlineData("inv", false, "cancel L", "499/0 -", "Canceled")]
        [InlineData("exe", false, "d0@I1 cancel s499 s499", "deliver 499/0 - -", "Canceled")]
        // Timeouts and liveness.
        [InlineData("inv", false, "T", "-", "TimedOut")]
        [InlineData("inv", false, "L", "408/0", "TimedOut")]
        [InlineData("inv", false, "hb closed hb cancel hb T hb", "Alive - RepeatedLast 499/0 Status - Heartbeat", "Canceled")]
        // Statuses from the peer, failures, overflow and violations; a terminal exchange ignores everything else.
        [InlineData("inv", false, "d0@E1 s500", "deliver -", "Failed")]
        [InlineData("inv", false, "s408", "-", "TimedOut")]
        [InlineData("inv", false, "s418", "-", "Failed")]
        [InlineData("inv", false, "d0@E1 last1@E2 s500", "deliver close -", "Failed")]
        [InlineData("inv", false, "d0@E1 ovf1", "deliver 429/1", "Failed")]
        [InlineData("inv", false, "bad3", "505/3", "Failed")]
        [InlineData("inv", false, "nms", "-", "Failed")]
        [InlineData("inv", false, "fail", "-", "Failed")]
        [InlineData("inv", false, "failr", "500/0", "Failed")]
        [InlineData("inv", false, "closed failr", "- -", "Failed")]
        [InlineData("inv", false, "d0@E1 abort", "deliver -", "Canceled")]
        [InlineData("inv", false, "T d0@E1 last1@E2 s500 bad1 L", "- - - - - -", "TimedOut")]
        // Executor: the message that may begin an exchange.
        [InlineData("exe", false, "d0@I1 d1@I2 last2@I3 closed", "deliver deliver close -", "Completed")]
        [InlineData("exe", false, "d1@I2", "deliver", "Active")]
        [InlineData("exe", false, "bad3", "505/3", "Failed")]
        [InlineData("exe", false, "last0@I1", "400/0", "Failed")]
        [InlineData("exe", false, "alive0@I1", "-", "Active")]
        [InlineData("exe", false, "s500", "-", "Active")]
        [InlineData("exe", false, "noresp", "-", "Active")]
        [InlineData("exe", false, "s499 s499", "499/0 499/0", "Canceled")]
        [InlineData("exe", false, "busy:d0@I1 d1@I2", "503/0 -", "Failed")]
        [InlineData("exe", false, "busy:bad3", "505/3", "Failed")]
        [InlineData("exe", false, "d0@I1 last0@I2", "deliver 400/0", "Failed")]
        // TLA+ repro 2 (fix 2): last never begins an exchange; its repeats hit the tombstone.
        [InlineData("exe", false, "last1@I2 last1@I3", "412/1 -", "Failed")]
        // TLA+ repro 3: a strict executor rejects a takeover, so complete delivery holds across both streams.
        [InlineData("exe", true, "d1@I2", "412/1", "Failed")]
        [InlineData("exe", true, "busy:d1@I2", "412/1", "Failed")]
        // TLA+ repro 4 (fix 4): an entry the crashed executor held reaches the takeover executor late and is delivered once, even
        // after last; without a takeover a lower timestamp is a redelivery.
        [InlineData("exe", false, "d1@I2 d0@I1 d0@I1", "deliver deliver -", "Active")]
        [InlineData("exe", false, "d1@I2 last2@I3 d0@I1 d0@I1", "deliver close - -", "Active")]
        [InlineData("exe", false, "d1@I2 last2@I3 d2@I4", "deliver close 400/2", "Failed")]
        [InlineData("exe", false, "d0@I1 d2@I3 d1@I2", "deliver deliver -", "Active")]
        public void Decides(string role, bool strict, string steps, string outcomes, string state)
        {
            Harness harness = new(role == "exe", strict);

            IEnumerable<string> actual = steps.Split(' ').Select(harness.Step);

            Assert.Equal(outcomes.Split(' '), actual);
            Assert.Equal(state, harness.State);
            Assert.Equal(state is "Completed" or "Canceled" or "Failed" or "TimedOut" ? 1 : 0, harness.Terminations);
        }

        [Fact]
        public void CompletionFollowsTheTerminatedCallback()
        {
            bool completedBeforeCallback = true;
            AkriMqttException? reported = null;
            ExchangeStateMachine machine = null!;
            machine = new(isExecutor: false, strict: false, error =>
            {
                reported = error;
                completedBeforeCallback = machine.Completion.IsCompleted;
            });

            machine.ExchangeTimedOut(TimeSpan.FromSeconds(3));

            Assert.False(completedBeforeCallback);
            AkriMqttException error = Assert.IsType<AkriMqttException>(machine.Completion.Exception!.InnerException);
            Assert.Same(error, reported);
            Assert.Equal(AkriMqttErrorKind.Timeout, error.Kind);
            Assert.Equal("ExchangeTimeout", error.TimeoutName);
            Assert.Equal(TimeSpan.FromSeconds(3), error.TimeoutValue);
            Assert.Same(error, machine.StreamError);
            Assert.True(machine.HasTimedOut);
        }

        [Fact]
        public void GracefulCompletionReportsNoError()
        {
            Harness harness = new(false, false);

            harness.Step("closed");
            harness.Step("last0@E1");

            Assert.Equal(1, harness.Terminations);
            Assert.Null(harness.Reported);
            Assert.True(harness.Machine.Completion.IsCompletedSuccessfully);
        }

        [Theory]
        [InlineData("closed last0@E1", "RanToCompletion")]
        [InlineData("s499", "Canceled")]
        [InlineData("cancel s499", "Canceled")]
        [InlineData("s500", "Faulted")]
        public void CompletionResolvesByOutcome(string steps, string status)
        {
            Harness harness = new(false, false);
            foreach (string step in steps.Split(' '))
            {
                harness.Step(step);
            }

            Assert.Equal(status, harness.Machine.Completion.Status.ToString());
        }

        // A cancellation is reported as remote only when the peer started it, and the peer's reason is kept.
        [Theory]
        [InlineData("s499+stop", true, "stop")]
        [InlineData("cancel s499", false, null)]
        [InlineData("cancel T", false, null)]
        public void CancellationErrorAndReason(string steps, bool isRemote, string? reason)
        {
            Harness harness = new(false, false);
            foreach (string step in steps.Split(' '))
            {
                harness.Step(step);
            }

            Assert.True(harness.Machine.IsCanceled);
            AkriMqttException error = harness.Machine.StreamError!;
            Assert.Equal((AkriMqttErrorKind.Cancellation, isRemote), (error.Kind, error.IsRemote));
            Assert.Equal(reason, harness.Machine.PeerCancelProperties?["reason"]);
        }

        [Fact]
        public void OwnCancellationReasonTravelsOnEveryReissue()
        {
            ExchangeStateMachine machine = new(isExecutor: false, strict: false, _ => { });
            Dictionary<string, string> reason = new() { ["reason"] = "done" };

            StatusReply first = machine.Cancel(reason).Reply!;
            StatusReply again = machine.Cancel(null).Reply!;
            (Outgoing kind, StatusReply? heartbeat) = machine.NextHeartbeat();

            Assert.Equal((499, 0u), (first.Code, first.Index));
            Assert.Same(reason, first.Properties);
            Assert.Same(reason, again.Properties);
            Assert.Equal(Outgoing.Status, kind);
            Assert.Same(reason, heartbeat!.Properties);
        }

        // A Failed that arrives after the consumed stream's last faults only the exchange: the stream keeps its normal end.
        [Fact]
        public void ClosedStreamKeepsItsNormalEnd()
        {
            Harness harness = new(false, false);
            harness.Step("last0@E1");
            harness.Step("s500");

            Assert.Null(harness.Machine.StreamError);
            Assert.Equal(AkriMqttErrorKind.ExecutionException, Assert.IsType<AkriMqttException>(harness.Machine.Completion.Exception!.InnerException).Kind);
        }

        [Theory]
        [InlineData("d0@E1 d2@E3", 1u, 2u, false)]
        [InlineData("d0@E1 d1@F1", 1u, 1u, true)]
        public void IncompleteNamesTheExpectedAndActualIndex(string steps, uint expected, uint actual, bool producerChanged)
        {
            Harness harness = new(false, true);
            foreach (string step in steps.Split(' '))
            {
                harness.Step(step);
            }

            StreamIncompleteException error = Assert.IsType<StreamIncompleteException>(harness.Machine.StreamError);
            Assert.Equal(expected, error.ExpectedIndex);
            Assert.Equal(actual, error.ActualIndex);
            Assert.Equal(producerChanged, error.ProducerChanged);
            Assert.False(error.IsRemote);
        }

        [Theory]
        [InlineData("d0@E1", true)]
        [InlineData("closed", false)]
        [InlineData("cancel", false)]
        [InlineData("T", false)]
        public void CanProduceOnlyWhileActiveAndOpen(string step, bool canProduce)
        {
            Harness harness = new(false, false);
            harness.Step(step);

            Assert.Equal(canProduce, harness.Machine.CanProduce);
        }

        private sealed class Harness
        {
            private readonly bool _isExecutor;
            private bool _begun;

            internal Harness(bool isExecutor, bool strict)
            {
                _isExecutor = isExecutor;
                Machine = new ExchangeStateMachine(isExecutor, strict, error =>
                {
                    Terminations++;
                    Reported = error;
                });
            }

            internal ExchangeStateMachine Machine { get; }

            internal int Terminations { get; private set; }

            internal AkriMqttException? Reported { get; private set; }

            internal string State => Machine.Completion.Status switch
            {
                TaskStatus.RanToCompletion => "Completed",
                TaskStatus.Canceled => "Canceled",
                TaskStatus.Faulted => Machine.HasTimedOut ? "TimedOut" : "Failed",
                _ => Machine.NextHeartbeat().Kind == Outgoing.Status ? "Canceling" : "Active",
            };

            internal string Step(string step)
            {
                switch (step)
                {
                    case "cancel": return Format(Machine.Cancel(null));
                    case "closed": return Format(Machine.ProducedClosed());
                    case "T": return Format(Machine.ExchangeTimedOut(TimeSpan.FromSeconds(10)));
                    case "L": return Format(Machine.LivenessTimedOut(TimeSpan.FromSeconds(1)));
                    case "nms": return Format(Machine.PeerUnreachable(StreamingErrors.NoExecutor()));
                    case "fail": return Format(Machine.Failed(StreamingErrors.StreamFailed(new InvalidOperationException("boom"))));
                    case "failr": return Format(Machine.Failed(StreamingErrors.PublishFailed(MqttClientPublishReasonCode.NotAuthorized, null), new StatusReply(500, 0, "rejected")));
                    case "abort": return Format(Machine.Abort());
                    case "hb": return Machine.NextHeartbeat().Kind.ToString();
                }

                if (step.StartsWith("ovf", StringComparison.Ordinal))
                {
                    return Format(Machine.Overflow(uint.Parse(step[3..])));
                }

                bool atCapacity = step.StartsWith("busy:", StringComparison.Ordinal);
                StreamPacket<string> packet = Packet(atCapacity ? step[5..] : step);
                if (!_isExecutor || _begun)
                {
                    return Format(Machine.OnPacket(packet));
                }

                Decision decision = Machine.Begin(packet, atCapacity);
                _begun = decision != default;
                return Format(decision);
            }

            private StreamPacket<string> Packet(string step)
            {
                uint? timeout = _isExecutor ? 10 : null;
                Match control = Regex.Match(step, @"^(d|last|alive|bad)(\d+)(?:@(\w\d+))?$");
                Match status = Regex.Match(step, @"^s(\d+)(?:\+(\w+))?$");
                MqttApplicationMessage message;
                if (control.Success)
                {
                    uint index = uint.Parse(control.Groups[2].Value);
                    string kind = control.Groups[1].Value;
                    string stream = kind is "d" or "bad" ? StreamHeaderCodec.Data(index, timeout, null) : StreamHeaderCodec.Control(index, kind == "last", timeout, null);
                    message = StreamHeaderCodec.Create("t", Guid.Empty.ToByteArray(), stream, 10);
                    HybridLogicalClock clock = control.Groups[3].Success ? HlcDeduplicatorTests.Clock(control.Groups[3].Value) : new HybridLogicalClock();
                    message.AddUserProperty(AkriSystemProperties.Timestamp, clock.EncodeToString());
                    if (kind is "d" or "bad")
                    {
                        StreamHeaderCodec.AddPayload(message, Serializer.ToBytes("x"), []);
                    }

                    if (kind == "bad")
                    {
                        message.UserProperties!.RemoveAll(p => p.Name == "__protVer");
                        message.AddUserProperty("__protVer", "2.0");
                    }
                }
                else if (status.Success)
                {
                    message = StreamHeaderCodec.Create("t", Guid.Empty.ToByteArray(), StreamHeaderCodec.Status(0, timeout, null), 10);
                    message.AddUserProperty(AkriSystemProperties.Status, status.Groups[1].Value);
                    if (status.Groups[2].Success)
                    {
                        message.AddUserProperty("reason", status.Groups[2].Value);
                    }
                }
                else
                {
                    Assert.Equal("noresp", step);
                    message = StreamHeaderCodec.Create("t", Guid.Empty.ToByteArray(), StreamHeaderCodec.Data(0, timeout, null), 10);
                    message.AddUserProperty(AkriSystemProperties.Timestamp, new HybridLogicalClock().EncodeToString());
                    StreamHeaderCodec.AddPayload(message, Serializer.ToBytes("x"), []);
                    return StreamHeaderCodec.Decode<string>(message, _isExecutor, Serializer)!;
                }

                if (_isExecutor)
                {
                    StreamHeaderCodec.AddRequestProperties(message, "clients/inv/t", "inv");
                }

                return StreamHeaderCodec.Decode<string>(message, _isExecutor, Serializer)!;
            }

            private static string Format(Decision decision)
            {
                return decision.Reply is { } reply
                    ? $"{reply.Code}/{reply.Index}"
                    : decision.Effect switch { Effect.Deliver => "deliver", Effect.CloseConsumed => "close", _ => "-" };
            }
        }
    }
}
