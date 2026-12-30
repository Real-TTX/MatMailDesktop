using System.Runtime.InteropServices;

namespace MatMailDesktop.Core.Business;

/// <summary>What .NET does not know about files on a Mac.</summary>
public static partial class MacFile
{
    // struct stat of macOS (64-bit inodes): st_flags lies behind st_blksize.
    private const int StatSize = 144, FlagsOffset = 116;
    private const uint Dataless = 0x40000000;

    [LibraryImport("libc", EntryPoint = "lstat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int GetStatus(string path, Span<byte> status);

    [LibraryImport("libc", EntryPoint = "setxattr", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetAttribute(string path, string name, ReadOnlySpan<byte> value, nint size, uint position, int options);

    /// <summary>The file came from the internet: macOS asks before it runs anything of it.</summary>
    public static void Quarantine(string path)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var value = System.Text.Encoding.ASCII.GetBytes($"0081;{DateTimeOffset.UtcNow.ToUnixTimeSeconds():x};MatMail;");
        _ = SetAttribute(path, "com.apple.quarantine", value, value.Length, 0, 0);
    }

    /// <summary>iCloud Drive and other file providers: the name is here, the content is not.</summary>
    public static bool IsInCloud(string path)
    {
        Span<byte> status = stackalloc byte[StatSize];
        return GetStatus(path, status) == 0 && (MemoryMarshal.Read<uint>(status[FlagsOffset..]) & Dataless) != 0;
    }
}
