using System.Security.Cryptography;
using CloudInlet.Core.Transfers;
using Microsoft.Win32.SafeHandles;

namespace CloudInlet.Windows.Drives;

/// <summary>Windows supplies a forward-only PUT. Connectors require independently
/// replayable byte ranges. Keep only the current write open, with OS delete-on-close.</summary>
internal sealed class DriveUpload : ITransferSourceFile, IDisposable
{
    private readonly FileStream? _file;
    public TransferEntry Entry { get; }
    public bool HasContentBoundVersion => true;
    private DriveUpload(string path, FileStream? file, string hash)
    {
        _file = file;
        Entry = new(Guid.NewGuid().ToString("N"), path, hash, file?.Length ?? 0,
            DateTimeOffset.UtcNow, hash, file is null);
    }

    internal static DriveUpload Folder(string path) => new(path, null, Convert.ToHexString(SHA1.HashData(Array.Empty<byte>())));
    internal static async Task<DriveUpload> PrepareAsync(string path, bool folder, Stream input, long length, CancellationToken ct)
    {
        if (folder) return Folder(path);
        var file = new FileStream(Path.Combine(Path.GetTempPath(), "CloudInlet-" + Guid.NewGuid().ToString("N") + ".tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var buffer = new byte[65536];
            int count;
            while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, count);
                await file.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
            }
            await file.FlushAsync(ct).ConfigureAwait(false);
            if (length >= 0 && length != file.Length) throw new EndOfStreamException();
            return new(path, file, Convert.ToHexString(hash.GetHashAndReset()));
        }
        catch { file.Dispose(); throw; }
    }

    public Task ValidateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_file is not null && _file.Length != Entry.Size) throw new IOException("The staged write changed.");
        return Task.CompletedTask;
    }

    public Task<Stream> OpenReadAsync(long offset, long length, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (offset < 0 || length < 0 || offset > Entry.Size || length > Entry.Size - offset)
            throw new ArgumentOutOfRangeException(nameof(offset));
        return Task.FromResult<Stream>(_file is null ? Stream.Null : new Range(_file.SafeFileHandle, offset, length));
    }
    public void Dispose() => _file?.Dispose();

    private sealed class Range(SafeFileHandle handle, long start, long count) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => count;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            int n = await RandomAccess.ReadAsync(handle, buffer[..(int)Math.Min(buffer.Length, count - _position)], start + _position, ct).ConfigureAwait(false);
            _position += n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int length) =>
            ReadAsync(buffer.AsMemory(offset, length)).AsTask().GetAwaiter().GetResult();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
