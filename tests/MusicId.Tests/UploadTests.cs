using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Strongthium.MusicId.AcoustId;
using Strongthium.MusicId.Fetch;
using Strongthium.MusicId.Upload;

namespace Strongthium.MusicId.Tests;

/// <summary>
/// music-id upload: requests signed as S3 asks, its settings file, and a published set sent to a bucket, every file
/// public, the manifest last, only what's new the next time, and a copy that installs from the bucket answering the same.
/// </summary>
public sealed class UploadTests
{
    static readonly DateOnly Day1 = new(2011, 8, 19);
    const string Bucket = "https://music.s3.bhs.io.cloud.ovh.net/";
    const string AccessKey = "TESTACCESSKEY";
    const string SecretKey = "test/secret+key";

    [Fact]
    public void Signs_as_AWSs_own_example_does()
    {
        // The GET Object example from AWS's Signature Version 4 documentation (Amazon S3, "Examples: Signature
        // Calculations"), with its published signature.
        var authorization = S3Signer.Authorization("GET", "/test.txt", [],
            [new("host", "examplebucket.s3.amazonaws.com"), new("range", "bytes=0-9"),
             new("x-amz-content-sha256", S3Signer.EmptySha256), new("x-amz-date", "20130524T000000Z")],
            S3Signer.EmptySha256, new DateTime(2013, 5, 24, 0, 0, 0, DateTimeKind.Utc), "us-east-1",
            "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY");
        Assert.Equal("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, " +
            "SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41", authorization);
    }

    [Fact]
    public void Encodes_paths_and_queries_as_S3_signs_them()
    {
        Assert.Equal("/acoustid/base-2026-12-05/a%20b%2Bc~d.bin", S3Signer.EncodePath("/acoustid/base-2026-12-05/a b+c~d.bin"));
        Assert.Equal("partNumber=2&uploadId=a%2Fb", S3Signer.CanonicalQuery([new("uploadId", "a/b"), new("partNumber", "2")]));
        Assert.Equal("uploads=", S3Signer.CanonicalQuery([new("uploads", "")]));
    }

    [Fact]
    public void The_upload_settings_are_a_file_of_their_own()
    {
        using var work = new WorkFolder();
        var path = Path.Combine(work.Path, UploadTarget.FileName);
        Assert.Contains("--write-upload-settings", Assert.Throws<SettingsException>(() => UploadTarget.Load(path)).Message);

        UploadTarget.WriteEmpty(path);
        var text = File.ReadAllText(path);
        Assert.Contains("\"access-key\": \"\"", text);
        Assert.Contains("\"secret-key\": \"\"", text);
        Assert.Contains("\"to\"", Assert.Throws<SettingsException>(() => UploadTarget.Load(path)).Message);
        Assert.Throws<SettingsException>(() => UploadTarget.WriteEmpty(path));   // never written over

        File.WriteAllText(path, $$"""{ "to": "{{Bucket}}", "access-key": "{{AccessKey}}", "secret-key": "{{SecretKey}}" }""");
        var target = UploadTarget.Load(path);
        Assert.Equal("bhs", target.SigningRegion);
        Assert.Equal(new Uri(Bucket), target.Address);

        Assert.Equal("us-east-1", new UploadTarget { To = "https://b.s3.us-east-1.amazonaws.com" }.SigningRegion);
        Assert.Null(new UploadTarget { To = "https://b.s3.amazonaws.com" }.SigningRegion);
        Assert.Contains("region", new UploadTarget { To = "https://storage.example/b/", AccessKey = "a", SecretKey = "b" }.Problem());
        Assert.Contains("https", new UploadTarget { To = "http://music.s3.bhs.io.cloud.ovh.net/", AccessKey = "a", SecretKey = "b" }.Problem());
        Assert.Contains("secret-key", new UploadTarget { To = Bucket, AccessKey = "a" }.Problem());

        File.WriteAllText(path, """{ "to": "x", "password": "no" }""");
        Assert.Contains("password", Assert.Throws<SettingsException>(() => UploadTarget.Load(path)).Message);
    }

