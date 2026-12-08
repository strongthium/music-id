using System.Buffers.Text;

namespace Strongthium.MusicId.Dumps;

/// <summary>
/// Reads a table in PostgreSQL's <c>COPY</c> text format, as MusicBrainz exports them: a row a line, columns separated
/// by tabs, <c>\N</c> for null, and backslash escapes inside values. Rows are read straight from the stream, a row at a
/// time, without making a string of every value.
/// </summary>
public sealed class CopyReader
{
    private const int MaxColumns = 64;
    private readonly Stream stream;
    private byte[] buffer = new byte[4 << 20];
    private int start;
    private int end;
    private bool exhausted;
    private readonly int[] fieldStart = new int[MaxColumns];
    private readonly int[] fieldEnd = new int[MaxColumns];
    private byte[] scratch = new byte[4096];

    public CopyReader(Stream stream) => this.stream = stream;

    /// <summary>The number of columns in the row read.</summary>
    public int Count { get; private set; }

    /// <summary>Rows read so far, for messages.</summary>
    public long Rows { get; private set; }

    /// <summary>Reads the next row; false at the end of the table.</summary>
    public bool Read()
    {
        while (true)
        {
            var newline = buffer.AsSpan(start, end - start).IndexOf((byte)'\n');
            if (newline < 0)
            {
                if (exhausted)
                {
                    if (start == end) return false;
                    newline = end - start; // the last row, without its newline
                }
                else
                {
                    Fill();
                    continue;
                }
            }
            var lineEnd = start + newline;
            var lineStart = start;
            start = Math.Min(end, lineEnd + 1);
            if (lineEnd - lineStart == 2 && buffer[lineStart] == '\\' && buffer[lineStart + 1] == '.') return false;
            Split(lineStart, lineEnd);
            Rows++;
            return true;
        }
    }

    private void Fill()
    {
        if (start > 0)
        {
            Buffer.BlockCopy(buffer, start, buffer, 0, end - start);
            end -= start;
            start = 0;
        }
        if (end == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
        var read = stream.Read(buffer, end, buffer.Length - end);
        if (read == 0) exhausted = true;
        end += read;
    }

    private void Split(int from, int to)
    {
        var count = 0;
        var at = from;
        while (true)
        {
            if (count == MaxColumns) throw new InvalidDataException($"A row has more than {MaxColumns} columns.");
            var tab = buffer.AsSpan(at, to - at).IndexOf((byte)'\t');
            fieldStart[count] = at;
            if (tab < 0)
            {
                fieldEnd[count++] = to;
                break;
            }
            fieldEnd[count++] = at + tab;
            at += tab + 1;
        }
        Count = count;
    }

    /// <summary>A column's bytes as they are in the file, escapes and all.</summary>
    public ReadOnlySpan<byte> Raw(int column)
    {
        if ((uint)column >= (uint)Count) throw new InvalidDataException($"Row {Rows:N0} has {Count} columns, and column {column + 1} was asked for.");
        return buffer.AsSpan(fieldStart[column], fieldEnd[column] - fieldStart[column]);
    }

    public bool IsNull(int column) => Raw(column) is [(byte)'\\', (byte)'N'];

    /// <summary>A column's value, its escapes undone, as UTF-8; empty for null. The span is good until the next call to
    /// <see cref="Text"/>.</summary>
    public ReadOnlySpan<byte> Text(int column)
    {
        var raw = Raw(column);
        if (raw is [(byte)'\\', (byte)'N']) return [];
        if (raw.IndexOf((byte)'\\') < 0) return raw;
        if (scratch.Length < raw.Length) scratch = new byte[raw.Length * 2];
        var length = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c != '\\' || i + 1 == raw.Length)
            {
                scratch[length++] = c;
                continue;
            }
            c = raw[++i];
            switch (c)
            {
                case (byte)'b': scratch[length++] = 8; break;
                case (byte)'f': scratch[length++] = 12; break;
                case (byte)'n': scratch[length++] = 10; break;
                case (byte)'r': scratch[length++] = 13; break;
                case (byte)'t': scratch[length++] = 9; break;
                case (byte)'v': scratch[length++] = 11; break;
                case >= (byte)'0' and <= (byte)'7':
                {
                    var value = c - '0';
                    for (var k = 0; k < 2 && i + 1 < raw.Length && raw[i + 1] is >= (byte)'0' and <= (byte)'7'; k++) value = value * 8 + (raw[++i] - '0');
                    scratch[length++] = (byte)value;
                    break;
                }
                case (byte)'x' when i + 1 < raw.Length && IsHex(raw[i + 1]):
                {
                    var value = Hex(raw[++i]);
                    if (i + 1 < raw.Length && IsHex(raw[i + 1])) value = value * 16 + Hex(raw[++i]);
                    scratch[length++] = (byte)value;
                    break;
                }
                default: scratch[length++] = c; break;
            }
        }
        return scratch.AsSpan(0, length);
    }

    private static bool IsHex(byte c) => c is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

    private static int Hex(byte c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    /// <summary>A whole-number column; 0 for null.</summary>
    public int Int(int column)
    {
        var raw = Raw(column);
        if (raw is [(byte)'\\', (byte)'N']) return 0;
        if (!Utf8Parser.TryParse(raw, out int value, out var used) || used != raw.Length)
            throw new InvalidDataException($"Row {Rows:N0}, column {column + 1}, isn't a number: {System.Text.Encoding.UTF8.GetString(raw)}");
        return value;
    }

    /// <summary>A whole-number column that can pass 32 bits, such as a Cover Art Archive image's id; 0 for null.</summary>
    public long Long(int column)
    {
        var raw = Raw(column);
        if (raw is [(byte)'\\', (byte)'N']) return 0;
        if (!Utf8Parser.TryParse(raw, out long value, out var used) || used != raw.Length)
            throw new InvalidDataException($"Row {Rows:N0}, column {column + 1}, isn't a number: {System.Text.Encoding.UTF8.GetString(raw)}");
        return value;
    }

    /// <summary>A UUID column, as its 16 bytes in the order they're written (so they sort as the text does).</summary>
    public (ulong Hi, ulong Lo) Uuid(int column)
    {
        var raw = Raw(column);
        if (!Utf8Parser.TryParse(raw, out Guid guid, out var used, 'D') || used != raw.Length)
            throw new InvalidDataException($"Row {Rows:N0}, column {column + 1}, isn't a UUID: {System.Text.Encoding.UTF8.GetString(raw)}");
        return Mbid.Split(guid);
    }
}

/// <summary>MBIDs as two numbers, in the order of their text, so that sorting the numbers sorts the text.</summary>
public static class Mbid
{
    public static (ulong Hi, ulong Lo) Split(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes, bigEndian: true, out _);
        return (System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes), System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]));
    }

    public static Guid Join(ulong hi, ulong lo)
    {
        Span<byte> bytes = stackalloc byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes, hi);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], lo);
        return new Guid(bytes, bigEndian: true);
    }
}
