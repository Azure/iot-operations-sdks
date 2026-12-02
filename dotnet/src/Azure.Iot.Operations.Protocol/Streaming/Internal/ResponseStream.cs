// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Azure.Iot.Operations.Protocol.Streaming.Internal
{
    // The response stream handed back to the invoker's caller: the readable entries plus the awaitable stream metadata.
    internal sealed class ResponseStream<T> : IResponseStream<T>
        where T : class
    {
        public ResponseStream(IAsyncEnumerable<T> entries, Task<ResponseStreamMetadata> streamMetadata)
        {
            ArgumentNullException.ThrowIfNull(entries);
            ArgumentNullException.ThrowIfNull(streamMetadata);
            Entries = entries;
            StreamMetadata = streamMetadata;
        }

        public IAsyncEnumerable<T> Entries { get; }

        public Task<ResponseStreamMetadata> StreamMetadata { get; }
    }
}
