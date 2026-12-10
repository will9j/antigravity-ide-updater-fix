using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace AgyIdeFixer;

internal static class PathSafety
{
    internal static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
    internal static bool Within(string path, string root) => Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    internal static void NoReparseLeaf(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing operation through reparse point / symlink: {path}");
    }
    internal static void NoReparseAncestors(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Refusing operation through reparse point / symlink: {current}");
            current = Path.GetDirectoryName(current);
        }
    }

    // Resolve drive-letter aliases (including SUBST) before treating two installs as separate.
    internal static string PhysicalDirectory(string path)
    {
        NoReparseAncestors(path);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        using var handle = CreateFile(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"Cannot resolve the installation directory: {path}");
        var buffer = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 1);
        if (length == 0 || length >= buffer.Capacity) throw new IOException($"Cannot resolve the installation volume: {path}");
        return buffer.ToString().TrimEnd('\\');
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint sharing, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
}

internal sealed class InstallationLock : IDisposable
{
    private readonly Mutex mutex;
    private InstallationLock(Mutex mutex) => this.mutex = mutex;
    internal static InstallationLock Acquire(string installDir)
    {
        var normalized = Path.GetFullPath(installDir).TrimEnd('\\', '/').ToUpperInvariant();
        var name = "Local\\agy-ide-fixer-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        var mutex = new Mutex(false, name);
        bool acquired;
        try { acquired = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) { mutex.Dispose(); throw new IOException("Another recovery operation is already running for this installation directory."); }
        return new InstallationLock(mutex);
    }
    public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
}
