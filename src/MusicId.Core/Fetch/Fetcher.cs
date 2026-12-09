using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace Strongthium.MusicId.Fetch;

public enum FetchPhase { Starting, Downloading, Finished, Stopped, Failed }

/// <summary>A file being downloaded or checked: how far it has got.</summary>
public sealed record ActiveFile(string Path, long? Size, long Done, bool Checking);

/// <summary>Where a run stands, for a window to show.</summary>
public sealed record FetchStatus(
    FetchPhase Phase, int Total, int Verified, int Failed, long TotalBytes, long VerifiedBytes, long InProgressBytes,
    double BytesPerSecond, IReadOnlyList<ActiveFile> Active)
{
    public int Remaining => Total - Verified;

    /// <summary>At the speed of the last few seconds, if there is one.</summary>
    public TimeSpan? TimeLeft
    {
        get
        {
            var left = TotalBytes - VerifiedBytes - InProgressBytes;
            if (BytesPerSecond < 1 || left <= 0) return null;
            return TimeSpan.FromSeconds(Math.Min(left / BytesPerSecond, TimeSpan.FromDays(365).TotalSeconds));
        }
    }
}

/// <summary>A file that has been checked and is in its place. The counts are the run's totals at that moment.</summary>
public sealed record FileVerified(RemoteFile File, long Size, int Verified, int Total, long VerifiedBytes, long TotalBytes, bool Rechecked);

/// <summary>How a run ended.</summary>
public sealed record FetchResult(int Total, int Verified, int AlreadyHad, IReadOnlyList<(RemoteFile File, string Reason)> Failed,
    bool Stopped, string? Problem, IReadOnlyList<string> RemovedExports);

/// <summary>A problem that stops the whole run, said in a sentence.</summary>
public sealed class FetchException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Downloads the files of a <see cref="Catalog"/> into the data folder and checks each one. A file is written as
/// <c>name.part</c>, continued from where it stopped (an HTTP <c>Range</c> request) after a dropped connection or the
/// next time the program runs, and gets its own name only once it has passed its check: MusicBrainz files against the
/// export's SHA256SUMS, AcoustID files against the size in AcoustID's list and by reading the whole gzip, whose own
/// CRC-32 and length are checked on the way. So a file under its own name has been checked, and a run that is started
/// again skips it. A file that fails its check is downloaded again from the start.
/// </summary>
public sealed class Fetcher(HttpClient http, FetchOptions options, Catalog catalog)
{
    /// <summary>Tries at downloading one file, connection problems included.</summary>
    public int Tries { get; init; } = 12;
    /// <summary>Whole downloads of one file that fail their check before it's given up.</summary>
    public int Downloads { get; init; } = 3;
    /// <summary>How long a download may go without receiving anything.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>The wait before a try, after the one numbered (from 1) has failed.</summary>
    public Func<int, TimeSpan> WaitBeforeTry { get; init; } = failed => TimeSpan.FromSeconds(Math.Min(5 * (1 << Math.Min(failed - 1, 4)), 60));
    /// <summary>Space left free on the drive beyond what the downloads need.</summary>
    public long SpareSpace { get; init; } = 2_000_000_000;

    /// <summary>A file was checked and put in its place. Raised one at a time, in the order of the counts.</summary>
    public event Action<FileVerified>? Verified;
    /// <summary>Something worth a line: a retry, a file given up, an old export removed.</summary>
    public event Action<string>? Note;

    internal sealed class Tracker(long? size)
    {
        public long? Size = size;
        public long Done;
        public volatile bool Checking;
    }

    private readonly ConcurrentDictionary<RemoteFile, Tracker> active = new();
    private readonly ConcurrentQueue<(RemoteFile, string)> failed = new();
    private readonly Lock countLock = new();
    private readonly Lock speedLock = new();
    private readonly Queue<(long Ticks, long Received)> samples = new();
    private Dictionary<Source, SemaphoreSlim> connections = [];
    private SemaphoreSlim checks = new(1);
    private int verified;
    private long verifiedBytes;
    private long received;
    private volatile FetchPhase phase = FetchPhase.Starting;

    public string Root { get; } = Path.GetFullPath(options.DataFolder);
    public int AlreadyHad { get; private set; }

    /// <summary>Where a file of the catalog goes.</summary>
    public string LocalPath(RemoteFile file) => Path.Combine(Root, file.Path.Replace('/', Path.DirectorySeparatorChar));

