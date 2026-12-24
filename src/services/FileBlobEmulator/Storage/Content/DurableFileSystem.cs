using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FileBlobEmulator.Storage.Content;

/// <summary>File operations that are on stable storage when they return.</summary>
internal static class DurableFileSystem
{
    /// <summary>Renames within one volume, then flushes the target directory so the new name survives a crash.</summary>
    public static void Move(string source, string target)
    {
        File.Move(source, target, overwrite: false);
        FlushDirectory(Path.GetDirectoryName(target)!);
    }

    /// <summary>Creates a file that must not exist yet, with its content and name flushed.</summary>
    public static void CreateText(string path, string content)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }

        Move(temporary, path);
    }

    /// <summary>
    /// Flushes directory entries. .NET cannot open a directory handle, so this calls libc.
    /// Windows has no equivalent call, NTFS journals the rename itself.
    /// </summary>
    public static void FlushDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            return;

        var descriptor = Open(path, 0);
        if (descriptor < 0)
            throw new IOException($"Cannot open directory '{path}' to flush it.", new Win32Exception(Marshal.GetLastPInvokeError()));

        try
        {
            if (Fsync(descriptor) != 0)
                throw new IOException($"Cannot flush directory '{path}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA2101:Specify marshaling for P/Invoke string arguments",
        Justification = "The path is marshalled as UTF-8, which is what Unix file systems expect. The rule only knows UTF-16.")]
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
}
