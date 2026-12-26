using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Arkive.Core.Mods;

// A volume-local file ID identifies multiple names for the same file. Reparse
// points (including volume mounts) are never followed by the inventory walk.
internal sealed class StorageDirectoryReader
{
    private readonly byte[] buffer = new byte[64 * 1024];
    private const int FileIdBothDirectoryInfo = 10;
    private const int NoMoreFiles = 18;
    private const uint ListDirectory = 1, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, FileShare share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle folder, int kind, [Out] byte[] data, int length);

    internal readonly record struct Entry(string? Directory, long Bytes, ulong Id, bool Skipped = false);

    internal IEnumerable<Entry> Read(string path, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            using var handle = OpenDirectory(path, ListDirectory, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                var started = false;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!GetFileInformationByHandleEx(handle, FileIdBothDirectoryInfo, buffer, buffer.Length))
                    {
                        if (Marshal.GetLastPInvokeError() == NoMoreFiles) yield break;
                        // Some file systems do not support this information class. Don't double
                        // count a directory if the error occurred after delivering the first batch.
                        if (started) throw new IOException("Directory changed while measuring storage.");
                        break;
                    }
                    started = true;
                    var offset = 0;
                    do
                    {
                        var entry = Decode(buffer.AsSpan(offset), out var next);
                        if (entry.HasValue) yield return entry.Value;
                        if (next == 0) break;
                        offset += next;
                    } while (offset < buffer.Length);
                }
            }
        }

        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) yield return new(null, 0, 0, true);
            else if (item is DirectoryInfo child) yield return new(child.Name, 0, 0);
            else
            {
                Entry file;
                try
                {
                    var identity = ArkiveSupersededBuildCleanup.FileId(item.FullName);
                    file = new(null, ((FileInfo)item).Length, identity is { } id ? ((ulong)id.High << 32) | id.Low : 0);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    file = new(null, 0, 0, true);
                }
                yield return file;
            }
        }
    }

    // FILE_ID_BOTH_DIR_INFO, including padding before the 64-bit file ID.
    // Only directory names are needed; regular files require no path or handle.
    private static Entry? Decode(ReadOnlySpan<byte> data, out int next)
    {
        const int nameStart = 104;
        if (data.Length < nameStart) throw new IOException("Incomplete directory record.");
        next = BinaryPrimitives.ReadInt32LittleEndian(data);
        var nameBytes = BinaryPrimitives.ReadInt32LittleEndian(data[60..]);
        var length = next == 0 ? data.Length : next;
        if (length < nameStart || length > data.Length || nameBytes < 2 ||
            nameBytes > length - nameStart || (nameBytes & 1) != 0)
            throw new IOException("Invalid directory record.");
        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(data[56..]);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return new(null, 0, 0, true);
        if ((attributes & FileAttributes.Directory) != 0)
        {
            var name = MemoryMarshal.Cast<byte, char>(data.Slice(nameStart, nameBytes));
            if (name is "." or "..") return null;
            return new(name.ToString(), 0, 0);
        }
        return new(null, BinaryPrimitives.ReadInt64LittleEndian(data[40..]),
            BinaryPrimitives.ReadUInt64LittleEndian(data[96..]));
    }
}
