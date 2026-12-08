using System.Runtime.InteropServices;

namespace Strongthium.MusicId.AcoustId;

/// <summary>A second name for a file that's already there, on the same drive: it takes no room and no time to make.</summary>
internal static partial class HardLink
{
    /// <summary>Makes <paramref name="link"/> a second name for <paramref name="existing"/>. False when it can't be
    /// made, such as when they're on different drives or the file system has no hard links: copy instead.</summary>
    public static bool TryCreate(string link, string existing)
    {
        if (File.Exists(link)) File.Delete(link);
        try
        {
            return OperatingSystem.IsWindows()
                ? CreateHardLinkW(Path.GetFullPath(link), Path.GetFullPath(existing), IntPtr.Zero)
                : LinkPosix(Path.GetFullPath(existing), Path.GetFullPath(link)) == 0;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string link, string existing, IntPtr security);

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int LinkPosix(string existing, string link);
}
