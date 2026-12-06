namespace Strongthium.MusicId.Fetch;

/// <summary>
/// The CRC-32 that gzip records (IEEE 802.3, reflected, polynomial 0xEDB88320), eight bytes at a time. .NET has one
/// only in a separate package (System.IO.Hashing), and this is the one place it's needed.
/// </summary>
public sealed class Crc32
{
    private static readonly uint[] Table = Build();
    private uint state = 0xFFFFFFFF;

    public uint Value => ~state;

    public void Append(ReadOnlySpan<byte> data)
    {
        var crc = state;
        var table = Table;
        while (data.Length >= 8)
        {
            var low = crc ^ (uint)(data[0] | data[1] << 8 | data[2] << 16 | data[3] << 24);
            uint high = (uint)(data[4] | data[5] << 8 | data[6] << 16 | data[7] << 24);
            crc = table[7 * 256 + (low & 0xFF)] ^ table[6 * 256 + ((low >> 8) & 0xFF)]
                ^ table[5 * 256 + ((low >> 16) & 0xFF)] ^ table[4 * 256 + (low >> 24)]
                ^ table[3 * 256 + (high & 0xFF)] ^ table[2 * 256 + ((high >> 8) & 0xFF)]
                ^ table[1 * 256 + ((high >> 16) & 0xFF)] ^ table[high >> 24];
            data = data[8..];
        }
        foreach (var value in data) crc = table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        state = crc;
    }

    public static uint Of(ReadOnlySpan<byte> data)
    {
        var crc = new Crc32();
        crc.Append(data);
        return crc.Value;
    }

    private static uint[] Build()
    {
        var table = new uint[8 * 256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        for (var n = 0; n < 256; n++)
            for (var slice = 1; slice < 8; slice++)
                table[slice * 256 + n] = (table[(slice - 1) * 256 + n] >> 8) ^ table[table[(slice - 1) * 256 + n] & 0xFF];
        return table;
    }
}
