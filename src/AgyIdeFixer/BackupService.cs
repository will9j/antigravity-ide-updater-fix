using System.Diagnostics;
using System.Globalization;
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

internal sealed record ScannedFile(string FullPath, string RelativePath, long Length);
internal sealed record ScannedLocation(string Source, string Name, IReadOnlyList<string> RelativeDirectories, IReadOnlyList<ScannedFile> Files, long TotalBytes);

internal sealed class BackupService(string? profileRoot = null, bool exportRegistry = true, int progressFileStep = 2000, TimeSpan? progressInterval = null)
{
    internal RecoveryBackup Create(string installDir, string settingsPath, ValidatedInstaller installer)
    {
        var interval = progressInterval ?? TimeSpan.FromSeconds(4);
        var fileStep = Math.Max(1, progressFileStep);
        var normalizedInstallDir = Path.GetFullPath(installDir).TrimEnd('\\', '/');
        var parent = normalizedInstallDir + ".agy-recovery";
        PathSafety.NoReparseAncestors(parent);
        var root = Path.Combine(parent, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
        var profile = profileRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var locations = new List<(string Source, string Name)>
        {
            (normalizedInstallDir, "installation"),
            (Path.Combine(profile, "AppData", "Roaming", "Antigravity IDE"), "user-data"),
            (Path.Combine(profile, ".antigravity-ide"), "extensions-and-profile")
        };

        ConsoleReporter.WriteProgress("Scanning backup sources and calculating required disk space...");
        var scannedLocations = new List<ScannedLocation>();
        long backupBytes = 0;
        var totalFiles = 0;
        foreach (var location in locations.Where(x => Directory.Exists(x.Source)))
        {
            if (PathSafety.Within(root, location.Source)) throw new IOException("Backup destination cannot be inside a source directory.");
            PathSafety.NoReparseAncestors(location.Source);
            ConsoleReporter.WriteProgress($"Scanning [{location.Name}]: {location.Source}");
            var scanned = ScanLocation(location.Source, location.Name, interval);
            scannedLocations.Add(scanned);
            backupBytes = checked(backupBytes + scanned.TotalBytes);
            totalFiles = checked(totalFiles + scanned.Files.Count);
            ConsoleReporter.WriteProgress(string.Create(CultureInfo.InvariantCulture,
                $"Scanned [{location.Name}]: {scanned.Files.Count:N0} files ({ConsoleReporter.FormatBytes(scanned.TotalBytes)})"));
        }

        var includeExplicitSettings = File.Exists(settingsPath) && !locations.Any(x => PathSafety.Within(settingsPath, x.Source));
        if (includeExplicitSettings)
        {
            PathSafety.NoReparseAncestors(settingsPath);
            var settingsLen = new FileInfo(settingsPath).Length;
            backupBytes = checked(backupBytes + settingsLen);
            totalFiles = checked(totalFiles + 1);
        }

        var installerBytes = installer is null ? 0 : new FileInfo(installer.PackagePath).Length;
        var requiredBytes = checked(installerBytes + backupBytes + 2L * 1024 * 1024 * 1024);
        var availableBytes = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        ConsoleReporter.WriteProgress(string.Create(CultureInfo.InvariantCulture,
            $"Backup plan ready: {totalFiles:N0} files ({ConsoleReporter.FormatBytes(backupBytes)}) across {scannedLocations.Count} directory source(s); available disk space {ConsoleReporter.FormatBytes(availableBytes)}, required {ConsoleReporter.FormatBytes(requiredBytes)} (including installer + 2.00 GiB workspace)."));
        if (availableBytes < requiredBytes)
            throw new IOException("Insufficient disk space: full backup size plus 2 GiB installer working space is required.");

        Directory.CreateDirectory(root);
        var backup = new RecoveryBackup(root);
        backup.Log(string.Create(CultureInfo.InvariantCulture,
            $"Starting full backup of {totalFiles:N0} files ({ConsoleReporter.FormatBytes(backupBytes)}) to {root}; backups and staging data are never auto-deleted."));
        var manifest = new List<object>();
        var count = 0;
        long completedBytes = 0;
        var progressTimer = Stopwatch.StartNew();
        try
        {
            foreach (var scanned in scannedLocations)
            {
                backup.Log(string.Create(CultureInfo.InvariantCulture,
                    $"Backing up [{scanned.Name}] ({scanned.Files.Count:N0} files, {ConsoleReporter.FormatBytes(scanned.TotalBytes)})..."));
                var locationDestRoot = Path.Combine(root, scanned.Name);
                Directory.CreateDirectory(locationDestRoot);
                foreach (var relDir in scanned.RelativeDirectories)
                {
                    PathSafety.NoReparseLeaf(Path.Combine(scanned.Source, relDir));
                    var destDir = Path.GetFullPath(Path.Combine(locationDestRoot, relDir));
                    if (!PathSafety.Within(destDir, root)) throw new IOException("Backup path escapes destination root.");
                    Directory.CreateDirectory(destDir);
                }
                foreach (var file in scanned.Files)
                {
                    var destination = Path.GetFullPath(Path.Combine(locationDestRoot, file.RelativePath));
                    if (!PathSafety.Within(destination, root)) throw new IOException("Backup path escapes destination root.");
                    var (hash, copiedLen) = CopyVerifiedPrechecked(file.FullPath, destination);
                    manifest.Add(new { Source = file.FullPath, Backup = Path.GetRelativePath(root, destination), Sha256 = hash });
                    count++;
                    completedBytes = checked(completedBytes + copiedLen);
                    if (count % fileStep == 0 || progressTimer.Elapsed >= interval)
                    {
                        var pct = totalFiles == 0 ? 100.0 : count * 100.0 / totalFiles;
                        backup.Log(string.Create(CultureInfo.InvariantCulture,
                            $"Verified and backed up {count:N0} / {totalFiles:N0} files ({pct:F1}%, {ConsoleReporter.FormatBytes(completedBytes)} / {ConsoleReporter.FormatBytes(backupBytes)}) [{scanned.Name}]"));
                        progressTimer.Restart();
                    }
                }
            }
            if (includeExplicitSettings)
            {
                var explicitDest = Path.Combine(root, "explicit-settings.json");
                var hash = CopyVerified(settingsPath, explicitDest);
                var copiedLen = new FileInfo(explicitDest).Length;
                manifest.Add(new { Source = settingsPath, Backup = "explicit-settings.json", Sha256 = hash });
                count++;
                completedBytes = checked(completedBytes + copiedLen);
            }
            if (OperatingSystem.IsWindows() && exportRegistry)
            {
                backup.Log("Exporting related HKCU registry keys...");
                var exportedCount = ExportRegistry(root);
                backup.Log(string.Create(CultureInfo.InvariantCulture, $"Exported {exportedCount:N0} registry key(s)."));
            }
            File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new
            {
                InstallDir = normalizedInstallDir, SettingsPath = settingsPath, Installer = installer, Files = manifest,
                Created = DateTimeOffset.Now, State = "backup-complete", FormatVersion = 2, RecoveryMode = "full"
            }, new JsonSerializerOptions { WriteIndented = true }));
            backup.Log(string.Create(CultureInfo.InvariantCulture,
                $"Full backup complete: {count:N0} / {totalFiles:N0} files ({ConsoleReporter.FormatBytes(completedBytes)}); location: {root}"));
            return backup;
        }
        catch (Exception ex) { backup.Log("Backup incomplete; installation was not started: " + ex.Message); throw; }
    }

    internal RecoveryBackup CreateRecords(string installDir, string settingsPath, ValidatedInstaller installer)
    {
        var normalized = WindowsInstallationDiscovery.NormalizeRoot(installDir);
        var parent = normalized + ".agy-recovery";
        PathSafety.NoReparseAncestors(parent);
        var root = Path.Combine(parent, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N"));
        var profile = profileRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var source in new[] { normalized, Path.Combine(profile, "AppData", "Roaming", "Antigravity IDE"), Path.Combine(profile, ".antigravity-ide") }.Where(Directory.Exists))
        {
            if (PathSafety.Within(root, source)) throw new IOException("Recovery records cannot be inside a source directory.");
            CheckLinksOnly(source, progressInterval ?? TimeSpan.FromSeconds(4));
        }
        var settingsBytes = 0L;
        if (File.Exists(settingsPath)) { PathSafety.NoReparseAncestors(settingsPath); settingsBytes = new FileInfo(settingsPath).Length; }
        var required = checked(new FileInfo(installer.PackagePath).Length + settingsBytes + 2L * 1024 * 1024 * 1024);
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < required)
            throw new IOException("Insufficient disk space: installer, settings snapshot and 2 GiB working space are required.");
        Directory.CreateDirectory(root);
        var recovery = new RecoveryBackup(root);
        recovery.Log("Full data backup SKIPPED. IDE, user data and extensions are not copied; a full restore is unavailable.");
        var files = new List<object>();
        try
        {
            if (File.Exists(settingsPath))
            {
                var hash = CopyVerified(settingsPath, Path.Combine(root, "settings-before.json"));
                files.Add(new { Source = settingsPath, Backup = "settings-before.json", Sha256 = hash });
            }
            if (OperatingSystem.IsWindows() && exportRegistry)
                recovery.Log($"Saved {ExportRegistry(root)} related HKCU registry snapshot(s).");
            File.WriteAllText(Path.Combine(root, "manifest.json"), JsonSerializer.Serialize(new
            {
                InstallDir = normalized, SettingsPath = settingsPath, Installer = installer, Files = files,
                Created = DateTimeOffset.Now, State = "recovery-ready", FormatVersion = 2, RecoveryMode = "records-only"
            }, new JsonSerializerOptions { WriteIndented = true }));
            recovery.Log($"Settings/registry snapshots and operation records ready at {root}; no full backup was created.");
            return recovery;
        }
        catch (Exception ex) { recovery.Log("Recovery records incomplete; installation was not started: " + ex.Message); throw; }
    }

    private static void CheckLinksOnly(string source, TimeSpan interval)
    {
        PathSafety.NoReparseAncestors(source);
        ConsoleReporter.WriteProgress($"Checking filesystem links (metadata only, no copying/hashing): {source}");
        var stack = new Stack<DirectoryInfo>(); stack.Push(new DirectoryInfo(source));
        var timer = Stopwatch.StartNew(); long entries = 0;
        while (stack.TryPop(out var directory))
        {
            PathSafety.NoReparseAncestors(directory.FullName);
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Refusing operation through reparse point / symlink: {entry.FullName}");
                if (entry is DirectoryInfo child) stack.Push(child);
                entries++;
                if (timer.Elapsed >= interval)
                {
                    ConsoleReporter.WriteProgress($"Filesystem link check: {entries:N0} entries checked (metadata only).");
                    timer.Restart();
                }
            }
        }
    }

    private static ScannedLocation ScanLocation(string rootDir, string name, TimeSpan progressInterval)
    {
        var relativeDirs = new List<string>();
        var files = new List<ScannedFile>();
        long totalBytes = 0;
        var timer = Stopwatch.StartNew();
        var stack = new Stack<DirectoryInfo>();
        var rootInfo = new DirectoryInfo(rootDir);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Refusing operation through reparse point / symlink: {rootInfo.FullName}");
        stack.Push(rootInfo);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            var subDirs = new List<DirectoryInfo>();
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Refusing operation through reparse point / symlink: {entry.FullName}");
                if (entry is DirectoryInfo dir)
                {
                    relativeDirs.Add(Path.GetRelativePath(rootDir, dir.FullName));
                    subDirs.Add(dir);
                }
                else if (entry is FileInfo file)
                {
                    var len = file.Length;
                    totalBytes = checked(totalBytes + len);
                    files.Add(new ScannedFile(file.FullName, Path.GetRelativePath(rootDir, file.FullName), len));
                    if (timer.Elapsed >= progressInterval)
                    {
                        ConsoleReporter.WriteProgress(string.Create(CultureInfo.InvariantCulture,
                            $"Scanning [{name}]... {files.Count:N0} files ({ConsoleReporter.FormatBytes(totalBytes)}) found so far"));
                        timer.Restart();
                    }
                }
            }
            for (var i = subDirs.Count - 1; i >= 0; i--) stack.Push(subDirs[i]);
        }
        return new ScannedLocation(rootDir, name, relativeDirs, files, totalBytes);
    }

    private static (string Hash, long Length) CopyVerifiedPrechecked(string source, string destination)
    {
        PathSafety.NoReparseLeaf(source);
        if (File.Exists(destination) || Directory.Exists(destination)) PathSafety.NoReparseLeaf(destination);
        using var held = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(held));
        var length = held.Length;
        held.Position = 0;
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { held.CopyTo(output); output.Flush(true); }
        if (hash != PathSafety.HashFile(destination)) throw new IOException($"Backup verification failed: {source}");
        File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        return (hash, length);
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
    private static int ExportRegistry(string root)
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
        return exported.Count;
    }
}
