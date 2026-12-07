using System.Text;
using Strongthium.MusicId.Dumps;

namespace Strongthium.MusicId.Tests;

/// <summary>Reading the dumps: bzip2, decoded in parallel, and PostgreSQL's COPY text.</summary>
public sealed class DumpTests
{
    private static byte[] Decode(string file, int threads = 0, long[]? extraCuts = null, int chunk = 1 << 16)
    {
        using var stream = new Bzip2Stream(File.OpenRead(Path.Combine(FakeDump.Data, file)), threads, leaveOpen: false, extraCuts ?? []);
        return ReadAll(stream, chunk);
    }

    private static byte[] ReadAll(Stream stream, int chunk = 1 << 16)
    {
        var output = new MemoryStream();
        var buffer = new byte[chunk];
        int read;
        while ((read = stream.Read(buffer)) > 0) output.Write(buffer, 0, read);
        return output.ToArray();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(0)]
    public void Decodes_a_file_of_many_blocks(int threads) =>
        Assert.Equal(FakeDump.Numbers(0, 40000), Decode("numbers-blocks.bz2", threads));

    [Fact]
    public void Decodes_streams_one_after_another_as_pbzip2_writes_them() =>
        Assert.Equal(FakeDump.Numbers(0, 2000), Decode("numbers-two-streams.bz2"));

    [Fact]
    public void Decodes_when_read_a_few_bytes_at_a_time() =>
        Assert.Equal(FakeDump.Numbers(0, 2000), Decode("numbers-two-streams.bz2", chunk: 7));

    [Fact]
    public void Gets_past_a_magic_number_that_turned_up_by_chance()
    {
        // As if the block magic number were found inside blocks' compressed bits: each block cut there doesn't decode to
        // its end, and is joined to the next piece.
        long[] cuts = [8 * 20_000 + 3, 8 * 20_001 + 5, 8 * 120_000 + 1, 8 * 251_000 + 6];
        Assert.Equal(FakeDump.Numbers(0, 40000), Decode("numbers-blocks.bz2", 4, cuts));
    }

    [Fact]
    public async Task Reads_asynchronously_too()
    {
        await using var stream = new Bzip2Stream(File.OpenRead(Path.Combine(FakeDump.Data, "numbers-two-streams.bz2")));
        var output = new MemoryStream();
        await stream.CopyToAsync(output, TestContext.Current.CancellationToken);
        Assert.Equal(FakeDump.Numbers(0, 2000), output.ToArray());
    }

    [Fact]
    public void Says_a_damaged_file_is_damaged()
    {
        var bytes = File.ReadAllBytes(Path.Combine(FakeDump.Data, "numbers-blocks.bz2"));
        bytes[bytes.Length / 2] ^= 0x10;
        using var stream = new Bzip2Stream(new MemoryStream(bytes));
        Assert.Contains("damaged", Assert.Throws<InvalidDataException>(() => ReadAll(stream)).Message);
    }

    [Fact]
    public void Says_a_file_cut_short_is_damaged()
    {
        var bytes = File.ReadAllBytes(Path.Combine(FakeDump.Data, "numbers-blocks.bz2"));
        using var stream = new Bzip2Stream(new MemoryStream(bytes, 0, bytes.Length - 1000));
        Assert.Contains("damaged", Assert.Throws<InvalidDataException>(() => ReadAll(stream)).Message);
    }

    [Fact]
    public void Says_a_file_that_isnt_bzip2_isnt()
    {
        using var stream = new Bzip2Stream(new MemoryStream("not bzip2 at all"u8.ToArray()));
        Assert.Contains("isn't a bzip2 file", Assert.Throws<InvalidDataException>(() => ReadAll(stream)).Message);
    }

    [Fact]
    public void Reads_COPY_rows_with_nulls_and_escapes()
    {
        var text = "1\tplain\t\\N\t2\n2\ttab\\there\\\\ and \\nnewline\t\\101\\x42\t-7\n\\.\nnot read\n";
        var reader = new CopyReader(new MemoryStream(Encoding.UTF8.GetBytes(text)));

        Assert.True(reader.Read());
        Assert.Equal(4, reader.Count);
        Assert.Equal(1, reader.Int(0));
        Assert.Equal("plain", Encoding.UTF8.GetString(reader.Text(1)));
        Assert.True(reader.IsNull(2));
        Assert.True(reader.Text(2).IsEmpty);
        Assert.Equal(0, reader.Int(2));

        Assert.True(reader.Read());
        Assert.Equal("tab\there\\ and \nnewline", Encoding.UTF8.GetString(reader.Text(1)));
        Assert.Equal("AB", Encoding.UTF8.GetString(reader.Text(2)));
        Assert.Equal(-7, reader.Int(3));

        Assert.False(reader.Read());
    }

    [Fact]
    public void Reads_a_last_row_without_its_newline_and_rows_longer_than_its_buffer()
    {
        var long1 = new string('x', 5 << 20);
        var reader = new CopyReader(new MemoryStream(Encoding.UTF8.GetBytes($"1\t{long1}\n2\tend")));
        Assert.True(reader.Read());
        Assert.Equal(long1.Length, reader.Text(1).Length);
        Assert.True(reader.Read());
        Assert.Equal("end", Encoding.UTF8.GetString(reader.Text(1)));
        Assert.False(reader.Read());
    }

    [Fact]
    public void Reads_UUIDs_in_the_order_of_their_text()
    {
        var reader = new CopyReader(new MemoryStream("11111111-0000-4000-8000-000000005000\t11111111-0000-4000-8000-000000005001\tnope\n"u8.ToArray()));
        Assert.True(reader.Read());
        var a = reader.Uuid(0);
        var b = reader.Uuid(1);
        Assert.True(a.Hi == b.Hi && a.Lo < b.Lo);
        Assert.Equal(Guid.Parse("11111111-0000-4000-8000-000000005000"), Mbid.Join(a.Hi, a.Lo));
        Assert.Throws<InvalidDataException>(() => reader.Uuid(2));
        Assert.Throws<InvalidDataException>(() => reader.Int(2));
        Assert.Throws<InvalidDataException>(() => reader.Raw(3));
    }
}
