using System.Runtime.CompilerServices;
using System.Text;
using ILD.Core.Services.RunHosts;

namespace ILD.Core.Services.Implementations.Adapters;

/// <summary>
/// Reads a session file of any length through the run host, one range of at most a piece at a time, so it is never held
/// whole and never asks for more than the host's read limit. A piece that comes back short throws.
/// </summary>
internal static class SessionFileReader
{
    /// <summary>
    /// The lines of the file between <paramref name="from"/> and <paramref name="to"/> (its end by default), last first;
    /// none when there is no file. Stop enumerating to stop reading.
    /// </summary>
    public static async IAsyncEnumerable<string> ReadLinesFromEndAsync(
        IRunFiles files, string path, int pieceBytes, [EnumeratorCancellation] CancellationToken ct = default,
        long from = 0, long? to = null)
    {
        if ((to ?? await files.GetFileLengthAsync(path, ct)) is not { } position) yield break;

        // The parts of the line being put together, its end first.
        var parts = new List<byte[]>();
        while (position > from)
        {
            var piece = new byte[Math.Min(pieceBytes, position - from)];
            position -= piece.Length;
            await ReadPieceAsync(files, path, position, piece, ct);

            var end = piece.Length;
            while (piece.AsSpan(0, end).LastIndexOf((byte)'\n') is var newline and >= 0)
            {
                parts.Add(piece[(newline + 1)..end]);
                yield return Decode(parts);
                parts.Clear();
                end = newline;
            }
            parts.Add(piece[..end]);
        }

        yield return Decode(parts).TrimStart('\uFEFF');
    }

    /// <summary>Where the last whole line between <paramref name="from"/> and <paramref name="to"/> ends; <paramref name="from"/> when none does.</summary>
    public static async Task<long> WholeLinesEndAsync(
        IRunFiles files, string path, long from, long to, int pieceBytes, CancellationToken ct = default)
    {
        var position = to;
        while (position > from)
        {
            var piece = new byte[Math.Min(pieceBytes, position - from)];
            position -= piece.Length;
            await ReadPieceAsync(files, path, position, piece, ct);
            if (piece.AsSpan().LastIndexOf((byte)'\n') is var newline and >= 0)
                return position + newline + 1;
        }
        return from;
    }

    /// <summary>Whether the file holds any of <paramref name="needles"/>; false when there is no file.</summary>
    public static async Task<bool> ContainsAsync(
        IRunFiles files, string path, IReadOnlyList<byte[]> needles, int pieceBytes, CancellationToken ct = default)
    {
        if (await files.GetFileLengthAsync(path, ct) is not { } length) return false;

        // The end of each piece is searched again with the next, so one across the two is found.
        var overlap = needles.Max(needle => needle.Length) - 1;
        var buffer = new byte[overlap + pieceBytes];
        var kept = 0;
        for (long position = 0; position < length; position += pieceBytes)
        {
            var read = (int)Math.Min(pieceBytes, length - position);
            await ReadPieceAsync(files, path, position, buffer.AsMemory(kept, read), ct);
            var held = kept + read;
            if (needles.Any(needle => buffer.AsSpan(0, held).IndexOf(needle) >= 0)) return true;
            kept = Math.Min(overlap, held);
            buffer.AsSpan(held - kept, kept).CopyTo(buffer);
        }
        return false;
    }

    /// <summary>The <paramref name="count"/> bytes of the file from <paramref name="offset"/> as one stream, read a piece at a time.</summary>
    public static Stream OpenRange(IRunFiles files, string path, long offset, long count, int pieceBytes)
        => new RangeStream(files, path, offset, count, pieceBytes);

    private static Task ReadPieceAsync(IRunFiles files, string path, long offset, Memory<byte> piece, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return files.ReadFileRangeAsync(path, offset, piece.Length, range => range.ReadExactlyAsync(piece, ct).AsTask(), ct);
    }

    // Only whole lines are decoded, so a character cut by two pieces is read as one.
    private static string Decode(List<byte[]> parts)
    {
        var line = new byte[parts.Sum(part => part.Length)];
        var at = line.Length;
        foreach (var part in parts)
        {
            at -= part.Length;
            part.CopyTo(line, at);
        }
        return Encoding.UTF8.GetString(line);
    }

    private sealed class RangeStream(IRunFiles files, string path, long offset, long count, int pieceBytes) : Stream
    {
        private readonly byte[] _piece = new byte[Math.Min(pieceBytes, count)];
        private long _next = offset;
        private long _left = count;
        private ReadOnlyMemory<byte> _unread;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_unread.IsEmpty && _left > 0)
            {
                var piece = _piece.AsMemory(0, (int)Math.Min(_piece.Length, _left));
                await ReadPieceAsync(files, path, _next, piece, cancellationToken);
                _next += piece.Length;
                _left -= piece.Length;
                _unread = piece;
            }

            var taken = Math.Min(buffer.Length, _unread.Length);
            _unread[..taken].CopyTo(buffer);
            _unread = _unread[taken..];
            return taken;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
