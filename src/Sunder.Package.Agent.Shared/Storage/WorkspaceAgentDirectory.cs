using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sunder.Package.Agent.Shared.Storage;

// This is configuration belonging to the desktop workspace, including when
// the execution target runs in a container. Only direct children are accepted.
internal sealed class WorkspaceAgentDirectory : IDisposable
{
    private readonly List<SafeFileHandle> _parents = [];
    private readonly string _directory;
    private int Parent => _parents[^1].DangerousGetHandle().ToInt32();
    private static bool Darwin => OperatingSystem.IsMacOS();
    private static bool Arm => RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    private static int NoFollow => Darwin ? 0x100 : Arm ? 1 << 15 : 1 << 17;
    private static int DirectoryFlag => Darwin ? 0x100000 : Arm ? 1 << 14 : 1 << 16;
    private static int Cloexec => Darwin ? 0x1000000 : 0x80000;

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static string Prefix(string workspace, string pathId, string hostPath)
        => $"workspace:{workspace}:{Digest(Encoding.UTF8.GetBytes(pathId + "\n" + hostPath))[..24]}/";

    internal static bool ValidSlug(string slug) => slug.Length is >= 1 and <= 64 && char.IsAsciiLetterOrDigit(slug[0])
        && slug.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_')
        && slug is not ("con" or "aux" or "prn" or "nul")
        && !(slug.Length == 4 && slug[..3] is "com" or "lpt" && char.IsAsciiDigit(slug[3]));

