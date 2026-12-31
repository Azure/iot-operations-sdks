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
    // Steps: first, d<i>, last<i> and alive<i> are the peer's control and data messages, "@F" marking a second producer;
    // s<code>[+<reason>] is a peer status, with an optional cancellation reason; bad<i> is data and badfirst a first with an
    // unsupported version; unread has an unreadable __stream; noresp is a first without a response topic. On the executor the first
    // message goes through Begin, and a "busy:" prefix marks the executor as at capacity. Local events: cancel, closed (this side's
    // last was sent), ovf<i>, T (exchange timeout), L (liveness timeout), end (peer unreachable or session lost), fail (this side's
    // stream failed), abort, hb (next heartbeat).
    //
    // Outcomes: begin, deliver, close, - (nothing), <code>/<index> (status reply), and for hb: Alive, RepeatedLast, Status (a
    // re-issued Canceled) or Heartbeat (nothing to send).
    public class ExchangeStateMachineTests
    {
        private static readonly Utf8JsonSerializer Serializer = new();

        [Theory]
        // Exchange completion: graceful only when both streams have closed, in either order.
        [InlineData("inv", false, "closed d0 d1 last2", "- deliver deliver close", "Completed")]
        [InlineData("inv", false, "d0 last1 closed", "deliver close -", "Completed")]
        [InlineData("inv", false, "d0 last1", "deliver close", "Active")]
        [InlineData("inv", false, "last0", "close", "Active")]
        // De-duplication: an index that is not above the highest one received is a redelivery, also after a gap and after last.
        [InlineData("inv", false, "d0 d0 d1 d0", "deliver - deliver -", "Active")]
        [InlineData("inv", false, "d0 d2 d1 d2 d3", "deliver deliver - - deliver", "Active")]
        [InlineData("inv", false, "d0 last1 d0", "deliver close -", "Active")]
        // last receipt: new data after last is a violation; a repeated last is ignored.
        [InlineData("inv", false, "d0 last1 d1", "deliver close 400/1", "Failed")]
        [InlineData("inv", false, "d0 last1 last1", "deliver close -", "Active")]
        // Producer: a second one is a conflict, whichever message it sends and before any other check of the stream.
        [InlineData("inv", false, "d0 d0@F", "deliver 409/0", "Failed")]
        [InlineData("inv", false, "d0 alive0@F", "deliver 409/0", "Failed")]
        [InlineData("inv", false, "alive0 last0@F", "- 409/0", "Failed")]
        [InlineData("inv", false, "d0 last1 d5@F", "deliver close 409/5", "Failed")]
        [InlineData("inv", true, "d0 d5@F", "deliver 409/5", "Failed")]
        // Completeness check: a lost entry at the start, in the middle, at the end, or revealed by a heartbeat.
        [InlineData("inv", true, "d1", "412/1", "Failed")]
        [InlineData("inv", true, "d0 d2", "deliver 412/2", "Failed")]
        [InlineData("inv", true, "d0 last2", "deliver 412/2", "Failed")]
        [InlineData("inv", true, "d0 alive2", "deliver 412/2", "Failed")]
        [InlineData("inv", false, "d0 alive2 d2 last9", "deliver - deliver close", "Active")]
        // A redelivery is no gap: neither an alive with an old count nor an entry or last received before.
        [InlineData("inv", true, "alive0 d0 alive0 d0 alive1 d1 last2 last2 d1", "- deliver - - - deliver close - -", "Active")]
        // Receiving a cancellation, in every state.
        [InlineData("inv", false, "d0 s499", "deliver 499/0", "Canceled")]
        [InlineData("inv", false, "s499 s499", "499/0 499/0", "Canceled")]
        [InlineData("inv", false, "cancel s499 s499", "499/0 - -", "Canceled")]
        [InlineData("inv", false, "T s499", "- -", "TimedOut")]
        // Sending a cancellation: a canceling side ignores data, violations and its own failures.
        [InlineData("inv", false, "cancel d0 last1 d0@F bad3 unread", "499/0 - - - - -", "Canceling")]
        [InlineData("inv", false, "cancel ovf0 fail", "499/0 - -", "Canceling")]
        [InlineData("inv", false, "cancel cancel", "499/0 499/0", "Canceling")]
        [InlineData("inv", false, "T cancel", "- -", "TimedOut")]
        // What ends the wait of a canceling side; it always ends canceled.
        [InlineData("inv", false, "cancel s500", "499/0 -", "Canceled")]
        [InlineData("inv", false, "cancel s408", "499/0 -", "Canceled")]
        [InlineData("inv", false, "closed cancel last0", "- 499/0 -", "Canceled")]
        [InlineData("inv", false, "last0 cancel closed", "close 499/0 -", "Canceled")]
        [InlineData("inv", false, "cancel end", "499/0 -", "Canceled")]
        [InlineData("inv", false, "cancel T", "499/0 -", "Canceled")]
        [InlineData("inv", false, "cancel L", "499/0 -", "Canceled")]
        // Timeouts and liveness.
        [InlineData("inv", false, "T", "-", "TimedOut")]
        [InlineData("inv", false, "L", "408/0", "TimedOut")]
        [InlineData("inv", false, "hb closed hb cancel hb T hb", "Alive - RepeatedLast 499/0 Status - Heartbeat", "Canceled")]
        // Statuses from the peer, failures, overflow and violations; a terminal exchange ignores everything else.
        [InlineData("inv", false, "d0 s500", "deliver -", "Failed")]
        [InlineData("inv", false, "s408", "-", "TimedOut")]
        [InlineData("inv", false, "s418", "-", "Failed")]
        [InlineData("inv", false, "d0 last1 s500", "deliver close -", "Failed")]
        [InlineData("inv", false, "d0 ovf1", "deliver 429/1", "Failed")]
        [InlineData("inv", false, "bad3", "505/3", "Failed")]
        [InlineData("inv", false, "unread", "400/0", "Failed")]
        [InlineData("inv", false, "first", "400/0", "Failed")]
        [InlineData("inv", false, "end", "-", "Failed")]
        [InlineData("inv", false, "fail", "500/0", "Failed")]
        [InlineData("inv", false, "closed fail", "- -", "Failed")]
        [InlineData("inv", false, "d0 abort", "deliver -", "Canceled")]
        [InlineData("inv", false, "T d0 last1 s500 bad1 d0@F L", "- - - - - - -", "TimedOut")]
        // Executor: only a valid first begins an exchange; its repeat is ignored.
        [InlineData("exe", false, "first d0 d1 last2 closed", "begin deliver deliver close -", "Completed")]
        [InlineData("exe", false, "first last0", "begin close", "Active")]
        [InlineData("exe", false, "first first d0 first", "begin - deliver -", "Active")]
        [InlineData("exe", false, "first first@F", "begin 409/0", "Failed")]
        [InlineData("exe", false, "first d0@F", "begin 409/0", "Failed")]
        [InlineData("exe", false, "busy:first d0", "503/0 -", "Failed")]
        // Executor: every other message of an unknown exchange. An answered one leaves a tombstone.
        [InlineData("exe", false, "badfirst", "505/0", "Failed")]
        [InlineData("exe", false, "busy:badfirst", "505/0", "Failed")]
        [InlineData("exe", false, "unread first", "400/0 -", "Failed")]
        [InlineData("exe", false, "d0 first", "412/0 -", "Failed")]
        [InlineData("exe", false, "d3", "412/3", "Failed")]
        [InlineData("exe", false, "bad3", "412/3", "Failed")]
        [InlineData("exe", false, "last1 last1", "412/1 -", "Failed")]
        [InlineData("exe", false, "s499 s499", "499/0 499/0", "Canceled")]
        [InlineData("exe", false, "alive0 first", "- begin", "Active")]
        [InlineData("exe", false, "s500 first", "- begin", "Active")]
        [InlineData("exe", false, "noresp", "-", "Active")]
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
            machine = new(requireCompleteStream: false, error =>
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
            Assert.Equal(ExchangeState.TimedOut, machine.State);
        }

        [Fact]
        public void GracefulCompletionReportsNoError()
        {
            Harness harness = new(false, false);

            harness.Step("closed");
            harness.Step("last0");

            Assert.Equal(1, harness.Terminations);
            Assert.Null(harness.Reported);
            Assert.True(harness.Machine.Completion.IsCompletedSuccessfully);
        }

        [Theory]
        [InlineData("closed last0", "RanToCompletion")]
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

            Assert.Equal(ExchangeState.Canceled, harness.Machine.State);
            AkriMqttException error = harness.Machine.StreamError!;
            Assert.Equal((AkriMqttErrorKind.Cancellation, isRemote), (error.Kind, error.IsRemote));
            Assert.Equal(reason, harness.Machine.PeerCancelProperties?["reason"]);
        }

        // The peer can also give its reason as a status message.
        [Fact]
        public void CancellationErrorCarriesThePeersMessage()
        {
            MqttApplicationMessage message = StreamHeaderCodec.Create("t", Guid.Empty.ToByteArray(), StreamHeaderCodec.FormatStatus(0), 10);
            StreamHeaderCodec.AddStatus(message, new StatusReply(StreamHeaderCodec.Canceled, 0, "shutting down"));
            ExchangeStateMachine machine = new(requireCompleteStream: false, _ => { });

            machine.OnPacket(StreamHeaderCodec.Decode<string>(message, fromInvoker: false, Serializer)!);

            Assert.Equal(("shutting down", true), (machine.StreamError!.Message, machine.StreamError.IsRemote));
        }

        [Fact]
        public void OwnCancellationReasonTravelsOnEveryReissue()
        {
            ExchangeStateMachine machine = new(requireCompleteStream: false, _ => { });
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
            harness.Step("last0");
            harness.Step("s500");

            Assert.Null(harness.Machine.StreamError);
            Assert.Equal(AkriMqttErrorKind.ExecutionException, Assert.IsType<AkriMqttException>(harness.Machine.Completion.Exception!.InnerException).Kind);
        }

        [Fact]
        public void IncompleteNamesTheExpectedAndActualIndex()
        {
            Harness harness = new(false, true);
            harness.Step("d0");
            harness.Step("d2");

            StreamIncompleteException error = Assert.IsType<StreamIncompleteException>(harness.Machine.StreamError);
            Assert.Equal((1u, 2u, false), (error.ExpectedIndex, error.ActualIndex, error.IsRemote));
        }

        [Theory]
        [InlineData("d0", true)]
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
            private static readonly Guid Producer = Guid.NewGuid();
            private static readonly Guid SecondProducer = Guid.NewGuid();

            private readonly bool _isExecutor;
            private bool _begun;

            internal Harness(bool isExecutor, bool strict)
            {
                _isExecutor = isExecutor;
                Machine = new ExchangeStateMachine(strict, error =>
                {
                    Terminations++;
                    Reported = error;
                });
            }

            internal ExchangeStateMachine Machine { get; }

            internal int Terminations { get; private set; }

            internal AkriMqttException? Reported { get; private set; }

            internal string State => Machine.State.ToString();

            internal string Step(string step)
            {
                switch (step)
                {
                    case "cancel": return Format(Machine.Cancel(null));
                    case "closed": return Format(Machine.ProducedClosed());
                    case "T": return Format(Machine.ExchangeTimedOut(TimeSpan.FromSeconds(10)));
                    case "L": return Format(Machine.LivenessTimedOut(TimeSpan.FromSeconds(1)));
                    case "end": return Format(Machine.End(StreamingErrors.NoExecutor()));
                    case "fail": return Format(Machine.Failed(StreamingErrors.PublishFailed(MqttClientPublishReasonCode.NotAuthorized, null), new StatusReply(500, 0, "rejected")));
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
                Match entry = Regex.Match(step, @"^(d|last|alive|bad)(\d+)(@F)?$");
                Match first = Regex.Match(step, "^(first|badfirst|noresp)(@F)?$");
                Match status = Regex.Match(step, @"^s(\d+)(?:\+(\w+))?$");
                Guid producerId = entry.Groups[3].Success || first.Groups[2].Success ? SecondProducer : Producer;
                string kind = entry.Success ? entry.Groups[1].Value : first.Success ? first.Groups[1].Value : status.Success ? "status" : step;
                uint index = entry.Success ? uint.Parse(entry.Groups[2].Value) : 0;
                string stream = kind switch
                {
                    "d" or "bad" => StreamHeaderCodec.FormatData(index, producerId),
                    "last" or "alive" => StreamHeaderCodec.FormatControl(index, kind == "last", producerId),
                    "first" or "badfirst" or "noresp" => StreamHeaderCodec.FormatFirst(producerId, 10, null),
                    "status" => StreamHeaderCodec.FormatStatus(0),
                    "unread" => "d:0",
                    _ => throw new ArgumentException($"Unknown step '{step}'."),
                };

                MqttApplicationMessage message = StreamHeaderCodec.Create("t", Guid.Empty.ToByteArray(), stream, 10);
                if (kind is "d" or "bad")
                {
                    StreamHeaderCodec.AddPayload(message, Serializer.ToBytes("x"), []);
                }

                if (kind.StartsWith("bad", StringComparison.Ordinal))
                {
                    message.UserProperties!.RemoveAll(p => p.Name == "__protVer");
                    message.AddUserProperty("__protVer", "2.0");
                }

                if (status.Success)
                {
                    message.AddUserProperty(AkriSystemProperties.Status, status.Groups[1].Value);
                    if (status.Groups[2].Success)
                    {
                        message.AddUserProperty("reason", status.Groups[2].Value);
                    }
                }

                if (_isExecutor && kind != "noresp")
                {
                    StreamHeaderCodec.AddRequestProperties(message, "clients/inv/t", "inv");
                }

                return StreamHeaderCodec.Decode<string>(message, _isExecutor, Serializer)!;
            }

            private static string Format(Decision decision)
            {
                return decision.Reply is { } reply
                    ? $"{reply.Code}/{reply.Index}"
                    : decision.Effect switch { Effect.Begin => "begin", Effect.Deliver => "deliver", Effect.CloseConsumed => "close", _ => "-" };
            }
        }
    }
}
