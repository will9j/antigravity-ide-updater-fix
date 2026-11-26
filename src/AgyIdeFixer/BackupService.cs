using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace AgyIdeFixer;

internal sealed class RecoveryBackup
{
    internal string Root { get; }
    internal string LogPath => Path.Combine(Root, "recovery.log");
    internal RecoveryBackup(string root) => Root = root;
    internal void Log(string message)
    {
        var line = $"[{DateTimeOffset.Now:O}] {message}";
        Console.WriteLine(line);
        File.AppendAllText(LogPath, line + Environment.NewLine, Encoding.UTF8);
    }
}

internal sealed class BackupService(string? profileRoot = null, bool exportRegistry = true)
{
    internal RecoveryBackup Create(string installDir, string settingsPath, ValidatedInstaller installer)
    {
        var normalizedInstallDir = Path.GetFullPath(installDir).TrimEnd('\\', '/');
        var parent = normalizedInstallDir + ".agy-recovery";
        PathSafety.NoReparseAncestors(parent);
        var root = Path.Combine(parent, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        var profile = profileRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var locations = new List<(string Source, string Name)>
        {
            (normalizedInstallDir, "installation"),
            (Path.Combine(profile, "AppData", "Roaming", "Antigravity IDE"), "user-data"),
            (Path.Combine(profile, ".antigravity-ide"), "extensions-and-profile")
        };
        long bytes = installer is null ? 0 : new FileInfo(installer.PackagePath).Length;
        foreach (var location in locations.Where(x => Directory.Exists(x.Source)))
        {
            if (PathSafety.Within(root, location.Source)) throw new IOException("Backup destination cannot be inside a source directory.");
            foreach (var file in EnumerateFiles(location.Source)) bytes = checked(bytes + new FileInfo(file).Length);
        }
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < bytes + 2L * 1024 * 1024 * 1024)
            throw new IOException("Insufficient disk space: full backup size plus 2 GiB installer working space is required.");
        Directory.CreateDirectory(root);
        var backup = new RecoveryBackup(root);
        backup.Log("Starting full backup; backups and staging data are never auto-deleted.");
        var manifest = new List<object>();
        var count = 0;
        try
        {
            foreach (var location in locations.Where(x => Directory.Exists(x.Source)))
            {
                CopyDirectories(location.Source, Path.Combine(root, location.Name));
                foreach (var source in EnumerateFiles(location.Source))
                {
                    var relative = Path.GetRelativePath(location.Source, source);
                    var destination = Path.GetFullPath(Path.Combine(root, location.Name, relative));
                    if (!PathSafety.Within(destination, root)) throw new IOException("Backup path escapes destination root.");
                    var hash = CopyVerified(source, destination);
                    manifest.Add(new { Source = source, Backup = Path.GetRelativePath(root, destination), Sha256 = hash });
                    if (++count % 2000 == 0) backup.Log($"Verified and backed up {count} files.");
                }
            }
            if (File.Exists(settingsPath) && !locations.Any(x => PathSafety.Within(settingsPath, x.Source)))
            {
                var hash = CopyVerified(settingsPath, Path.Combine(root, "explicit-settings.json"));
                manifest.Add(new { Source = settingsPath, Backup = "explicit-settings.json", Sha256 = hash });
            }
            if (OperatingSystem.IsWindows() && exportRegistry) ExportRegistry(root);
            File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new
            {
                InstallDir = normalizedInstallDir, SettingsPath = settingsPath, Installer = installer, Files = manifest,
                Created = DateTimeOffset.Now, State = "backup-complete"
            }, new JsonSerializerOptions { WriteIndented = true }));
            backup.Log($"Full backup complete: {count} files; location: {root}");
            return backup;
        }
        catch (Exception ex) { backup.Log("Backup incomplete; installation was not started: " + ex.Message); throw; }
    }
    private static IEnumerable<string> EnumerateFiles(string directory)
    {
        PathSafety.NoReparseAncestors(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            PathSafety.NoReparseAncestors(entry);
            if (Directory.Exists(entry)) foreach (var file in EnumerateFiles(entry)) yield return file;
            else yield return entry;
        }
    }
    private static void CopyDirectories(string source, string destination)
    {
        PathSafety.NoReparseAncestors(source);
        PathSafety.NoReparseAncestors(destination);
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectories(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
    internal static string CopyVerified(string source, string destination)
    {
        PathSafety.NoReparseAncestors(source);
        PathSafety.NoReparseAncestors(destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(held));
        held.Position = 0;
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { held.CopyTo(output); output.Flush(true); }
        if (hash != PathSafety.HashFile(destination)) throw new IOException($"Backup verification failed: {source}");
        File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        return hash;
    }
    [SupportedOSPlatform("windows")]
    private static void ExportRegistry(string root)
    {
        var keys = new List<string> { @"HKCU\Environment" };
        foreach (var id in IdeEnvironmentScanner.UninstallIds)
            keys.Add(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\" + id);
        using (var classes = Registry.CurrentUser.OpenSubKey(@"Software\Classes"))
            if (classes is not null) keys.AddRange(classes.GetSubKeyNames().Where(name => name.StartsWith("AntigravityIDE", StringComparison.OrdinalIgnoreCase) || name == "antigravity-ide").Select(name => @"HKCU\Software\Classes\" + name));
        keys.Add(@"HKCU\Software\Classes\Applications\Antigravity IDE.exe");
        var index = 0;
        var exported = new List<object>();
        foreach (var key in keys)
        {
            using var exists = Registry.CurrentUser.OpenSubKey(key[5..]);
            if (exists is null) continue;
            var fileName = $"registry-{++index:D3}.reg";
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("export"); info.ArgumentList.Add(key);
            info.ArgumentList.Add(Path.Combine(root, fileName)); info.ArgumentList.Add("/y");
            using var process = Process.Start(info) ?? throw new IOException("Unable to start reg.exe to export installation registry keys.");
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(); throw new IOException("Registry backup timed out."); }
            Task.WaitAll(stdout, stderr);
            if (process.ExitCode != 0) throw new IOException($"Registry backup failed for {key}: {stderr.Result}");
            exported.Add(new { File = fileName, Key = key });
        }
        File.WriteAllText(Path.Combine(root, "registry-index.json"), JsonSerializer.Serialize(exported, new JsonSerializerOptions { WriteIndented = true }));
    }
}