    [Fact]
    public async Task A_published_set_goes_up_public_and_a_copy_installs_from_the_bucket()
    {
        using var work = new WorkFolder();
        var downloads = Path.Combine(work.Path, "downloads");
        var simulation = new PatchTests.Simulation(43);
        simulation.Write(downloads, 8);
        var cancel = TestContext.Current.CancellationToken;
        var publisher = Path.Combine(work.Path, "publisher");
        var published = Path.Combine(work.Path, "published");
        AcoustIdFolder.Build(publisher, downloads, null, cancel, Day1.AddDays(5));
        AcoustIdPublisher.Publish(publisher, published, null, cancel);

        var bucket = new FakeBucket();
        var target = new UploadTarget { To = Bucket, AccessKey = AccessKey, SecretKey = SecretKey };
        using var http = new HttpClient(bucket, disposeHandler: false);
        // Small parts, so the larger files go up in parts, one of them refused once on the way.
        var upload = new PublishedUpload(target, http, partSize: 4096);
        bucket.FailParts = 1;
        var said = new List<string>();
        var first = await upload.RunAsync(published, said.Add, cancel);
        var items = PublishedUpload.Items(published);
        Assert.Equal(items.Count, first.Uploaded);
        Assert.Equal(0, first.Skipped);
        Assert.True(bucket.MultipartDone > 0, "some files went up in parts");
        Assert.Empty(bucket.Pending);
        Assert.Equal(0, bucket.BadSignatures);
        Assert.Equal("acoustid/manifest.json", bucket.Order.Last());
        foreach (var item in items)
        {
            var stored = bucket.Objects[item.Key];
            Assert.Equal(File.ReadAllBytes(item.Path), stored.Bytes);
            Assert.Equal("public-read", stored.Acl);
            Assert.Equal(item.Sha256, stored.Sha256);
        }

        Assert.Equal(0, first.Deleted);
        Assert.True(bucket.PublicReads >= items.Count, "every file was read back without the keys");

        // Nothing new: nothing sent, nothing deleted.
        var again = await upload.RunAsync(published, null, cancel);
        Assert.Equal(new UploadResult(0, items.Count, 0), again);

        // A newer base. While anyone is refused a file of it, its files go up but the older base stays.
        var olderManifest = bucket.Objects["acoustid/" + PublishManifest.FileName].Bytes;
        AcoustIdFolder.Build(publisher, downloads, null, cancel);
        var newer = AcoustIdPublisher.Publish(publisher, published, null, cancel);
        Assert.Equal(Day1.AddDays(7), newer.Base!.Through);
        Assert.Empty(newer.Days);
        Assert.Equal(["base-2011-08-26"], Directory.GetDirectories(Path.Combine(published, "acoustid")).Select(Path.GetFileName));
        var newItems = PublishedUpload.Items(published);
        var sentBefore = bucket.Order.Count;
        bucket.Unreadable = newItems[0].Key;
        var stopped = await Assert.ThrowsAsync<IOException>(() => upload.RunAsync(published, null, cancel));
        Assert.Contains("nothing older was deleted", stopped.Message);
        var sent = bucket.Order.Skip(sentBefore).ToList();
        Assert.Equal(newItems.Count - 1, sent.Count);   // NOTICE.txt is the same, so it isn't sent
        Assert.All(sent.SkipLast(1), key => Assert.StartsWith("acoustid/base-2011-08-26/", key));
        Assert.Equal("acoustid/manifest.json", sent.Last());
        Assert.Contains(bucket.Objects.Keys, key => key.StartsWith("acoustid/base-2011-08-24/", StringComparison.Ordinal));

        // Once anyone can read it all, the older base is deleted: the bucket holds just what the manifest names.
        bucket.Unreadable = null;
        var olderOnly = items.Select(item => item.Key).Except(newItems.Select(item => item.Key)).Count();
        Assert.True(olderOnly > 0);
        var renewed = await upload.RunAsync(published, null, cancel);
        Assert.Equal(new UploadResult(0, newItems.Count, 0, olderOnly), renewed);
        Assert.Equal(newItems.Select(item => item.Key).Order(StringComparer.Ordinal), bucket.Objects.Keys.Order(StringComparer.Ordinal));

        // A copy, reading the bucket's public files as anyone would.
        var server = new FakeServer();
        foreach (var (key, stored) in bucket.Objects)
            if (stored.Acl == "public-read") server.Files[new Uri(new Uri(Bucket), key).AbsoluteUri] = stored.Bytes;
        var clock = new FixedClock(new DateTimeOffset(Day1.AddDays(8).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        var endpoints = new Endpoints(FakeServer.MusicBrainz, FakeServer.AcoustId, Day1);
        var copy = Path.Combine(work.Path, "copy");
        using var anyone = server.Client();
        var folder = await new AcoustIdSubscription(copy, Bucket, anyone, endpoints, clock).UpdateAsync(null, cancel);
        Assert.NotNull(folder);
        Assert.Equal(AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(publisher))!.Through, AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(copy))!.Through);
        foreach (var table in new[] { "tracks.bin", "links.bin", "track-tags.bin", "track-meta.bin" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(AcoustIdFolder.Root(publisher), "state", table)),
                File.ReadAllBytes(Path.Combine(AcoustIdFolder.Root(copy), "state", table)));

        // A copy that read the older manifest just before the newer base replaced it: the older base's files are
        // gone, so it takes the newer one.
        var late = Path.Combine(work.Path, "late");
        using var lateClient = new HttpClient(new OlderManifestFirst(server, new Uri(new Uri(Bucket), "acoustid/" + PublishManifest.FileName), olderManifest));
        Assert.NotNull(await new AcoustIdSubscription(late, Bucket, lateClient, endpoints, clock).UpdateAsync(null, cancel));
        Assert.Equal(Day1.AddDays(7), AcoustIdReplay.ReadProgress(AcoustIdFolder.Root(late))!.Through);
        Assert.Equal(File.ReadAllBytes(Path.Combine(AcoustIdFolder.Root(publisher), "state", "tracks.bin")),
            File.ReadAllBytes(Path.Combine(AcoustIdFolder.Root(late), "state", "tracks.bin")));
    }