    internal WorkspaceAgentDirectory(string root, bool create, bool subagents = false)
    {
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.Arm64 or Architecture.X64))
            throw new PlatformNotSupportedException();
        var path = Path.GetFullPath(root);
        var folder = subagents ? "subagents" : "agents";
        _directory = Path.Combine(path, ".sunder", folder);
        try
        {
            var prefix = Path.GetPathRoot(path)!;
            Pin(prefix, false);
            foreach (var part in path[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
                Pin(part, false);
            try
            {
                Pin(".sunder", create);
                Pin(folder, create);
            }
            catch (DirectoryNotFoundException) when (!create)
            {
                throw new FileNotFoundException("The workspace does not have an agents directory.");
            }
        }
        catch { Dispose(); throw; }
    }

    private string _path = "";
    private void Pin(string part, bool create)
    {
        _path = Path.Combine(_path, part);
        if (OperatingSystem.IsWindows())
        {
            if (create) Directory.CreateDirectory(_path);
            // Deny delete sharing to retain each ancestor while operating on
            // its child. Open the reparse point itself and reject it.
            _parents.Add(WindowsHandle(_path, true));
            return;
        }
        var parent = _parents.Count == 0 ? -1 : Parent;
        if (create && MkdirAt(parent, part, 0x1c0) < 0 && Marshal.GetLastPInvokeError() != 17)
            throw new IOException("Cannot create the workspace agent directory.");
        _parents.Add(UnixHandle(parent, part, DirectoryFlag));
    }

    internal IEnumerable<string> Names()
    {
        if (OperatingSystem.IsWindows())
            return Directory.EnumerateFileSystemEntries(_directory).Take(257).Select(file => Path.GetFileName(file));

        // Enumerate through the retained directory, even if a checkout swaps
        // its .sunder entry while the editor is refreshing.
        using var copy = UnixHandle(Parent, ".", DirectoryFlag);
        var intelMac = Darwin && !Arm;
        var directory = intelMac ? OpenDirIntelMac(copy) : OpenDir(copy);
        if (directory == 0) throw new IOException("Cannot list workspace agents.");
        copy.SetHandleAsInvalid(); // fdopendir owns this descriptor.
        try
        {
            var names = new List<string>();
            while (names.Count <= 256)
            {
                var entry = intelMac ? ReadDirIntelMac(directory) : ReadDir(directory);
                if (entry == 0)
                {
                    if (Marshal.GetLastPInvokeError() != 0) throw new IOException("Cannot list workspace agents.");
                    break;
                }
                var name = Marshal.PtrToStringUTF8(entry + (Darwin ? 21 : 19));
                if (name is not (null or "." or "..")) names.Add(name);
            }
            return names;
        }
        finally { CloseDir(directory); }
    }

    internal void CheckEntry(string name, bool create = false)
    {
        var names = Names().ToArray();
        if (names.Length > (create ? 255 : 256)
            || names.Count(n => n.EndsWith(".json", StringComparison.Ordinal)) > (create ? 31 : 32)
            || names.Contains(name, StringComparer.Ordinal) == create)
            throw new InvalidDataException();
    }

    internal byte[] Read(string name) => Read(name, out _);

    internal byte[] Read(string name, out DateTimeOffset modified)
    {
        using var handle = OperatingSystem.IsWindows() ? WindowsHandle(Path.Combine(_directory, name), false)
            : UnixHandle(Parent, name, Darwin ? 4 : 0x800); // O_NONBLOCK: never wait on a pipe.
        VerifyFile(handle);
        modified = File.GetLastWriteTimeUtc(handle);
        using var stream = new FileStream(handle, FileAccess.Read);
        var length = stream.Length;
        if (length is <= 0 or > 65536) throw new InvalidDataException("Expected 1–65536 bytes.");
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("Agent file changed while reading.");
        return bytes;
    }

    internal void Write(string name, byte[] bytes, bool create, byte[]? original = null)
    {
        // Replace a directory entry, never truncate a linked or shared file.
        var temporary = $".agent-{Guid.NewGuid():N}.tmp";
        var path = Path.Combine(_directory, temporary);
        using var handle = OperatingSystem.IsWindows()
            ? File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            : UnixHandle(Parent, temporary, 1 | (Darwin ? 0xa00 : 0xc0));
        try
        {
            using (var stream = new FileStream(handle, FileAccess.Write)) stream.Write(bytes);
            // Staging and revoking prior grants may have taken time. Recheck
            // the file in the retained directory immediately before replacement.
            if (original is not null && !Read(name).AsSpan().SequenceEqual(original))
                throw new IOException("The workspace agent changed during save.");
            if (OperatingSystem.IsWindows()) File.Move(path, Path.Combine(_directory, name), overwrite: !create);
            else if (create)
            {
                if (LinkAt(Parent, temporary, Parent, name, 0) < 0) throw new IOException("Cannot create agent.");
                Delete(temporary);
            }
            else if (RenameAt(Parent, temporary, Parent, name) < 0) throw new IOException("Cannot replace agent.");
        }
        catch
        {
            handle.Dispose();
            try { Delete(temporary); } catch (IOException) { }
            throw;
        }
    }

    internal void Delete(string name)
    {
        if (OperatingSystem.IsWindows()) File.Delete(Path.Combine(_directory, name));
        else if (UnlinkAt(Parent, name, 0) < 0) throw new IOException("Cannot delete agent.");
    }

    public void Dispose()
    {
        foreach (var handle in _parents) handle.Dispose();
    }

    private static SafeFileHandle WindowsHandle(string path, bool directory)
    {
        var handle = CreateFile(path, directory ? 0x80u : 0x80000000u, directory ? 3u : 1u, 0, 3, 0x02200000, 0);
        if (directory && handle.IsInvalid && Marshal.GetLastPInvokeError() is 2 or 3)
            throw new DirectoryNotFoundException();
        if (handle.IsInvalid) throw new IOException("Cannot open workspace agent path.");
        try
        {
            var attributes = File.GetAttributes(handle);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
                throw new IOException("Unexpected link or directory.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static SafeFileHandle UnixHandle(int parent, string name, int flags)
    {
        flags |= Cloexec | NoFollow;
        // On Apple ARM64 openat's variadic mode occupies the first stack slot.
        var fd = Darwin && Arm ? AppleOpenAt(parent, name, flags, 0, 0, 0, 0, 0, 0x180)
            : OpenAt(parent, name, flags, 0x180);
        if (fd < 0 && (flags & DirectoryFlag) != 0 && Marshal.GetLastPInvokeError() == 2)
            throw new DirectoryNotFoundException();
        if (fd < 0) throw new IOException("Cannot open workspace agent path without following links.");
        return new SafeFileHandle(fd, true);
    }

    private static void VerifyFile(SafeFileHandle handle)
    {
        // Match the supported stat layouts used by Local Execution. Reject
        // special files and multiple names for the same file before reading.
        var buffer = Marshal.AllocHGlobal(512);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!FileInformation(handle, buffer) || Marshal.ReadInt32(buffer, 40) != 1)
                    throw new IOException("Expected a single workspace agent file.");
                return;
            }
            var stat = Darwin && !Arm ? StatIntelMac(handle, buffer) : Stat(handle, buffer);
            if (stat != 0) throw new IOException("Cannot inspect workspace agent.");
            var mode = Marshal.ReadInt16(buffer, Darwin ? 4 : Arm ? 16 : 24);
            var links = Darwin ? Marshal.ReadInt16(buffer, 6)
                : Arm ? Marshal.ReadInt32(buffer, 20) : Marshal.ReadInt64(buffer, 16);
            if ((mode & 0xf000) != 0x8000 || links != 1)
                throw new IOException("Expected a regular, unlinked workspace agent file.");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("libc", EntryPoint = "fstat")]
    private static extern int Stat(SafeFileHandle handle, nint buffer);
    [DllImport("libc", EntryPoint = "fdopendir")]
    private static extern nint OpenDir(SafeFileHandle handle);
    [DllImport("libc", EntryPoint = "fdopendir$INODE64")]
    private static extern nint OpenDirIntelMac(SafeFileHandle handle);
    [DllImport("libc", EntryPoint = "readdir", SetLastError = true)]
    private static extern nint ReadDir(nint directory);
    [DllImport("libc", EntryPoint = "readdir$INODE64", SetLastError = true)]
    private static extern nint ReadDirIntelMac(nint directory);
    [DllImport("libc", EntryPoint = "closedir")]
    private static extern int CloseDir(nint directory);
    [DllImport("libc", EntryPoint = "fstat$INODE64")]
    private static extern int StatIntelMac(SafeFileHandle handle, nint buffer);
    [DllImport("kernel32", EntryPoint = "GetFileInformationByHandle")]
    private static extern bool FileInformation(SafeFileHandle handle, nint buffer);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int parent, string name, int flags, int mode);
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int AppleOpenAt(int parent, string name, int flags, nint a, nint b, nint c, nint d, nint e, int mode);
    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(int parent, string name, int mode);
    [DllImport("libc", EntryPoint = "renameat")]
    private static extern int RenameAt(int parent, string name, int target, string destination);
    [DllImport("libc", EntryPoint = "linkat")]
    private static extern int LinkAt(int parent, string name, int target, string destination, int flags);
    [DllImport("libc", EntryPoint = "unlinkat")]
    private static extern int UnlinkAt(int parent, string name, int flags);
    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
}