    public FetchStatus Status()
    {
        var now = Stopwatch.GetTimestamp();
        var total = Interlocked.Read(ref received);
        double speed;
        lock (speedLock)
        {
            if (samples.Count == 0 || Stopwatch.GetElapsedTime(samples.Last().Ticks, now) >= TimeSpan.FromMilliseconds(500)) samples.Enqueue((now, total));
            while (samples.Count > 1 && Stopwatch.GetElapsedTime(samples.Peek().Ticks, now) > TimeSpan.FromSeconds(15)) samples.Dequeue();
            var (ticks, then) = samples.Peek();
            var seconds = Stopwatch.GetElapsedTime(ticks, now).TotalSeconds;
            speed = seconds >= 1 ? (total - then) / seconds : 0;
        }
        var files = active.Select(pair => new ActiveFile(pair.Key.Path, pair.Value.Size, Interlocked.Read(ref pair.Value.Done), pair.Value.Checking))
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToList();
        var inProgress = files.Where(file => !file.Checking).Sum(file => file.Done);
        lock (countLock)
        {
            return new FetchStatus(phase, catalog.Files.Count, verified, failed.Count, catalog.KnownBytes, verifiedBytes, inProgress, speed, files);
        }
    }

    public async Task<FetchResult> RunAsync(CancellationToken cancel = default)
    {
        string? problem = null;
        var removed = new List<string>();
        try
        {
            Directory.CreateDirectory(Root);
            using var hold = TakeFolder();
            var work = Sort();
            CheckSpace(work);
            phase = FetchPhase.Downloading;

            connections = Enum.GetValues<Source>().ToDictionary(source => source, _ => new SemaphoreSlim(options.Connections));
            checks = new SemaphoreSlim(Math.Clamp(Environment.ProcessorCount / 2, 1, 3));
            var runs = work.GroupBy(item => item.File.Source).Select(group => Parallel.ForEachAsync(group,
                new ParallelOptions { MaxDegreeOfParallelism = options.Connections + 2, CancellationToken = cancel },
                (item, token) => new ValueTask(ProcessAsync(item.File, item.Recheck, token))));
            await Task.WhenAll(runs);
            removed.AddRange(RemoveOldExports());
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
        }
        catch (FetchException exception)
        {
            problem = exception.Message;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            problem = $"The data folder can't be used: {exception.Message}";
        }

        phase = problem is not null ? FetchPhase.Failed : cancel.IsCancellationRequested ? FetchPhase.Stopped : FetchPhase.Finished;
        lock (countLock)
        {
            return new FetchResult(catalog.Files.Count, verified, AlreadyHad, [.. failed], cancel.IsCancellationRequested, problem, removed);
        }
    }

    /// <summary>Only one copy downloads into a folder at a time.</summary>
    private FileStream TakeFolder()
    {
        try
        {
            return new FileStream(Path.Combine(Root, ".music-id-fetch.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException exception)
        {
            throw new FetchException($"Another copy of music-id-fetch is downloading into {Root}.", exception);
        }
    }

    /// <summary>What still has to be done, in the catalog's order. Files already in their place count as verified,
    /// unless they're the wrong size (they're downloaded again) or everything is to be checked again.</summary>
    private List<(RemoteFile File, bool Recheck)> Sort()
    {
        var work = new List<(RemoteFile, bool)>();
        foreach (var file in catalog.Files)
        {
            var local = new FileInfo(LocalPath(file));
            if (!local.Exists)
            {
                work.Add((file, false));
            }
            else if (file.Size is { } size && local.Length != size)
            {
                Note?.Invoke($"{file.Path} is {Sizes.Format(local.Length)}, not {Sizes.Format(size)}: downloading it again.");
                local.Delete();
                work.Add((file, false));
            }
            else if (options.Recheck)
            {
                work.Add((file, true));
            }
            else
            {
                lock (countLock)
                {
                    verified++;
                    verifiedBytes += local.Length;
                }
                AlreadyHad++;
            }
        }
        return work;
    }

    private void CheckSpace(List<(RemoteFile File, bool Recheck)> work)
    {
        long need = 0;
        foreach (var (file, recheck) in work)
        {
            if (recheck || file.Size is not { } size) continue;
            var part = new FileInfo(LocalPath(file) + ".part");
            need += Math.Max(0, size - (part.Exists ? part.Length : 0));
        }
        if (need == 0) return;

        long free;
        try
        {
            free = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Root)! : Root).AvailableFreeSpace;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Note?.Invoke($"The free space where {Root} is couldn't be read, so it isn't checked.");
            return;
        }
        if (need + SpareSpace > free)
            throw new FetchException($"This needs {Sizes.Format(need)} more, with {Sizes.Format(SpareSpace)} to spare, and there's {Sizes.Format(free)} free where {Root} is. Free some space or choose another folder.");
    }

    private async Task ProcessAsync(RemoteFile file, bool recheck, CancellationToken cancel)
    {
        var local = LocalPath(file);
        var part = local + ".part";
        var tracker = new Tracker(file.Size);
        active[file] = tracker;
        try
        {
            for (var attempt = 1; attempt <= Downloads; attempt++)
            {
                var path = local;
                if (!(recheck && attempt == 1))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                    await DownloadAsync(file, part, tracker, cancel);
                    path = part;
                }

                var wrong = await CheckAsync(file, path, tracker, cancel);
                if (wrong is null)
                {
                    if (path == part) File.Move(part, local, overwrite: true);
                    lock (countLock)
                    {
                        verified++;
                        verifiedBytes += new FileInfo(local).Length;
                        Verified?.Invoke(new FileVerified(file, new FileInfo(local).Length, verified, catalog.Files.Count, verifiedBytes, catalog.KnownBytes, recheck));
                    }
                    return;
                }

                File.Delete(path);
                tracker.Checking = false;
                Interlocked.Exchange(ref tracker.Done, 0);
                if (attempt < Downloads) Note?.Invoke($"{file.Path} failed its check ({wrong}): downloading it again.");
                else Fail(file, $"failed its check {Downloads} times ({wrong})");
            }
        }
        catch (FileFailedException exception)
        {
            Fail(file, exception.Message);
        }
        finally
        {
            active.TryRemove(file, out _);
        }
    }

