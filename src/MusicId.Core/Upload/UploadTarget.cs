using System.Text.Json;
using System.Text.Json.Serialization;

namespace Strongthium.MusicId.Upload;

/// <summary>
/// Where <c>music-id upload</c> sends a published set, and the keys it signs with: an S3-compatible bucket, such as
/// OVHcloud's Object Storage. Kept in a file of its own, <c>upload.json</c>, never in <c>music-id.json</c>, so the
/// keys are only where they're put, and an upload can run on a schedule without anyone typing them.
/// </summary>
public sealed class UploadTarget
{
    public const string FileName = "upload.json";

    /// <summary>The bucket's address, such as <c>https://my-bucket.s3.bhs.io.cloud.ovh.net/</c>. Files go below it,
    /// as <c>acoustid/…</c>; that same address is what copies take the data from with <c>--acoustid-from</c>.</summary>
    public string? To { get; set; }

    /// <summary>The region to sign for. Left out, it's the part of the address after <c>s3.</c>, such as <c>bhs</c>.</summary>
    public string? Region { get; set; }

    public string? AccessKey { get; set; }
    public string? SecretKey { get; set; }

    static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>The file at <paramref name="path"/>. Throws <see cref="SettingsException"/> when it isn't there, can't
    /// be read, or is missing something.</summary>
    public static UploadTarget Load(string path)
    {
        if (!File.Exists(path))
            throw new SettingsException($"There's no {path}. music-id upload --write-upload-settings writes an empty one to fill in.");
        UploadTarget target;
        try
        {
            target = JsonSerializer.Deserialize<UploadTarget>(File.ReadAllText(path), FileJson) ?? new UploadTarget();
        }
        catch (JsonException exception)
        {
            throw new SettingsException($"{path} couldn't be read: {exception.Message}");
        }
        if (target.Problem() is { } problem) throw new SettingsException($"{path}: {problem}");
        return target;
    }

    /// <summary>Writes an empty file to fill in, readable by its owner only where the file system can say so.</summary>
    public static void WriteEmpty(string path)
    {
        if (File.Exists(path)) throw new SettingsException($"{path} is there already: it's left as it is.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var empty = new UploadTarget { To = "", Region = "", AccessKey = "", SecretKey = "" };
        File.WriteAllText(path, JsonSerializer.Serialize(empty, FileJson) + Environment.NewLine);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>What's wrong with the settings, or null.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(To) || !Uri.TryCreate(To, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps || address.Host.Length == 0)
            return "\"to\" has to be the bucket's https:// address, such as https://my-bucket.s3.bhs.io.cloud.ovh.net/.";
        if (string.IsNullOrWhiteSpace(AccessKey) || string.IsNullOrWhiteSpace(SecretKey))
            return "\"access-key\" and \"secret-key\" have to be filled in: the S3 keys of a user that can write to the bucket.";
        if (SigningRegion is null)
            return "\"region\" has to be filled in: the address doesn't say it.";
        return null;
    }

    /// <summary>The address, ending with a slash.</summary>
    [JsonIgnore]
    public Uri Address => new(To!.EndsWith('/') ? To! : To + "/");

    /// <summary>The region given, or the one in the address: <c>bhs</c> in <c>my-bucket.s3.bhs.io.cloud.ovh.net</c>.</summary>
    [JsonIgnore]
    public string? SigningRegion
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Region)) return Region.Trim();
            if (string.IsNullOrWhiteSpace(To) || !Uri.TryCreate(To, UriKind.Absolute, out var address)) return null;
            var labels = address.Host.Split('.');
            var s3 = Array.IndexOf(labels, "s3");
            return s3 >= 0 && s3 + 1 < labels.Length - 2 ? labels[s3 + 1] : null;
        }
    }
}
