using System.Buffers;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Security.Cryptography;

namespace WingetRedirector.Core.Inspection;

public sealed record DeterministicZipInput(
    string RelativePath,
    Func<CancellationToken, Task<Stream>> OpenStreamAsync);

public static class DeterministicZipBuilder
{
    private const int ChunkSize = 65536;
    private static readonly DateTimeOffset FixedEntryTimestamp = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static async Task WriteDeterministicZipAsync(
        Stream destination,
        IEnumerable<DeterministicZipInput> inputs,
        CancellationToken cancellationToken = default)
    {
        List<DeterministicZipInput> ordered = inputs
            .Select(i => i with { RelativePath = i.RelativePath.Replace('\\', '/').TrimStart('/') })
            .OrderBy(i => i.RelativePath, StringComparer.Ordinal)
            .ToList();

        // Pipe bridges ZipArchive's synchronous header/trailer writes into fully async writes on Response.Body,
        // and its non-seekable writer stream ensures identical zip output across FileStream, MemoryStream, and HTTP.
        var pipe = new Pipe();
        using var producerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task copyTask = CopyPipeToDestinationAsync(pipe.Reader, destination, producerCts, cancellationToken);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            await using (Stream writerStream = pipe.Writer.AsStream(leaveOpen: true))
            await using (ZipArchive archive = await ZipArchive
                .CreateAsync(writerStream, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, cancellationToken: producerCts.Token)
                .ConfigureAwait(false))
            {
                foreach (DeterministicZipInput input in ordered)
                {
                    producerCts.Token.ThrowIfCancellationRequested();
                    ZipArchiveEntry entry = archive.CreateEntry(input.RelativePath, CompressionLevel.Optimal);
                    entry.LastWriteTime = FixedEntryTimestamp;

                    await using Stream entryStream = await entry.OpenAsync(producerCts.Token).ConfigureAwait(false);
                    await using Stream source = await input.OpenStreamAsync(producerCts.Token).ConfigureAwait(false);
                    await CopyInFixedChunksAsync(source, entryStream, buffer.AsMemory(0, ChunkSize), producerCts.Token)
                        .ConfigureAwait(false);
                }
            }

            await pipe.Writer.CompleteAsync().ConfigureAwait(false);
            await copyTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await pipe.Writer.CompleteAsync(ex).ConfigureAwait(false);
            try { await copyTask.ConfigureAwait(false); } catch { }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Feed DeflateStream fixed-size blocks so zlib-ng block/Huffman choices stay identical across variable HTTP reads.
    private static async Task CopyInFixedChunksAsync(
        Stream source,
        Stream destination,
        Memory<byte> chunkBuffer,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            int bytesRead = await source
                .ReadAtLeastAsync(chunkBuffer, chunkBuffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            if (bytesRead == 0)
            {
                break;
            }

            await destination.WriteAsync(chunkBuffer[..bytesRead], cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task CopyPipeToDestinationAsync(
        PipeReader reader,
        Stream destination,
        CancellationTokenSource producerCts,
        CancellationToken cancellationToken)
    {
        try
        {
            await reader.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            await reader.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await reader.CompleteAsync(ex).ConfigureAwait(false);
            await producerCts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<(string Sha256Hex, long SizeBytes)> ComputeHashAndSizeAsync(
        IEnumerable<DeterministicZipInput> inputs,
        CancellationToken cancellationToken = default)
    {
        await using var hashStream = new HashingSinkStream();
        await WriteDeterministicZipAsync(hashStream, inputs, cancellationToken).ConfigureAwait(false);
        return (hashStream.CompleteSha256Hex(), hashStream.BytesWritten);
    }

    private sealed class HashingSinkStream : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long BytesWritten { get; private set; }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position
        {
            get => BytesWritten;
            set => throw new NotSupportedException();
        }

        public string CompleteSha256Hex() => Convert.ToHexStringLower(_hash.GetHashAndReset());

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _hash.AppendData(buffer, offset, count);
            BytesWritten += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _hash.AppendData(buffer);
            BytesWritten += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