    private void Fail(RemoteFile file, string reason)
    {
        failed.Enqueue((file, reason));
        Note?.Invoke($"Gave up on {file.Path}: {reason}. Run it again later to try once more.");
    }

    /// <summary>One file's problem, which ends the work on that file but not the run.</summary>
    private sealed class FileFailedException(string message) : Exception(message);

    private async Task DownloadAsync(RemoteFile file, string part, Tracker tracker, CancellationToken cancel)
    {
        var slot = connections[file.Source];
        for (var attempt = 1; ; attempt++)
        {
            Exception problem;
            TimeSpan? asked = null;
            await slot.WaitAsync(cancel);
            try
            {
                await DownloadOnceAsync(file, part, tracker, cancel);
                return;
            }
            catch (Exception exception) when (IsDiskFull(exception))
            {
                throw new FetchException($"The drive where {Root} is has filled up. Free some space and start again: what's downloaded is kept.", exception);
            }
            catch (RetryLaterException exception)
            {
                problem = exception;
                asked = exception.After;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is { } status && (int)status is >= 400 and < 500
                and not (int)HttpStatusCode.RequestTimeout)
            {
                throw new FileFailedException(Reason(exception));
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TimeoutException
                || (exception is OperationCanceledException && !cancel.IsCancellationRequested))
            {
                problem = exception;
            }
            finally
            {
                slot.Release();
            }

            if (attempt >= Tries) throw new FileFailedException($"{Reason(problem)}, {Tries} times");
            var wait = asked is { } after && after > TimeSpan.Zero ? TimeSpan.FromSeconds(Math.Min(after.TotalSeconds, 600)) : WaitBeforeTry(attempt);
            Note?.Invoke($"{file.Path}: {Reason(problem)}. Trying again in {(int)Math.Ceiling(wait.TotalSeconds)} s ({attempt + 1} of {Tries}).");
            await Task.Delay(wait, cancel);
        }
    }

    private sealed class RetryLaterException(string message, TimeSpan? after) : Exception(message)
    {
        public TimeSpan? After { get; } = after;
    }

