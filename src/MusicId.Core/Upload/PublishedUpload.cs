using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;
using Strongthium.MusicId.AcoustId;

namespace Strongthium.MusicId.Upload;

/// <summary>What an upload did: files sent, files already there, bytes sent, and files of an older set deleted.</summary>
public sealed record UploadResult(int Uploaded, int Skipped, long Bytes, int Deleted = 0);

/// <summary>
/// Sends a published set (<see cref="AcoustIdPublisher"/>) to an S3-compatible bucket, for copies of music-id to take
/// it from with <c>--acoustid-from</c>:
/// <list type="bullet">
/// <item>every file the manifest names, below <c>acoustid/</c>, then <c>NOTICE.txt</c>, then the manifest last, so
/// the manifest never names a file that isn't there yet;</item>
/// <item>each one readable by anyone (<c>public-read</c>), since OVHcloud has no bucket policies: a file is public
/// only by its own ACL;</item>
/// <item>a file already there with the same size and SHA-256 (kept in <c>x-amz-meta-sha256</c>) isn't sent again,
/// so an upload that stopped partway sends only what's left;</item>
/// <item>files over <see cref="DefaultPartSize"/> (64 MB) in parts, a few at a time, each tried again when the connection fails;
/// an upload that fails is called off, so no half-sent parts are left to be paid for;</item>
/// <item>then, once every file is read back as anyone reads it, without the keys, every other file below
/// <c>acoustid/</c> deleted: a newer base replaces the older one.</item>
/// </list>
/// </summary>
public sealed class PublishedUpload(UploadTarget target, HttpClient http, Func<DateTime>? clock = null, int partSize = PublishedUpload.DefaultPartSize)
{
    public const int DefaultPartSize = 64 << 20;
    public const int PartsAtOnce = 4;
    public const int Tries = 5;
    public const string Sha256Header = "x-amz-meta-sha256";
    static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(15);

    readonly Uri address = target.Address;
    readonly string region = target.SigningRegion!;
    readonly Func<DateTime> now = clock ?? (() => DateTime.UtcNow);

    /// <summary>A file to send: its key below the bucket's address, where it is here, its size and SHA-256.</summary>
    public sealed record Item(string Key, string Path, long Bytes, string Sha256, string ContentType);

    /// <summary>What's sent from <paramref name="folder"/>, the folder <c>music-id publish</c> wrote: in order, the
    /// manifest last.</summary>
    public static List<Item> Items(string folder)
    {
        var root = System.IO.Path.Combine(folder, "acoustid");
        var manifestPath = System.IO.Path.Combine(root, PublishManifest.FileName);
        if (!File.Exists(manifestPath)) throw new InvalidDataException($"There's no published set in {folder}: music-id publish writes one.");
        var manifest = JsonSerializer.Deserialize<PublishManifest>(File.ReadAllText(manifestPath), AcoustIdReplay.Json.Options)
            ?? throw new InvalidDataException("The published set's manifest is empty.");
        var items = new List<Item>();
        void Add(string relative, long bytes, string sha, string type) =>
            items.Add(new Item("acoustid/" + relative, System.IO.Path.Combine(root, relative.Replace('/', System.IO.Path.DirectorySeparatorChar)), bytes, sha, type));
        if (manifest.Base is { } @base)
            foreach (var file in @base.Files) Add(AcoustIdPublisher.StoredPath(@base, file), file.Bytes, file.Sha256, "application/octet-stream");
        foreach (var day in manifest.Days) Add(day.File.Path, day.File.Bytes, day.File.Sha256, "application/octet-stream");
        foreach (var (name, type) in new[] { ("NOTICE.txt", "text/plain; charset=utf-8"), (PublishManifest.FileName, "application/json") })
        {
            var path = System.IO.Path.Combine(root, name);
            if (File.Exists(path)) Add(name, new FileInfo(path).Length, FileSha256(path), type);
        }
        return items;
    }

