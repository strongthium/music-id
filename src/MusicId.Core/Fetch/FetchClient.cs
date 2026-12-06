using System.Net;

namespace Strongthium.MusicId.Fetch;

/// <summary>The HTTP client for both servers.</summary>
public static class FetchClient
{
    public const string Project = "https://github.com/strongthium/music-id";

    /// <summary>
    /// Says plainly what's asking (the program, its version and where it comes from, and nothing about the person
    /// running it), never decompresses what it receives (the files are kept as published), and opens no more
    /// connections to a server than <paramref name="connections"/>, plus one for lists.
    /// </summary>
    public static HttpClient Create(int connections, string program = "music-id-fetch")
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = connections + 1,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{program}/{Updater.RunningVersion.ToString(4)} (+{Project})");
        return client;
    }
}