    private async Task DownloadOnceAsync(RemoteFile file, string part, Tracker tracker, CancellationToken cancel)
    {
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (file.Size is { } size)
        {
            if (have > size)
            {
                File.Delete(part);
                have = 0;
            }
            else if (have == size)
            {
                // An empty file has nothing to download, but still has to be there.
                if (size == 0) File.Create(part).Dispose();
                Interlocked.Exchange(ref tracker.Done, have);
                return;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (have > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(part);
            throw new IOException("the server wouldn't continue from where the download stopped, so it starts again");
        }
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            var after = response.Headers.RetryAfter is { } retry ? retry.Delta ?? (retry.Date - DateTimeOffset.UtcNow) : null;
            throw new RetryLaterException($"the server is busy ({(int)response.StatusCode})", after);
        }
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"the server answered {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

        var resuming = response.StatusCode == HttpStatusCode.PartialContent;
        if (resuming && response.Content.Headers.ContentRange?.From != have)
        {
            File.Delete(part);
            throw new IOException("the server answered from the wrong place in the file, so it starts again");
        }
        if (!resuming) have = 0;
        var expected = file.Size ?? (resuming ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength);
        tracker.Size = expected;
        Interlocked.Exchange(ref tracker.Done, have);

        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            await using (var target = new FileStream(part, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20, useAsync: true))
            await using (var body = await response.Content.ReadAsStreamAsync(cancel))
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                while (true)
                {
                    idle.CancelAfter(IdleTimeout);
                    int read;
                    try
                    {
                        read = await body.ReadAsync(buffer, idle.Token);
                    }
                    catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                    {
                        throw new TimeoutException($"nothing came for {(int)IdleTimeout.TotalSeconds} s");
                    }
                    if (read == 0) break;
                    await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                    Interlocked.Add(ref tracker.Done, read);
                    Interlocked.Add(ref received, read);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var length = new FileInfo(part).Length;
        if (expected is { } whole && length != whole)
        {
            if (length > whole) File.Delete(part);
            throw new IOException($"the download stopped at {Sizes.Format(length)} of {Sizes.Format(whole)}");
        }
    }

    /// <summary>Checks a downloaded file. Null when it's right, or else what's wrong.</summary>
    private async Task<string?> CheckAsync(RemoteFile file, string path, Tracker tracker, CancellationToken cancel)
    {
        await checks.WaitAsync(cancel);
        try
        {
            tracker.Checking = true;
            Interlocked.Exchange(ref tracker.Done, 0);
            var length = new FileInfo(path).Length;
            tracker.Size = length;
            if (file.Size is { } size && length != size) return $"it's {Sizes.Format(length)}, not {Sizes.Format(size)}";
            return await Task.Run(() => file.Sha256 is { } sha ? CheckSha256(path, sha, tracker, cancel) : CheckGzip(path, tracker, cancel), cancel);
        }
        finally
        {
            checks.Release();
        }
    }

    private static string? CheckSha256(string path, string expected, Tracker tracker, CancellationToken cancel)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
                Interlocked.Add(ref tracker.Done, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        var actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        return actual == expected ? null : "its SHA-256 doesn't match the export's SHA256SUMS";
    }

    /// <summary>
    /// Reads the whole gzip file. .NET finds a damaged file, and a CRC-32 or length that doesn't match the file's own
    /// trailer, but reads a file that is cut short without complaint. So the CRC-32 and length of everything read are
    /// also compared with the file's last eight bytes, which is right for a file of one gzip member, as AcoustID's are.
    /// </summary>
    internal static string? CheckGzip(string path, Tracker? tracker, CancellationToken cancel)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (stream.Length < 18) return "it's too short to be a gzip file";
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            var crc = new Crc32();
            long length = 0;
            using (var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true))
            {
                int read;
                while ((read = gzip.Read(buffer)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    crc.Append(buffer.AsSpan(0, read));
                    length += read;
                    if (tracker is not null) Interlocked.Exchange(ref tracker.Done, stream.Position);
                }
            }

            Span<byte> trailer = stackalloc byte[8];
            stream.Seek(-8, SeekOrigin.End);
            stream.ReadExactly(trailer);
            var recordedCrc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer);
            var recordedLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);
            return recordedCrc == crc.Value && recordedLength == (uint)length
                ? null
                : "it doesn't end with its own gzip trailer: it was probably cut short";
        }
        catch (InvalidDataException)
        {
            // .NET says "unsupported compression method" for a wrong CRC-32 too, so its words aren't passed on.
            return "it's damaged: its gzip data doesn't check out";
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Once every MusicBrainz file of this export is here, the older exports' folders go: the new one
    /// replaces them.</summary>
    private List<string> RemoveOldExports()
    {
        var removed = new List<string>();
        if (catalog.Export is not { } export) return removed;
        var files = catalog.Files.Where(file => file.Source == Source.MusicBrainz).ToList();
        if (files.Count == 0 || !files.All(file => File.Exists(LocalPath(file)))) return removed;

        var folder = Path.Combine(Root, "musicbrainz");
        foreach (var old in Directory.GetDirectories(folder))
        {
            var name = Path.GetFileName(old);
            if (name == export || !CatalogReader.IsExportName(name) || string.CompareOrdinal(name, export) > 0) continue;
            Directory.Delete(old, recursive: true);
            removed.Add(name);
            Note?.Invoke($"Removed MusicBrainz export {name}: {export} is complete and replaces it.");
        }
        return removed;
    }

    private static bool IsDiskFull(Exception exception) =>
        exception is IOException io && (OperatingSystem.IsWindows()
            ? (io.HResult & 0xFFFF) is 0x70 or 0x27   // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
            : io.HResult == 28);                       // ENOSPC

    private static string Reason(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: null, InnerException: { } inner } => inner.Message.TrimEnd('.'),
        _ => exception.Message.TrimEnd('.'),
    };
}