    /// <summary>Sends what's new in <paramref name="folder"/>.</summary>
    public async Task<UploadResult> RunAsync(string folder, Action<string>? progress, CancellationToken cancel)
    {
        var items = Items(folder);
        foreach (var item in items)
            if (!File.Exists(item.Path) || new FileInfo(item.Path).Length != item.Bytes)
                throw new InvalidDataException($"{item.Path} isn't as the manifest says: publish again before uploading.");

        int uploaded = 0, skipped = 0;
        long sent = 0, total = items.Sum(i => i.Bytes);
        var watch = Stopwatch.StartNew();
        foreach (var item in items)
        {
            cancel.ThrowIfCancellationRequested();
            if (await IsThereAsync(item, cancel))
            {
                skipped++;
                total -= item.Bytes;
                continue;
            }
            progress?.Invoke($"Uploading {item.Key} ({item.Bytes / 1e9:0.00} GB)…");
            if (item.Bytes <= partSize) await PutAsync(item, cancel);
            else await PutInPartsAsync(item, cancel);
            uploaded++;
            sent += item.Bytes;
            var rate = sent / Math.Max(1, watch.Elapsed.TotalSeconds);
            progress?.Invoke($"{sent / 1e9:0.0} of {total / 1e9:0.0} GB sent, {rate / 1e6:0.0} MB/s");
        }
        progress?.Invoke($"Uploaded {uploaded:N0} files ({sent / 1e9:0.0} GB); {skipped:N0} were there already.");

        await ConfirmLiveAsync(items, progress, cancel);
        var keep = items.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var older = (await ListAsync(Prefix, cancel)).Where(key => !keep.Contains(key)).ToList();
        if (older.Count > 0) progress?.Invoke($"Deleting {older.Count:N0} files the manifest no longer names, such as {older[0]}…");
        foreach (var key in older)
        {
            cancel.ThrowIfCancellationRequested();
            using var _ = await SendAsync(HttpMethod.Delete, key, [], null, null, [], cancel, allowNotFound: true);
        }
        if (older.Count > 0) progress?.Invoke($"Deleted {older.Count:N0} files.");
        return new UploadResult(uploaded, skipped, sent, older.Count);
    }

    /// <summary>Where the published set is in the bucket: everything below it is the set's own.</summary>
    public const string Prefix = "acoustid/";

    /// <summary>Reads every file back as a copy of music-id would, without the keys: the manifest whole, the rest by
    /// their size. Throws when one isn't there for anyone, before anything older is deleted.</summary>
    async Task ConfirmLiveAsync(List<Item> items, Action<string>? progress, CancellationToken cancel)
    {
        progress?.Invoke($"Checking that anyone can read all {items.Count:N0} files…");
        foreach (var item in items)
        {
            bool whole = item.Key == Prefix + PublishManifest.FileName;
            using var response = await PublicAsync(whole ? HttpMethod.Get : HttpMethod.Head, item.Key, cancel);
            bool right = response.StatusCode == HttpStatusCode.OK && (whole
                ? Convert.ToHexStringLower(SHA256.HashData(await response.Content.ReadAsByteArrayAsync(cancel))) == item.Sha256
                : response.Content.Headers.ContentLength == item.Bytes);
            if (!right)
                throw new IOException($"{item.Key} can't be read by anyone as it was sent ({(int)response.StatusCode} {response.ReasonPhrase}), so nothing older was deleted.");
        }
    }

    /// <summary>A request as anyone sends it, unsigned, tried again when the connection fails or the bucket is busy.</summary>
    async Task<HttpResponseMessage> PublicAsync(HttpMethod method, string key, CancellationToken cancel)
    {
        var uri = new Uri($"{address.Scheme}://{address.Authority}{S3Signer.EncodePath(Uri.UnescapeDataString(address.AbsolutePath) + key)}");
        for (int attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(RequestTimeout);
            try
            {
                using var request = new HttpRequestMessage(method, uri);
                var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
                if ((int)response.StatusCode < 500 || attempt >= Tries) return response;
                response.Dispose();
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested && attempt < Tries)
            {
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancel);
        }
    }

