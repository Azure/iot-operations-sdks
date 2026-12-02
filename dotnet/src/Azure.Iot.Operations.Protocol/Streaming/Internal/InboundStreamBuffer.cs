// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    /// <summary>
    /// The bounded buffer between received stream entries and the application consuming them (ADR 25 "Flow control").
    /// </summary>
    /// <remarks>
    /// <para>
    /// The receiving side writes with <see cref="TryEnqueue"/>, which never waits: a full buffer is an <c>Overflow</c>, which the caller
    /// reports with a <c>429</c> status. The stream ends either normally with <see cref="CompleteGracefully"/> (the peer's <c>last</c>) or
    /// with an error with <see cref="FaultAfterBufferedEntries"/>; either way, the consumer first receives every entry already buffered.
    /// </para>
    /// <para>
    /// The consumer iterates <see cref="ReadAllAsync"/>. Its cancellation token is the consumer's own: canceling it stops that iteration,
    /// whereas a stream error never discards buffered entries.
    /// </para>
    /// </remarks>
    /// <typeparam name="T">The type of a buffered entry.</typeparam>
    internal sealed class InboundStreamBuffer<T>
    {
        private readonly Channel<T> _channel;
        private int _completed;

        /// <summary>
        /// Creates a buffer holding at most <paramref name="capacity"/> entries the application has not yet taken.
        /// </summary>
        /// <param name="capacity">The stream buffer limit; at least 1.</param>
        public InboundStreamBuffer(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

            Capacity = capacity;
            _channel = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        }

        public int Capacity { get; }

        /// <summary>The number of entries buffered and not yet taken by the application.</summary>
        public int Count => _channel.Reader.Count;

        /// <summary>True once the stream was ended, normally or with an error.</summary>
        public bool IsCompleted => Volatile.Read(ref _completed) != 0;

        /// <summary>Completes once the stream ended and every buffered entry was taken; faults with the stream's error, if any.</summary>
        public Task Completion => _channel.Reader.Completion;

        /// <summary>
        /// Buffers a received entry.
        /// </summary>
        /// <returns>True if the entry was buffered; false if the buffer is full (an overflow) or the stream already ended.</returns>
        public bool TryEnqueue(T item) => !IsCompleted && _channel.Writer.TryWrite(item);

        /// <summary>
        /// Ends the stream normally: the consumer receives the buffered entries and then its iteration ends.
        /// </summary>
        /// <returns>True if this call ended the stream.</returns>
        public bool CompleteGracefully() => TryMarkCompleted() && _channel.Writer.TryComplete();

        /// <summary>
        /// Ends the stream with an error, unless it already ended: the consumer receives the buffered entries and then the error.
        /// </summary>
        /// <returns>True if this call ended the stream.</returns>
        public bool FaultAfterBufferedEntries(Exception error)
        {
            ArgumentNullException.ThrowIfNull(error);

            return TryMarkCompleted() && _channel.Writer.TryComplete(error);
        }

        /// <summary>
        /// Yields every buffered entry as it arrives, then ends normally or throws the stream's error.
        /// </summary>
        /// <param name="cancellationToken">The consumer's own cancellation of its iteration.</param>
        public async IAsyncEnumerable<T> ReadAllAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ChannelReader<T> reader = _channel.Reader;
            while (true)
            {
                bool more;
                try
                {
                    // WaitToReadAsync reports the stream's end (or error) only once every buffered entry has been read.
                    more = await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (ChannelClosedException closed) when (closed.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(closed.InnerException).Throw();
                    throw;
                }

                if (!more)
                {
                    yield break;
                }

                while (reader.TryRead(out T? item))
                {
                    yield return item;
                }
            }
        }

        private bool TryMarkCompleted() => Interlocked.Exchange(ref _completed, 1) == 0;
    }
}
