using System.Security.Cryptography;
using System.Text;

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
