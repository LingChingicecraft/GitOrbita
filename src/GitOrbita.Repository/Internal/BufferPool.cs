////////////////////////////////////////////////////////////////////////////
//
// GitReader - Lightweight Git local repository traversal library.
// Copyright (c) Kouji Matsui (@kozy_kekyo, @kekyo@mi.kekyo.net)
//
// Licensed under Apache-v2: https://opensource.org/licenses/Apache-2.0
//
////////////////////////////////////////////////////////////////////////////

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace GitOrbita.Repository.Internal;

[DebuggerStepThrough]
internal struct BufferPoolBuffer : IDisposable
{
    private readonly BufferPool? pool; 
    private byte[] buffer;

    internal BufferPoolBuffer(
        BufferPool? pool, byte[] buffer, int length)
    {
        this.pool = pool;
        this.buffer = buffer;
        this.Length = length;
    }

    public void Dispose() =>
        this.pool?.Release(ref this.buffer);

    public int Length { get; }

    public byte this[int index]
    {
        get
        {
            Debug.Assert(index < this.Length);
            return this.buffer[index];
        }
        set
        {
            Debug.Assert(index < this.Length);
            this.buffer[index] = value;
        }
    }

    public DetachedBufferPoolBuffer Detach() =>
        new(this.pool, Interlocked.Exchange(ref this.buffer, null!), this.Length);

    public static implicit operator byte[](BufferPoolBuffer buffer) =>
        buffer.buffer;
}

[DebuggerStepThrough]
internal readonly struct DetachedBufferPoolBuffer
{
    private readonly BufferPool? pool;
    private readonly byte[] buffer;
    private readonly int length;

    internal DetachedBufferPoolBuffer(
        BufferPool? pool, byte[] buffer, int length)
    {
        this.pool = pool;
        this.buffer = buffer;
        this.length = length;
    }

    public static implicit operator BufferPoolBuffer(DetachedBufferPoolBuffer buffer) =>
        new(buffer.pool, buffer.buffer, buffer.length);
}

[DebuggerStepThrough]
internal sealed class BufferPool
{
    public BufferPoolBuffer Take(int size) =>
        new(this, System.Buffers.ArrayPool<byte>.Shared.Rent(size), size);

    internal void Release(ref byte[] buffer)
    {
        if (Interlocked.Exchange(ref buffer, null!) is { } b)
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(b);
        }
    }
}