    /// <summary>Answers the first request for the manifest with an older one, then passes everything on.</summary>
    sealed class OlderManifestFirst(HttpMessageHandler inner, Uri manifest, byte[] older) : DelegatingHandler(inner)
    {
        int asked;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) =>
            request.RequestUri == manifest && Interlocked.Increment(ref asked) == 1
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(older) })
                : base.SendAsync(request, cancel);
    }

    [Fact]
    public async Task A_refused_upload_says_what_the_bucket_said_and_leaves_no_parts()
    {
        using var work = new WorkFolder();
        var published = Path.Combine(work.Path, "published", "acoustid");
        Directory.CreateDirectory(published);
        var big = RandomNumberGenerator.GetBytes(20_000);
        File.WriteAllBytes(Path.Combine(published, "x.bin"), big);
        var manifest = new PublishManifest(PublishManifest.CurrentFormat, FingerprintCodec.Default.Id, DateTime.UtcNow, PublishManifest.LicenseName,
            PublishManifest.CreditText, null, [new PublishedDay(Day1, new PublishedFile("x.bin", big.Length, Convert.ToHexStringLower(SHA256.HashData(big))))]);
        File.WriteAllText(Path.Combine(published, PublishManifest.FileName), System.Text.Json.JsonSerializer.Serialize(manifest, AcoustIdReplay.Json.Options));

        var bucket = new FakeBucket { RefuseComplete = true };
        using var http = new HttpClient(bucket, disposeHandler: false);
        var target = new UploadTarget { To = Bucket, AccessKey = AccessKey, SecretKey = SecretKey };
        var failure = await Assert.ThrowsAsync<IOException>(() => new PublishedUpload(target, http, partSize: 4096).RunAsync(Path.Combine(work.Path, "published"), null, TestContext.Current.CancellationToken));
        Assert.Contains("InvalidPart", failure.Message);
        Assert.Empty(bucket.Pending);
        Assert.Equal(1, bucket.Aborted);
        Assert.False(bucket.Objects.ContainsKey("acoustid/manifest.json"));

        var wrongKey = new UploadTarget { To = Bucket, AccessKey = AccessKey, SecretKey = "not-the-key" };
        bucket.RefuseComplete = false;
        var refused = await Assert.ThrowsAsync<IOException>(() => new PublishedUpload(wrongKey, http).RunAsync(Path.Combine(work.Path, "published"), null, TestContext.Current.CancellationToken));
        Assert.Contains("403", refused.Message);   // a HEAD has no body to say more in
    }

    /// <summary>A made-up S3 bucket: checks every request's signature with the one secret key it knows, keeps objects
    /// with their ACL and SHA-256, and does uploads in parts.</summary>
    sealed class FakeBucket : HttpMessageHandler
    {
        public sealed record Stored(byte[] Bytes, string? Acl, string? Sha256);
        sealed record Upload(string Key, string? Acl, string? Sha256, ConcurrentDictionary<int, byte[]> Parts);

        public ConcurrentDictionary<string, Stored> Objects { get; } = new();
        public ConcurrentQueue<string> Order { get; } = new();
        public int BadSignatures, MultipartDone, Aborted, FailParts;
        public bool RefuseComplete;
        readonly ConcurrentDictionary<string, Upload> pending = new();
        public IReadOnlyDictionary<string, object> Pending => pending.ToDictionary(p => p.Key, p => (object)p.Value);

        /// <summary>A key anyone is refused, as a file sent without its public ACL would be.</summary>
        public string? Unreadable;
        public int PublicReads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancel);
            var uri = request.RequestUri!;
            var key = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
            var query = Query(uri);
            if (!request.Headers.Contains("Authorization"))
            {
                // Anyone: only reads of public files.
                if ((request.Method != HttpMethod.Get && request.Method != HttpMethod.Head) || query.Count > 0 || key == Unreadable
                    || !Objects.TryGetValue(key, out var open) || open.Acl != "public-read")
                    return Xml(HttpStatusCode.Forbidden, "<Error><Code>AccessDenied</Code><Message>Access Denied</Message></Error>");
                Interlocked.Increment(ref PublicReads);
                var read = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(request.Method == HttpMethod.Get ? open.Bytes : []) };
                read.Content.Headers.ContentLength = open.Bytes.Length;
                return read;
            }
            if (!Signed(request, body))
            {
                Interlocked.Increment(ref BadSignatures);
                return Xml(HttpStatusCode.Forbidden, "<Error><Code>SignatureDoesNotMatch</Code><Message>The signature doesn't match.</Message></Error>");
            }
            var acl = Header(request, "x-amz-acl");
            var sha = Header(request, PublishedUpload.Sha256Header);

            if (request.Method == HttpMethod.Head)
            {
                if (!Objects.TryGetValue(key, out var found)) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new ByteArrayContent([]) };
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = found.Bytes.Length;
                if (found.Sha256 is not null) head.Headers.TryAddWithoutValidation(PublishedUpload.Sha256Header, found.Sha256);
                return head;
            }
            if (request.Method == HttpMethod.Put && query.Count == 0)
            {
                Put(key, new Stored(body, acl, sha));
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (request.Method == HttpMethod.Post && query.ContainsKey("uploads"))
            {
                var id = Guid.NewGuid().ToString("N");
                pending[id] = new Upload(key, acl, sha, new());
                return Xml(HttpStatusCode.OK, $"<InitiateMultipartUploadResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Key>{key}</Key><UploadId>{id}</UploadId></InitiateMultipartUploadResult>");
            }
            if (request.Method == HttpMethod.Put && query.TryGetValue("uploadId", out var partOf))
            {
                if (Interlocked.Decrement(ref FailParts) >= 0) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                var number = int.Parse(query["partNumber"]);
                pending[partOf].Parts[number] = body;
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.TryAddWithoutValidation("ETag", $"\"{Convert.ToHexStringLower(MD5.HashData(body))}\"");
                return response;
            }
            if (request.Method == HttpMethod.Post && query.TryGetValue("uploadId", out var completing))
            {
                if (RefuseComplete) return Xml(HttpStatusCode.OK, "<Error><Code>InvalidPart</Code><Message>One or more parts could not be found.</Message></Error>");
                var upload = pending[completing];
                var parts = XDocument.Parse(Encoding.UTF8.GetString(body)).Descendants("Part")
                    .Select(p => (Number: int.Parse(p.Element("PartNumber")!.Value), Tag: p.Element("ETag")!.Value)).ToList();
                Assert.Equal(Enumerable.Range(1, upload.Parts.Count), parts.Select(p => p.Number));
                var whole = new List<byte>();
                foreach (var (number, tag) in parts)
                {
                    Assert.Equal($"\"{Convert.ToHexStringLower(MD5.HashData(upload.Parts[number]))}\"", tag);
                    whole.AddRange(upload.Parts[number]);
                }
                Put(upload.Key, new Stored([.. whole], upload.Acl, upload.Sha256));
                pending.TryRemove(completing, out _);
                Interlocked.Increment(ref MultipartDone);
                return Xml(HttpStatusCode.OK, $"<CompleteMultipartUploadResult><Key>{upload.Key}</Key></CompleteMultipartUploadResult>");
            }
            if (request.Method == HttpMethod.Delete && query.TryGetValue("uploadId", out var abort))
            {
                pending.TryRemove(abort, out _);
                Interlocked.Increment(ref Aborted);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Delete && query.Count == 0)
            {
                Objects.TryRemove(key, out _);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Get && key.Length == 0 && query.GetValueOrDefault("list-type") == "2")
            {
                // Two keys a page, so a listing takes more than one.
                var all = Objects.Keys.Where(k => k.StartsWith(query.GetValueOrDefault("prefix", ""), StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
                int from = query.TryGetValue("continuation-token", out var token) ? int.Parse(token) : 0;
                var page = all.Skip(from).Take(2).ToList();
                bool more = from + page.Count < all.Count;
                return Xml(HttpStatusCode.OK, "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">" +
                    string.Concat(page.Select(k => $"<Contents><Key>{k}</Key></Contents>")) +
                    $"<IsTruncated>{(more ? "true" : "false")}</IsTruncated>{(more ? $"<NextContinuationToken>{from + page.Count}</NextContinuationToken>" : "")}</ListBucketResult>");
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest);
        }

        void Put(string key, Stored stored)
        {
            Objects[key] = stored;
            Order.Enqueue(key);
        }

        static bool Signed(HttpRequestMessage request, byte[] body)
        {
            var authorization = request.Headers.TryGetValues("Authorization", out var values) ? values.First() : "";
            var signedHeaders = authorization.Split("SignedHeaders=")[1].Split(',')[0].Split(';');
            var payload = Header(request, "x-amz-content-sha256")!;
            if (payload != Convert.ToHexStringLower(SHA256.HashData(body))) return false;
            var date = DateTime.ParseExact(Header(request, "x-amz-date")!, "yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
            var headers = signedHeaders.Select(name => new KeyValuePair<string, string>(name, name == "host" ? request.RequestUri!.Host : Header(request, name)!)).ToList();
            var expected = S3Signer.Authorization(request.Method.Method, Uri.UnescapeDataString(request.RequestUri!.AbsolutePath),
                Query(request.RequestUri).ToList(), headers, payload, date, "bhs", AccessKey, SecretKey);
            return expected == authorization;
        }

        static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.First() : null;

        static Dictionary<string, string> Query(Uri uri) => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");

        static HttpResponseMessage Xml(HttpStatusCode code, string xml) =>
            new(code) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };
    }
}
