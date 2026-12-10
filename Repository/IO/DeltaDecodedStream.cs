////////////////////////////////////////////////////////////////////////////
//
// GitReader - Lightweight Git local repository traversal library.
// Copyright (c) Kouji Matsui (@kozy_kekyo, @kekyo@mi.kekyo.net)
//
// Licensed under Apache-v2: https://opensource.org/licenses/Apache-2.0
//
////////////////////////////////////////////////////////////////////////////

using GitOrbita.Repository.Internal;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GitOrbita.Repository.IO;

internal sealed class DeltaDecodedStream : Stream
    , IValueTaskStream
{
    private abstract class State
    {
    }

    private sealed class CopyState : State
    {
        public readonly uint Size;
        public uint Position;
#if DEBUG
        public readonly uint Offset;
#endif

        public CopyState(uint offset, uint size)
        {
            this.Size = size;
#if DEBUG
            this.Offset = offset;
#endif
        }

#if DEBUG
        public override string ToString() =>
            $"Copy: Offset=0x{this.Offset:x}, Size={this.Size}";
#endif
    }

    private sealed class InsertState : State
    {
        public readonly byte Size;
        public byte Position;

        public InsertState(byte size) =>
            this.Size = size;

#if DEBUG
        public override string ToString() =>
            $"Insert: Size={Size}";
#endif
    }

    private const int preloadBufferSize = 65536;

    private MemoizedStream baseContentStream;
    private Stream deltaStream;
    private BufferPoolBuffer deltaBuffer;
    private int deltaBufferIndex;
    private int deltaBufferCount;

    private State? state;

    private DeltaDecodedStream(
        MemoizedStream baseContentStream, Stream deltaStream,
        DetachedBufferPoolBuffer preloadBuffer, int preloadIndex, int preloadCount, long decodedContentLength)
    {
        this.baseContentStream = baseContentStream;
        this.deltaStream = deltaStream;
        this.deltaBuffer = preloadBuffer;
        this.deltaBufferIndex = preloadIndex;
        this.deltaBufferCount = preloadCount;
        this.Length = decodedContentLength;
    }

    public override long Length { get; }

    public override bool CanRead =>
        true;
    public override bool CanSeek =>
        false;
    public override bool CanWrite =>
        false;

    public override void Close()
    {
        if (Interlocked.Exchange(ref this.baseContentStream, null!) is { } baseContentStream)
        {
            baseContentStream.Dispose();
        }
        if (Interlocked.Exchange(ref this.deltaStream, null!) is { } deltaStream)
        {
            deltaStream.Dispose();
        }

        this.deltaBuffer.Dispose();
        this.state = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Close();
        }
    }

    private bool Prepare()
    {
        this.deltaBufferCount = this.deltaStream.Read(
            this.deltaBuffer, 0, this.deltaBuffer.Length);
        if (this.deltaBufferCount == 0)
        {
            return false;
        }

        this.deltaBufferIndex = 0;
        return true;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = 0;

        while (count >= 1)
        {
            if (this.state == null)
            {
                if (this.deltaBufferIndex >= this.deltaBufferCount)
                {
                    if (!this.Prepare())
                    {
                        return read;
                    }
                }

                var opcode = this.deltaBuffer[this.deltaBufferIndex++];

                // Copy opcode
                if ((opcode & 0x80) != 0)
                {
                    var baseOffset = 0U;
                    var baseSize = 0U;

                    // offset1
                    if ((opcode & 0x01) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=1");
                            }
                        }
                        baseOffset |= this.deltaBuffer[this.deltaBufferIndex++];
                    }
                    // offset2
                    if ((opcode & 0x02) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=2");
                            }
                        }
                        baseOffset |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 8;
                    }
                    // offset3
                    if ((opcode & 0x04) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=3");
                            }
                        }
                        baseOffset |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 16;
                    }
                    // offset4
                    if ((opcode & 0x08) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=4");
                            }
                        }
                        baseOffset |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 24;
                    }
                    // size1
                    if ((opcode & 0x10) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=5");
                            }
                        }
                        baseSize |= this.deltaBuffer[this.deltaBufferIndex++];
                    }
                    // size2
                    if ((opcode & 0x20) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=6");
                            }
                        }
                        baseSize |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 8;
                    }
                    // size3
                    if ((opcode & 0x40) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!this.Prepare())
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=7");
                            }
                        }
                        baseSize |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 16;
                    }
                    // Adjust size when its zero
                    if (baseSize == 0)
                    {
                        baseSize = 0x10000U;
                    }

                    this.baseContentStream.Seek(
                        baseOffset, SeekOrigin.Begin);

                    this.state = new CopyState(baseOffset, baseSize);
                }
                // Insert opcode
                else
                {
                    // Size
                    var insertionSize = opcode & 0x7f;

                    this.state = new InsertState((byte)insertionSize);
                }
            }

            if (this.state is CopyState copyState)
            {
                var baseRemains =
                    copyState.Size - copyState.Position;
                Debug.Assert(baseRemains >= 1);

                var length = Math.Min(baseRemains, count);

                var r = this.baseContentStream.Read(
                    buffer, offset, (int)length);

                if (r == 0)
                {
                    return read;
                }

                offset += r;
                count -= r;
                read += r;

                copyState.Position += (uint)r;
                baseRemains -= (uint)r;

                if (baseRemains <= 0)
                {
                    this.state = null;
                }
            }
            else
            {
                var insertState = (InsertState)this.state;

                var insertionRemains =
                    insertState.Size - insertState.Position;
                Debug.Assert(insertionRemains >= 1);

                var length = Math.Min(insertionRemains, count);

                while (length >= 1)
                {
                    Debug.Assert(length < byte.MaxValue);

                    if (this.deltaBufferIndex >= this.deltaBufferCount)
                    {
                        if (!this.Prepare())
                        {
                            throw new InvalidDataException(
                                "Broken deltified stream: Step=8");
                        }
                    }

                    var l = Math.Min(
                        length, this.deltaBufferCount - this.deltaBufferIndex);

                    Array.Copy(
                        this.deltaBuffer, this.deltaBufferIndex,
                        buffer, offset, l);

                    offset += l;
                    count -= l;
                    read += l;
                    this.deltaBufferIndex += l;

                    insertState.Position += (byte)l;
                    length -= l;
                    insertionRemains -= l;
                }

                if (insertionRemains <= 0)
                {
                    this.state = null;
                }
            }
        }

        return read;
    }

    private async ValueTask<bool> PrepareAsync(CancellationToken ct)
    {
        this.deltaBufferCount = this.deltaStream is IValueTaskStream vts ?
            await vts.ReadValueTaskAsync(
                this.deltaBuffer, 0, this.deltaBuffer.Length, ct) :
            await this.deltaStream.ReadAsync(
                this.deltaBuffer, 0, this.deltaBuffer.Length, ct);

        if (this.deltaBufferCount == 0)
        {
            return false;
        }

        this.deltaBufferIndex = 0;
        return true;
    }

    public async ValueTask<int> ReadValueTaskAsync(
        byte[] buffer, int offset, int count, CancellationToken ct)
    {
        var read = 0;

        while (count >= 1)
        {
            if (this.state == null)
            {
                if (this.deltaBufferIndex >= this.deltaBufferCount)
                {
                    if (!await this.PrepareAsync(ct))
                    {
                        return read;
                    }
                }

                var opcode = this.deltaBuffer[this.deltaBufferIndex++];

                // Copy opcode
                if ((opcode & 0x80) != 0)
                {
                    var baseOffset = 0U;
                    var baseSize = 0U;

                    // offset1
                    if ((opcode & 0x01) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=1");
                            }
                        }
                        baseOffset |= this.deltaBuffer[this.deltaBufferIndex++];
                    }
                    // offset2
                    if ((opcode & 0x02) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=2");
                            }
                        }
                        baseOffset |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 8;
                    }
                    // offset3
                    if ((opcode & 0x04) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=3");
                            }
                        }
                        baseOffset |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 16;
                    }
                    // offset4
                    if ((opcode & 0x08) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=4");
                            }
                        }
                        baseOffset |= (uint)deltaBuffer[deltaBufferIndex++] << 24;
                    }
                    // size1
                    if ((opcode & 0x10) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=5");
                            }
                        }
                        baseSize |= this.deltaBuffer[this.deltaBufferIndex++];
                    }
                    // size2
                    if ((opcode & 0x20) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=6");
                            }
                        }
                        baseSize |= (uint)deltaBuffer[this.deltaBufferIndex++] << 8;
                    }
                    // size3
                    if ((opcode & 0x40) != 0)
                    {
                        if (this.deltaBufferIndex >= this.deltaBufferCount)
                        {
                            if (!await this.PrepareAsync(ct))
                            {
                                throw new InvalidDataException(
                                    "Broken deltified stream: Step=7");
                            }
                        }
                        baseSize |= (uint)this.deltaBuffer[this.deltaBufferIndex++] << 16;
                    }
                    // Adjust size when its zero
                    if (baseSize == 0)
                    {
                        baseSize = 0x10000U;
                    }

                    await this.baseContentStream.SeekValueTaskAsync(
                        baseOffset, SeekOrigin.Begin, ct);

                    this.state = new CopyState(baseOffset, baseSize);
                }
                // Insert opcode
                else
                {
                    // Size
                    var insertionSize = opcode & 0x7f;

                    this.state = new InsertState((byte)insertionSize);
                }
            }

            if (this.state is CopyState copyState)
            {
                var baseRemains =
                    copyState.Size - copyState.Position;
                Debug.Assert(baseRemains >= 1);

                var length = Math.Min(baseRemains, count);

                Debug.Assert(length <= uint.MaxValue);

                var r = await this.baseContentStream.ReadValueTaskAsync(
                    buffer, offset, (int)length, ct);
                if (r == 0)
                {
                    return read;
                }

                offset += r;
                count -= r;
                read += r;

                copyState.Position += (uint)r;
                baseRemains -= (uint)r;

                if (baseRemains <= 0)
                {
                    this.state = null;
                }
            }
            else
            {
                var insertState = (InsertState)this.state;

                var insertionRemains =
                    insertState.Size - insertState.Position;
                Debug.Assert(insertionRemains >= 1);

                var length = Math.Min(insertionRemains, count);

                while (length >= 1)
                {
                    Debug.Assert(length <= byte.MaxValue);

                    if (this.deltaBufferIndex >= this.deltaBufferCount)
                    {
                        if (!await this.PrepareAsync(ct))
                        {
                            throw new InvalidDataException(
                                "Broken deltified stream: Step=8");
                        }
                    }

                    var l = Math.Min(
                        length, this.deltaBufferCount - this.deltaBufferIndex);

                    Array.Copy(
                        this.deltaBuffer, this.deltaBufferIndex,
                        buffer, offset, l);

                    offset += l;
                    count -= l;
                    read += l;
                    this.deltaBufferIndex += l;

                    insertState.Position += (byte)l;
                    length -= l;
                    insertionRemains -= l;
                }

                if (insertionRemains <= 0)
                {
                    this.state = null;
                }
            }
        }

        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer, int offset, int count, CancellationToken ct) =>
        this.ReadValueTaskAsync(buffer, offset, count, ct).AsTask();

    public override long Position
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotImplementedException();

    public ValueTask<long> SeekValueTaskAsync(
        long offset, SeekOrigin origin, CancellationToken ct) =>
        throw new NotImplementedException();

    public override void SetLength(long value) =>
        throw new NotImplementedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotImplementedException();

    public override void Flush() =>
        throw new NotImplementedException();

    public static async ValueTask<DeltaDecodedStream> CreateAsync(
        Stream baseContentStream, Stream deltaStream,
        BufferPool pool, IFileSystem fileSystem,
        CancellationToken ct)
    {
        void Throw(int step) =>
            throw new InvalidDataException(
                $"Could not parse the object. Step={step}");

        var preloadIndex = 0;
        using var preloadBuffer = pool.Take(preloadBufferSize);

        var read = await deltaStream.ReadAsync(preloadBuffer, 0, preloadBuffer.Length, ct);
        if (read == 0)
        {
            Throw(1);
        }

        if (!ContentReader.TryGetVariableSize(
            preloadBuffer, read, ref preloadIndex, out var baseLength, 7))
        {
            Throw(2);
        }
        if (baseLength > long.MaxValue)
        {
            Throw(3);
        }

        if (!ContentReader.TryGetVariableSize(
            preloadBuffer, read, ref preloadIndex, out var decodedContentLength, 7))
        {
            Throw(3);
        }
        if (decodedContentLength > long.MaxValue)
        {
            Throw(3);
        }

        return new(
            await MemoizedStream.CreateAsync(baseContentStream, (long)baseLength, pool, fileSystem, ct),
            deltaStream,
            preloadBuffer.Detach(), preloadIndex, read, (long)decodedContentLength);
    }
}