    /// <summary>Every key in the bucket below <paramref name="prefix"/>.</summary>
    async Task<List<string>> ListAsync(string prefix, CancellationToken cancel)
    {
        var keys = new List<string>();
        string? next = null;
        do
        {
            var query = new List<KeyValuePair<string, string>> { new("list-type", "2"), new("prefix", prefix) };
            if (next is not null) query.Add(new("continuation-token", next));
            using var response = await SendAsync(HttpMethod.Get, "", query, null, null, [], cancel);
            var listing = XDocument.Parse(await response.Content.ReadAsStringAsync(cancel));
            IEnumerable<XElement> Named(XContainer parent, string name) => parent.Descendants().Where(e => e.Name.LocalName == name);
            keys.AddRange(Named(listing, "Contents").SelectMany(contents => Named(contents, "Key")).Select(key => key.Value));
            next = Named(listing, "IsTruncated").FirstOrDefault()?.Value == "true"
                ? Named(listing, "NextContinuationToken").FirstOrDefault()?.Value ?? throw new IOException("The bucket's listing went on with no way to read the rest.")
                : null;
        } while (next is not null);
        return keys;
    }

    /// <summary>Whether the bucket has the file already, the same size and SHA-256.</summary>
    async Task<bool> IsThereAsync(Item item, CancellationToken cancel)
    {
        using var response = await SendAsync(HttpMethod.Head, item.Key, [], null, null, [], cancel, allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        var length = response.Content.Headers.ContentLength;
        var sha = response.Headers.TryGetValues(Sha256Header, out var values) ? values.FirstOrDefault() : null;
        return length == item.Bytes && sha == item.Sha256;
    }

    async Task PutAsync(Item item, CancellationToken cancel)
    {
        var body = await File.ReadAllBytesAsync(item.Path, cancel);
        using var _ = await SendAsync(HttpMethod.Put, item.Key, [], body, item.ContentType, ObjectHeaders(item), cancel);
    }

    async Task PutInPartsAsync(Item item, CancellationToken cancel)
    {
        string uploadId;
        using (var started = await SendAsync(HttpMethod.Post, item.Key, [new("uploads", "")], null, item.ContentType, ObjectHeaders(item), cancel))
            uploadId = Element(await started.Content.ReadAsStringAsync(cancel), "UploadId")
                ?? throw new IOException($"The bucket didn't start an upload of {item.Key}.");
        var query = (int part) => new List<KeyValuePair<string, string>> { new("partNumber", part.ToString(System.Globalization.CultureInfo.InvariantCulture)), new("uploadId", uploadId) };
        try
        {
            int parts = (int)((item.Bytes + partSize - 1) / partSize);
            var tags = new string[parts];
            using var handle = File.OpenHandle(item.Path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
            await Parallel.ForAsync(0, parts, new ParallelOptions { MaxDegreeOfParallelism = PartsAtOnce, CancellationToken = cancel }, async (part, token) =>
            {
                long offset = (long)part * partSize;
                int length = (int)Math.Min(partSize, item.Bytes - offset);
                var buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    Read(handle, buffer.AsMemory(0, length), offset);
                    using var response = await SendAsync(HttpMethod.Put, item.Key, query(part + 1), buffer.AsMemory(0, length), null, [], token);
                    tags[part] = response.Headers.ETag?.Tag
                        ?? (response.Headers.TryGetValues("ETag", out var etags) ? etags.First() : throw new IOException($"The bucket gave no ETag for part {part + 1} of {item.Key}."));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            });
            var complete = new XElement("CompleteMultipartUpload",
                tags.Select((tag, i) => new XElement("Part", new XElement("PartNumber", i + 1), new XElement("ETag", tag))));
            var body = Encoding.UTF8.GetBytes(complete.ToString(SaveOptions.DisableFormatting));
            using var done = await SendAsync(HttpMethod.Post, item.Key, [new("uploadId", uploadId)], body, "application/xml", [], cancel);
            // A completion can fail after the 200 has been sent: the error is then in the body.
            var answer = await done.Content.ReadAsStringAsync(cancel);
            if (Element(answer, "Code") is { } code) throw new IOException($"The bucket couldn't put {item.Key} together: {code} {Element(answer, "Message")}");
        }
        catch
        {
            try
            {
                using var aborted = await SendAsync(HttpMethod.Delete, item.Key, [new("uploadId", uploadId)], null, null, [], CancellationToken.None, allowNotFound: true);
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException) { }
            throw;
        }
    }

    static List<KeyValuePair<string, string>> ObjectHeaders(Item item) => [new("x-amz-acl", "public-read"), new(Sha256Header, item.Sha256)];

    /// <summary>A signed request, tried again when the connection fails or the bucket is busy. Anything but a success
    /// (or a 404, when <paramref name="allowNotFound"/>) throws, saying what the bucket said.</summary>
    async Task<HttpResponseMessage> SendAsync(HttpMethod method, string key, List<KeyValuePair<string, string>> query,
        ReadOnlyMemory<byte>? body, string? contentType, List<KeyValuePair<string, string>> extra, CancellationToken cancel,
        bool allowNotFound = false)
    {
        var path = Uri.UnescapeDataString(address.AbsolutePath) + key;
        var queryText = S3Signer.CanonicalQuery(query);
        var uri = new Uri($"{address.Scheme}://{address.Authority}{S3Signer.EncodePath(path)}{(queryText.Length > 0 ? "?" + queryText : "")}");
        var payloadSha = body is { } b ? S3Signer.Sha256(b.Span) : S3Signer.EmptySha256;
        for (int attempt = 1; ; attempt++)
        {
            var utc = now();
            var headers = new List<KeyValuePair<string, string>>(extra)
            {
                new("host", address.IsDefaultPort ? address.Host : address.Authority),
                new("x-amz-date", S3Signer.AmzDate(utc)),
                new("x-amz-content-sha256", payloadSha),
            };
            using var request = new HttpRequestMessage(method, uri);
            foreach (var (name, value) in headers)
                if (name != "host") request.Headers.TryAddWithoutValidation(name, value);
            request.Headers.TryAddWithoutValidation("Authorization",
                S3Signer.Authorization(method.Method, path, query, headers, payloadSha, utc, region, target.AccessKey!, target.SecretKey!));
            if (body is { } content)
            {
                request.Content = new ReadOnlyMemoryContent(content);
                if (contentType is not null) request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }
            else if (contentType is not null && method == HttpMethod.Post)
            {
                request.Content = new ByteArrayContent([]);
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(RequestTimeout);
            HttpResponseMessage? response = null;
            string? failure;
            try
            {
                response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound)) return response;
                var said = method == HttpMethod.Head ? "" : await response.Content.ReadAsStringAsync(cancel);
                failure = $"{(int)response.StatusCode} {response.ReasonPhrase}{(Element(said, "Code") is { } code ? $": {code} {Element(said, "Message")}" : "")}";
                bool again = (int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests;
                response.Dispose();
                if (!again || attempt >= Tries) throw new IOException($"The bucket refused {method} {key}: {failure}");
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested)
            {
                response?.Dispose();
                failure = exception.Message;
                if (attempt >= Tries) throw new IOException($"{method} {key} failed {Tries} times: {failure}", exception);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancel);
        }
    }

    static void Read(SafeFileHandle handle, Memory<byte> buffer, long offset)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = RandomAccess.Read(handle, buffer.Span[read..], offset + read);
            if (n == 0) throw new EndOfStreamException("The file got shorter while it was being uploaded.");
            read += n;
        }
    }

    static string? Element(string xml, string name)
    {
        if (string.IsNullOrWhiteSpace(xml) || !xml.TrimStart().StartsWith('<')) return null;
        try
        {
            return XDocument.Parse(xml).Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    static string FileSha256(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}
