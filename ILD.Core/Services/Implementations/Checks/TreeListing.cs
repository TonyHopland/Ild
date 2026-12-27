using System.Security.Cryptography;
using System.Text;

namespace ILD.Core.Services.Implementations.Checks;

/// <summary>
/// Takes the tree script's output as it arrives: the tree, then each list of entries ended by a line holding only a dot,
/// which no entry is. Each list is hashed as it passes, so the lists together may be longer than the output ILD keeps.
/// </summary>
internal sealed class TreeListing : Stream
{
    private readonly IncrementalHash _list = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private readonly MemoryStream _line = new();
    private readonly List<string> _hashes = [];

    /// <summary>Null until its line arrived.</summary>
    public string? Tree { get; private set; }

    /// <summary>The SHA-256 of each list that arrived whole, in order.</summary>
    public IReadOnlyList<string> Hashes => _hashes;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        int end;
        while ((end = buffer.IndexOf((byte)'\n')) >= 0)
        {
            _line.Write(buffer[..end]);
            Take(Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length));
            _line.SetLength(0);
            buffer = buffer[(end + 1)..];
        }
        _line.Write(buffer);
    }

    private void Take(string line)
    {
        if (Tree is null)
            Tree = line.Trim();
        else if (line == ".")
            _hashes.Add(Convert.ToHexStringLower(_list.GetHashAndReset()));
        else
            // Of the text rather than the bytes: stored results are under hashes of the output as ILD decodes it.
            _list.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _list.Dispose();
            _line.Dispose();
        }
        base.Dispose(disposing);
    }

    public override void Flush() { }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
