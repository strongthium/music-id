using System.Runtime.InteropServices;

namespace Strongthium.MusicId;

/// <summary>What the computer has to have for the programs to run, checked before anything else.</summary>
public static class Platform
{
    /// <summary>Why HTTPS won't work here, if it won't. Without an OpenSSL it can use, .NET doesn't throw at the first TLS
    /// connection: it stops the whole program, so this is asked before anything else.</summary>
    public static string? OpenSslProblem()
    {
        if (!OperatingSystem.IsLinux()) return null;
        if (Environment.GetEnvironmentVariable("CLR_OPENSSL_VERSION_OVERRIDE") is { Length: > 0 }) return null;
        if (new[] { "libssl.so.3", "libssl.so.1.1" }.Any(name => NativeLibrary.TryLoad(name, out _))) return null;
        return """
            This needs OpenSSL 3 (libssl.so.3), which .NET uses for HTTPS, and it isn't installed.
            Fedora 45 and later come with OpenSSL 4, which .NET can't use yet. Install OpenSSL 3 beside it:
              sudo dnf install openssl3-libs
            Fedora's own .NET (sudo dnf install dotnet-runtime-10.0) brings it with it.
            """;
    }
}
