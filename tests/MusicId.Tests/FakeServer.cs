using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Strongthium.MusicId.Fetch;

namespace Strongthium.MusicId.Tests;

/// <summary>
/// A made-up MusicBrainz and AcoustID, answering in place of the network. It serves files by URL, honours
/// <c>Range: bytes=N-</c> with 206, answers HEAD with the size, and can be told to misbehave: cut a file's download
/// short a number of times, ignore Range, or send damaged bytes a number of times.
/// </summary>
internal sealed class FakeServer : HttpMessageHandler
{
    public static readonly Uri MusicBrainz = new("https://mb.example/fullexport/");
    public static readonly Uri AcoustId = new("https://acoustid.example/");

    public ConcurrentDictionary<string, byte[]> Files { get; } = new();
    public ConcurrentDictionary<string, int> CutShort { get; } = new();
    public ConcurrentDictionary<string, int> Damage { get; } = new();
    public bool IgnoreRange { get; set; }
    public ConcurrentQueue<(string Method, string Url, long? From)> Requests { get; } = new();

    public HttpClient Client() => new(this, disposeHandler: false);

    public void Text(Uri folder, string name, string text) => Files[new Uri(folder, name).AbsoluteUri] = Encoding.UTF8.GetBytes(text);

    /// <summary>A MusicBrainz export with these files (name without .tar.bz2 → contents), in LATEST and SHA256SUMS.</summary>
    public void Export(string name, IReadOnlyDictionary<string, byte[]> files, string? wrongSumFor = null)
    {
        Text(MusicBrainz, "LATEST", name + "\n");
        var folder = new Uri(MusicBrainz, name + "/");
        var sums = new StringBuilder();
        foreach (var (part, bytes) in files)
        {
            Files[new Uri(folder, part + ".tar.bz2").AbsoluteUri] = bytes;
            var sha = Convert.ToHexStringLower(SHA256.HashData(part == wrongSumFor ? [.. bytes, 1] : bytes));
            sums.Append($"{sha} *{part}.tar.bz2\n");
        }
        Text(folder, "SHA256SUMS", sums.ToString());
    }

    /// <summary>An AcoustID month: each file (day-table) gets made-up gzipped lines, and index.json lists them.</summary>
    public void Month(int year, int month, IEnumerable<(DateOnly Day, string Table, int Lines)> files)
    {
        var folder = new Uri(AcoustId, $"{year:D4}/{year:D4}-{month:D2}/");
        var index = new List<string>();
        foreach (var (day, table, lines) in files)
        {
            var name = $"{day:yyyy-MM-dd}-{table}-update.jsonl.gz";
            var bytes = Gzip(Enumerable.Range(0, lines).Select(line => $"{{\"id\":{line},\"table\":\"{table}\",\"day\":\"{day:yyyy-MM-dd}\"}}"));
            Files[new Uri(folder, name).AbsoluteUri] = bytes;
            index.Add($"{{\"name\":\"{name}\",\"size\":{bytes.Length}}}");
        }
        Text(folder, "index.json", "[" + string.Join(",", index) + "]");
    }

    public static byte[] Gzip(IEnumerable<string> lines)
    {
        var memory = new MemoryStream();
        using (var gzip = new GZipStream(memory, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new StreamWriter(gzip, new UTF8Encoding(false)))
            foreach (var line in lines) writer.Write(line + "\n");
        return memory.ToArray();
    }

    /// <summary>Random bytes, like a compressed file.</summary>
    public static byte[] Noise(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public int Gets(string url) => Requests.Count(request => request.Method == "GET" && request.Url == url);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        var url = request.RequestUri!.AbsoluteUri;
        var from = request.Headers.Range?.Ranges.FirstOrDefault()?.From;
        Requests.Enqueue((request.Method.Method, url, from));
        if (!Files.TryGetValue(url, out var bytes)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

        if (request.Method == HttpMethod.Head)
        {
            var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            head.Content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(head);
        }

        if (Damage.TryGetValue(url, out var damaged) && damaged > 0)
        {
            Damage[url] = damaged - 1;
            bytes = (byte[])bytes.Clone();
            bytes[bytes.Length / 2] ^= 0x5A;
        }

        var start = from is { } offset && !IgnoreRange ? offset : 0;
        if (start > bytes.Length) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        var body = bytes.AsMemory((int)start).ToArray();
        Stream stream = new MemoryStream(body);
        if (CutShort.TryGetValue(url, out var cuts) && cuts > 0)
        {
            CutShort[url] = cuts - 1;
            stream = new BreakingStream(body, body.Length / 2);
        }

        var response = new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentLength = body.Length;
        if (start > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, bytes.Length - 1, bytes.Length);
        return Task.FromResult(response);
    }

    /// <summary>Sends part of the body, then fails as a dropped connection does.</summary>
    private sealed class BreakingStream(byte[] body, int breakAt) : Stream
    {
        private int position;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position >= breakAt) throw new IOException("The connection was reset (made up).");
            var read = Math.Min(Math.Min(count, breakAt - position), 4096);
            Array.Copy(body, position, buffer, offset, read);
            position += read;
            return read;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => body.Length;
        public override long Position { get => position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>A clock that says what it's told.</summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>A folder for one test's downloads, beside the tests' build (never the system's temporary folder), removed
/// afterwards.</summary>
internal sealed class WorkFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(AppContext.BaseDirectory, "work", Guid.NewGuid().ToString("N"));

    public WorkFolder() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
