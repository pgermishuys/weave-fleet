using System.Runtime.InteropServices;

namespace WeaveFleet.Application.Sessions.Files;

/// <summary>
/// Spots a named pipe, device or socket in a session's folder. Opening a named pipe waits until something else opens
/// the other end, so reading one in the Files tab, or walking over one while finding text, would never answer.
/// Asks .NET's own <c>libSystem.Native</c> (the same <c>SystemNative_Stat</c> the BCL uses), whose mode bits are the
/// same on every OS. Anything it can't tell, and every file on Windows, counts as a normal file.
/// </summary>
internal static partial class NonRegularFile
{
    private const int StatBufferBytes = 256;
    private const int TypeMask = 0xF000;
    private const int Directory = 0x4000;
    private const int Regular = 0x8000;

    [LibraryImport("libSystem.Native", EntryPoint = "SystemNative_Stat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeStat(string path, Span<byte> output);

    /// <summary>True when <paramref name="path"/> exists and is a named pipe, device or socket (following links).</summary>
    public static bool Is(string path)
    {
        if (OperatingSystem.IsWindows())
            return false;
        try
        {
            Span<byte> buffer = stackalloc byte[StatBufferBytes];
            buffer.Clear();
            if (NativeStat(path, buffer) != 0)
                return false;
            // FileStatus starts with Flags (int) then Mode (int).
            var type = MemoryMarshal.Read<int>(buffer[sizeof(int)..]) & TypeMask;
            return type != Regular && type != Directory;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }
}
