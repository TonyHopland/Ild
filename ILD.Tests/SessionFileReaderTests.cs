using System.Text;
using ILD.Core.Services.Implementations.Adapters;
using ILD.Tests.Fakes;

namespace ILD.Tests;

/// <summary>Session files are read a piece at a time, so their size does not matter.</summary>
public sealed class SessionFileReaderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ild-session-reader-").FullName;
    private readonly RangeLimitedRunHost _host = RangeLimitedRunHost.Over(64);

    private string FilePath => Path.Combine(_dir, "session.jsonl");

    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("first\nsecond é€𝄞\n\nlast\n")]
    [InlineData("\uFEFFfirst é\r\nsecond\r\ncut off {\"a\":")]
    [InlineData("one line without an end, with 𝄞 in it")]
    [InlineData("\n")]
    [InlineData("")]
    public async Task Lines_come_back_last_first_whole_at_every_piece_size(string content)
    {
        await File.WriteAllBytesAsync(FilePath, Encoding.UTF8.GetBytes(content), TestContext.Current.CancellationToken);
        var expected = content.TrimStart('\uFEFF').Split('\n').Reverse().ToArray();
        if (content.Length == 0) expected = [""];

        for (var piece = 1; piece <= Encoding.UTF8.GetByteCount(content) + 1; piece++)
            Assert.Equal(expected, await LinesAsync(piece));
    }

    [Fact]
    public async Task A_line_longer_than_many_pieces_comes_back_whole_without_a_range_over_the_limit()
    {
        var line = new string('é', 500);
        await File.WriteAllTextAsync(FilePath, $"before\n{line}\nafter\n", TestContext.Current.CancellationToken);

        Assert.Equal(["", "after", line, "before"], await LinesAsync(64));
        Assert.All(_host.Ranges, range => Assert.InRange(range.Count, 1, 64));
    }

    [Fact]
    public async Task Reading_stops_when_the_lines_are_no_longer_asked_for()
    {
        await File.WriteAllTextAsync(FilePath, string.Concat(Enumerable.Repeat("line\n", 1000)), TestContext.Current.CancellationToken);

        await foreach (var line in SessionFileReader.ReadLinesFromEndAsync(_host.Host, FilePath, 64, TestContext.Current.CancellationToken))
            if (line.Length > 0) break;

        Assert.Single(_host.Ranges);
    }

    [Fact]
    public async Task A_missing_file_has_no_lines()
        => Assert.Empty(await LinesAsync(64));

    [Fact]
    public async Task A_range_is_streamed_a_piece_at_a_time()
    {
        var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("é line\n", 100)));
        await File.WriteAllBytesAsync(FilePath, content, TestContext.Current.CancellationToken);
        await using var range = SessionFileReader.OpenRange(_host.Host, FilePath, 3, content.Length - 3, 64);
        using var read = new MemoryStream();

        await range.CopyToAsync(read, TestContext.Current.CancellationToken);

        Assert.Equal(content[3..], read.ToArray());
    }

    [Fact]
    public async Task A_piece_that_comes_back_short_fails_the_read()
    {
        await File.WriteAllTextAsync(FilePath, "a line\nanother line\n", TestContext.Current.CancellationToken);
        _host.ShortRanges = true;

        await Assert.ThrowsAnyAsync<IOException>(() => LinesAsync(8));
        await using var range = SessionFileReader.OpenRange(_host.Host, FilePath, 0, 20, 8);
        await Assert.ThrowsAnyAsync<IOException>(() => range.CopyToAsync(Stream.Null, TestContext.Current.CancellationToken));
    }

    private async Task<List<string>> LinesAsync(int pieceBytes)
    {
        var lines = new List<string>();
        await foreach (var line in SessionFileReader.ReadLinesFromEndAsync(_host.Host, FilePath, pieceBytes, TestContext.Current.CancellationToken))
            lines.Add(line);
        return lines;
    }
}
