// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Threading.Channels;
using Azure.Iot.Operations.Protocol.Streaming;
using Azure.Iot.Operations.Protocol.Streaming.Internal;

namespace Azure.Iot.Operations.Protocol.UnitTests.Streaming
{
    public class InboundStreamBufferTests
    {
        private static readonly Guid CorrelationId = Guid.NewGuid();

        public static TheoryData<string> StreamErrors => new() { "Overflow", "Incomplete", "Failed" };

        private static Exception CreateError(string kind) => kind switch
        {
            "Overflow" => StreamingErrors.OverflowLocal(3, CorrelationId),
            "Incomplete" => StreamingErrors.IncompleteSent(2, 4, producerChanged: false, CorrelationId),
            _ => StreamingErrors.ExecutionErrorReceived("peer failed", CorrelationId),
        };

        private static async Task<(List<int> Items, Exception? Error)> DrainAsync(InboundStreamBuffer<int> buffer, CancellationToken cancellationToken = default)
        {
            List<int> items = [];
            try
            {
                await foreach (int item in buffer.ReadAllAsync(cancellationToken))
                {
                    items.Add(item);
                }
            }
            catch (Exception ex)
            {
                return (items, ex);
            }

            return (items, null);
        }

        [Fact]
        public void CapacityMustBeAtLeastOne()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new InboundStreamBuffer<int>(0));
            Assert.Equal(1, new InboundStreamBuffer<int>(1).Capacity);
        }

        [Fact]
        public void TryEnqueueFailsWhenFull()
        {
            InboundStreamBuffer<int> buffer = new(2);

            Assert.True(buffer.TryEnqueue(1));
            Assert.True(buffer.TryEnqueue(2));
            Assert.False(buffer.TryEnqueue(3));
            Assert.Equal(2, buffer.Count);
        }

        [Fact]
        public async Task GracefulCompletionDrainsBufferedEntriesThenEnds()
        {
            InboundStreamBuffer<int> buffer = new(3);
            buffer.TryEnqueue(1);
            buffer.TryEnqueue(2);

            Assert.True(buffer.CompleteGracefully());
            Assert.False(buffer.TryEnqueue(3));

            (List<int> items, Exception? error) = await DrainAsync(buffer);
            Assert.Equal([1, 2], items);
            Assert.Null(error);
            await buffer.Completion;
        }

        [Theory]
        [MemberData(nameof(StreamErrors))]
        public async Task FaultYieldsBufferedEntriesBeforeTheError(string kind)
        {
            // ADR 25: the consumer's application first receives the buffered entries, then the error.
            Exception streamError = CreateError(kind);
            InboundStreamBuffer<int> buffer = new(2);
            Assert.True(buffer.TryEnqueue(1));
            Assert.True(buffer.TryEnqueue(2));
            Assert.False(buffer.TryEnqueue(3));

            Assert.True(buffer.FaultAfterBufferedEntries(streamError));

            (List<int> items, Exception? error) = await DrainAsync(buffer);
            Assert.Equal([1, 2], items);
            Assert.Same(streamError, error);
        }

        [Fact]
        public async Task UnderlyingBoundedChannelYieldsBufferedItemsBeforeCompletionError()
        {
            // The guarantee InboundStreamBuffer relies on, checked against System.Threading.Channels directly.
            Channel<int> channel = Channel.CreateBounded<int>(2);
            channel.Writer.TryWrite(1);
            channel.Writer.TryWrite(2);
            InvalidOperationException streamError = new("stream failed");
            Assert.True(channel.Writer.TryComplete(streamError));

            List<int> items = [];
            Exception? thrown = null;
            try
            {
                await foreach (int item in channel.Reader.ReadAllAsync())
                {
                    items.Add(item);
                }
            }
            catch (Exception ex)
            {
                thrown = ex;
            }

            Assert.Equal([1, 2], items);
            Assert.Same(streamError, thrown);
        }

        [Fact]
        public async Task WaitingConsumerReceivesLaterEntriesThenError()
        {
            InboundStreamBuffer<int> buffer = new(4);
            Task<(List<int> Items, Exception? Error)> drain = DrainAsync(buffer);

            buffer.TryEnqueue(1);
            buffer.TryEnqueue(2);
            StreamIncompleteException incomplete = StreamingErrors.IncompleteSent(3, 5, producerChanged: false, CorrelationId);
            buffer.FaultAfterBufferedEntries(incomplete);

            (List<int> items, Exception? error) = await drain.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal([1, 2], items);
            Assert.Same(incomplete, error);
        }

        [Fact]
        public async Task FaultAfterGracefulCompletionKeepsTheNormalEnd()
        {
            // A Failed after the consumed stream's last keeps the stream's entries and its normal end.
            InboundStreamBuffer<int> buffer = new(2);
            buffer.TryEnqueue(1);
            Assert.True(buffer.CompleteGracefully());

            Assert.False(buffer.FaultAfterBufferedEntries(new InvalidOperationException("late failure")));
            Assert.False(buffer.CompleteGracefully());

            (List<int> items, Exception? error) = await DrainAsync(buffer);
            Assert.Equal([1], items);
            Assert.Null(error);
        }

        [Fact]
        public async Task ConsumerCancellationStopsOnlyItsIteration()
        {
            InboundStreamBuffer<int> buffer = new(2);
            using CancellationTokenSource cts = new();
            Task<(List<int> Items, Exception? Error)> drain = DrainAsync(buffer, cts.Token);

            buffer.TryEnqueue(1);
            await Task.Yield();
            cts.Cancel();

            (_, Exception? error) = await drain.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsAssignableFrom<OperationCanceledException>(error);
            Assert.False(buffer.IsCompleted);
        }
    }
}
