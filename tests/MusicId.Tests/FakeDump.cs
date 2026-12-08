using System.Formats.Tar;
using System.Text;
using Strongthium.MusicId.MusicBrainz;

namespace Strongthium.MusicId.Tests;

/// <summary>
/// The made-up MusicBrainz export in Data/dump: one COPY text file a table, as the real export has them, made into a
/// tar here, in the real order. Data/dump-core.tar.bz2, dump-derived.tar.bz2 and dump-covers.tar.bz2 are the same
/// files, tarred by GNU tar and compressed by bzip2, for the whole way from the downloaded file. In the cover-art index,
/// First Album has a front cover and a back; Best Of Ada Band only a back; Live Bootleg none, though First Album, of
/// its release group, has one.
/// </summary>
internal static class FakeDump
{
    public const string Export = "20261205-002220";

    public static string Data => Path.Combine(AppContext.BaseDirectory, "Data");

    /// <summary>A part of the export (core or derived) as a tar. <paramref name="change"/> can change a file's text, or
    /// leave the file out by giving null.</summary>
    public static MemoryStream Tar(string part, Func<string, string, string?>? change = null)
    {
        var folder = Path.Combine(Data, "dump", part);
        var names = new[] { "TIMESTAMP", "SCHEMA_SEQUENCE" }
            .Concat(Directory.GetFiles(Path.Combine(folder, "mbdump")).Select(file => "mbdump/" + Path.GetFileName(file)).Order(StringComparer.Ordinal));
        var stream = new MemoryStream();
        using (var tar = new TarWriter(stream, TarEntryFormat.Gnu, leaveOpen: true))
        {
            foreach (var name in names)
            {
                var text = File.ReadAllText(Path.Combine(folder, name)).ReplaceLineEndings("\n");
                if (change is not null && change(name, text) is var changed)
                {
                    if (changed is null) continue;
                    text = changed;
                }
                tar.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
            }
        }
        stream.Position = 0;
        return stream;
    }

    /// <summary>Builds the export into a folder, and opens it. <paramref name="change"/> can change the core part's files,
    /// as for <see cref="Tar"/>.</summary>
    public static MusicBrainzStore Build(string folder, bool genres = true, Func<string, string, string?>? change = null, bool covers = true)
    {
        var builder = new MusicBrainzBuilder();
        builder.ReadCore(Tar("core", change));
        if (genres) builder.ReadDerived(Tar("derived"));
        if (covers) builder.ReadCovers(Tar("covers"));
        builder.Write(Export, folder);
        return new MusicBrainzStore(folder);
    }

    /// <summary>The numbers the bzip2 files hold: line i is "i (i*i mod 9973) (i*7919 mod 104729)".</summary>
    public static byte[] Numbers(int from, int to)
    {
        var text = new StringBuilder();
        for (long i = from; i < to; i++) text.Append(i).Append(' ').Append(i * i % 9973).Append(' ').Append(i * 7919 % 104729).Append('\n');
        return Encoding.ASCII.GetBytes(text.ToString());
    }
}
