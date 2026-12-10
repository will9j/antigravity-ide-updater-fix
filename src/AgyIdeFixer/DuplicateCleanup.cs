using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace AgyIdeFixer;

internal sealed record UserPathSnapshot(string? Value, RegistryValueKind Kind);

internal static class WindowsUserPath
{
    internal static UserPathSnapshot Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var key = Registry.CurrentUser.OpenSubKey("Environment");
        return Read(key);
    }

    internal static void Write(UserPathSnapshot expected, UserPathSnapshot replacement)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true) ?? throw new IOException("User Environment key is unavailable.");
        if (Read(key) != expected) throw new IOException("User PATH changed during cleanup.");
        key.SetValue("Path", replacement.Value ?? throw new IOException("Missing replacement PATH."), replacement.Kind);
        // Refresh Explorer's environment for new shells. Existing processes retain their own copy.
        _ = SendMessageTimeout(new IntPtr(0xffff), 0x001a, IntPtr.Zero, "Environment", 2, 1000, out _);
    }

    [SupportedOSPlatform("windows")]
    private static UserPathSnapshot Read(RegistryKey? key)
    {
        var value = key?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null) return new(null, RegistryValueKind.None);
        var kind = key!.GetValueKind("Path");
        if (value is not string text || kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
            throw new IOException("Unexpected user PATH registry type.");
        return new(text, kind);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);
}

internal static class DuplicateCleanup
{
    private sealed record CopyFile(string RelativePath, long Length, string Hash);
    private sealed record CopyTree(IReadOnlyList<CopyFile> Files, IReadOnlyList<string> Directories);

    internal static bool Offer(string retained, VerifiedRepair repair, CliOptions options, RepairServices services)
    {
        if (options.Yes || options.DryRun || options.LaunchAfter || !services.Interaction.CanPrompt) return true;
        try
        {
            var metadata = IdeEnvironmentScanner.ReadMetadata(retained);
            if (metadata?.Commit is not { Length: > 0 }) return true;
            var candidates = repair.Before.OtherInstallations.Where(previous =>
                previous.MainExecutable.Exists && previous.Product.Exists &&
                !previous.StagedMainExecutable.Exists && !previous.StagedProduct.Exists &&
                IdeEnvironmentScanner.ReadMetadata(previous.Directory) == metadata).ToArray();
            if (candidates.Length == 0) return true;

            var environment = services.InstallationEnvironment;
            var references = environment.ReadCleanupEntries();
            var eligible = candidates.Where(candidate => References(references, candidate.Directory) is null).ToArray();
            if (eligible.Length == 0) return true;
            Console.WriteLine($"Keep: {retained} (IDE {metadata.IdeVersion})");
            for (var i = 0; i < eligible.Length; i++) Console.WriteLine($"  {i + 1}. {eligible[i].Directory} (IDE {metadata.IdeVersion})");
            var answer = services.Interaction.ReadLine("Select one duplicate to inspect for permanent removal, or Enter to keep all: ");
            if (string.IsNullOrWhiteSpace(answer)) return true;
            if (!int.TryParse(answer, out var choice) || choice < 1 || choice > eligible.Length)
                throw new IOException("Invalid duplicate selection.");

            var selected = eligible[choice - 1];
            var duplicate = WindowsInstallationDiscovery.NormalizeRoot(selected.Directory);
            if (new DriveInfo(Path.GetPathRoot(duplicate)!).DriveType != DriveType.Fixed ||
                PathSafety.Same(retained, duplicate) || PathSafety.Within(retained, duplicate) || PathSafety.Within(duplicate, retained) ||
                PathSafety.Same(duplicate, repair.Backup.Root) || PathSafety.Within(repair.Backup.Root, duplicate))
                throw new IOException("The duplicate must be a separate installation on a fixed local drive.");
            var physicalDuplicate = PathSafety.PhysicalDirectory(duplicate);
            var physicalRetained = PathSafety.PhysicalDirectory(retained);
            var physicalRecovery = PathSafety.PhysicalDirectory(repair.Backup.Root);
            if (Overlaps(physicalDuplicate, physicalRetained) || Overlaps(physicalDuplicate, physicalRecovery))
                throw new IOException("The duplicate aliases the retained installation or its recovery directory.");

            using var secondaryLock = InstallationLock.Acquire(duplicate);
            VerifyState(retained, duplicate, repair, services);
            if (InstallationPlacement.ReadRoot(duplicate) != selected || IdeEnvironmentScanner.ReadMetadata(duplicate) != metadata ||
                services.VerifyInstallation(duplicate).Count != 0)
                throw new IOException("The duplicate no longer matches the installation recorded during repair.");
            ConsoleReporter.WriteProgress($"Comparing files in {duplicate} with the retained installation...");
            var tree = ReadTree(duplicate);
            VerifyCopy(retained, tree);
            var originalPath = environment.ReadUserPath();
            var updatedPath = WithoutBin(originalPath, duplicate);
            var machinePath = environment.ReadMachinePath()?.Split(';') ?? [];
            if (machinePath.Any(entry => PointsInto(entry, duplicate)))
                throw new IOException("Machine PATH still refers to the duplicate.");
            var otherUserPaths = updatedPath.Value?.Split(';') ?? [];
            if (otherUserPaths.Any(entry => PointsInto(entry, duplicate)))
                throw new IOException("Another user PATH entry still refers to the duplicate.");

            Console.WriteLine($"Keep: {retained} (IDE {metadata.IdeVersion})");
            Console.WriteLine($"Permanently remove after isolation checks: {duplicate} ({ConsoleReporter.FormatBytes(tree.Files.Sum(file => file.Length))})");
            if (!string.Equals(services.Interaction.ReadLine($"Type DELETE {duplicate} to confirm, or Enter to keep it: "),
                $"DELETE {duplicate}", StringComparison.OrdinalIgnoreCase)) return true;
            VerifyState(retained, duplicate, repair, services);
            if (InstallationPlacement.ReadRoot(duplicate) != selected || environment.ReadUserPath() != originalPath ||
                (environment.ReadMachinePath()?.Split(';') ?? []).Any(entry => PointsInto(entry, duplicate)))
                throw new IOException("The installation or PATH changed after confirmation.");
            Remove(retained, duplicate, tree, originalPath, updatedPath, repair, services);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Duplicate cleanup: {ex.Message} Repair remains verified; recovery data is retained.");
            return false;
        }
    }

    private static bool Overlaps(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase) ||
        b.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase);

    private static void VerifyState(string retained, string duplicate, VerifiedRepair repair, RepairServices services, string? isolated = null)
    {
        var environment = services.InstallationEnvironment;
        var registryIssues = InstallationPlacement.RegistryIssues(environment.ReadRegistry(), retained, repair.Installer.Version.ToString());
        if (registryIssues.Count != 0) throw new IOException(registryIssues[0]);
        var inventory = environment.ReadCleanupEntries();
        foreach (var root in isolated is null ? new[] { duplicate } : new[] { duplicate, isolated })
        {
            var reference = References(inventory, root);
            if (reference is not null) throw new IOException($"{reference} still points into {root}.");
        }
        var processes = services.Host.GetProcesses();
        foreach (var root in new[] { retained, duplicate, isolated }.OfType<string>())
        {
            if (ProcessDiscovery.MatchIde(processes, root).Count != 0 ||
                ProcessDiscovery.MatchSetups(processes, root, [repair.Installer.PackagePath]).Count != 0 ||
                processes.Any(p => p.ExecutablePath is { } path &&
                    Path.GetFileName(path).StartsWith("AntigravitySetup-", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("An Antigravity IDE or setup process is active.");
        }
        if (services.VerifyInstallation(retained).Count != 0 ||
            !Version.TryParse(IdeEnvironmentScanner.ReadMetadata(retained)?.IdeVersion, out var installed) ||
            InstallerValidator.Normalize(installed) != repair.Installer.Version ||
            IdeEnvironmentScanner.IsLegacyUpdater(retained) ||
            IdeEnvironmentScanner.InspectStagedUpdate(retained).State != StagingState.None)
            throw new IOException("The retained installation no longer passes repair checks.");
    }

    private static string? References(InstallationInventory inventory, string root)
    {
        foreach (var registration in inventory.Registrations)
            if (PointsInto(registration.Location, root) || PointsInto(registration.Uninstaller, root))
                return registration.Id;
        return inventory.LaunchEntries.FirstOrDefault(entry => PointsInto(entry.Target, root))?.Source;
    }

    private static bool PointsInto(string path, string root)
    {
        path = ExpandPath(path);
        return Path.IsPathFullyQualified(path) && (PathSafety.Same(path, root) || PathSafety.Within(path, root));
    }

    private static string ExpandPath(string path) => Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));

    private static UserPathSnapshot WithoutBin(UserPathSnapshot original, string duplicate)
    {
        if (original.Value is null) return original;
        var bin = Path.Combine(duplicate, "bin");
        var entries = original.Value.Split(';').Where(entry =>
        {
            var path = ExpandPath(entry);
            return !Path.IsPathFullyQualified(path) || !PathSafety.Same(path, bin);
        });
        return original with { Value = string.Join(';', entries) };
    }

    private static CopyTree ReadTree(string root)
    {
        var directories = new List<string>();
        var files = new List<CopyFile>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            PathSafety.NoReparseAncestors(directory);
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                if (!PathSafety.Within(entry.FullName, root) || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Unsafe duplicate entry: {entry.FullName}");
                var relative = Path.GetRelativePath(root, entry.FullName);
                if (entry is DirectoryInfo)
                {
                    if (relative is "_" || relative.Equals("data", StringComparison.OrdinalIgnoreCase) ||
                        entry.Name.StartsWith("_old_", StringComparison.OrdinalIgnoreCase) || entry.Name.EndsWith(".agy-recovery", StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"Duplicate contains portable data or recovery material: {entry.FullName}");
                    directories.Add(relative);
                    pending.Push(entry.FullName);
                }
                else if (entry is FileInfo file)
                {
                    PathSafety.NoReparseLeaf(file.FullName);
                    files.Add(new(relative, file.Length, PathSafety.HashFile(file.FullName)));
                }
            }
        }
        return new(files.OrderBy(file => file.RelativePath, StringComparer.Ordinal).ToArray(),
            directories.Order(StringComparer.Ordinal).ToArray());
    }

    private static void VerifyCopy(string retained, CopyTree tree)
    {
        foreach (var directory in tree.Directories)
        {
            var other = Path.Combine(retained, directory);
            PathSafety.NoReparseAncestors(other);
            if (!Directory.Exists(other)) throw new IOException($"Duplicate contains an unmatched directory: {directory}");
        }
        var files = tree.Files.ToDictionary(file => file.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (var file in tree.Files)
        {
            var other = Path.Combine(retained, file.RelativePath);
            PathSafety.NoReparseAncestors(other);
            var info = new FileInfo(other);
            if (info.Exists && info.Length == file.Length && PathSafety.HashFile(other) == file.Hash) continue;

            // An Inno uninstall data file contains the original absolute destination.
            // Its matching executable must be byte-identical to the retained copy's executable.
            var executable = Path.ChangeExtension(file.RelativePath, ".exe");
            if (Path.GetDirectoryName(file.RelativePath) == "" &&
                Path.GetExtension(file.RelativePath).Equals(".dat", StringComparison.OrdinalIgnoreCase) &&
                InstallationPlacement.IsUninstallerName(executable) && files.ContainsKey(executable) &&
                InstallationVerifier.IsPe(Path.Combine(retained, executable)))
                continue;
            throw new IOException($"Duplicate contains a different or extra file: {file.RelativePath}");
        }
    }

    private static void Remove(string retained, string duplicate, CopyTree tree, UserPathSnapshot originalPath,
        UserPathSnapshot updatedPath, VerifiedRepair repair, RepairServices services)
    {
        var parent = Path.GetDirectoryName(duplicate)!;
        var isolated = Path.Combine(parent, $"_old_agy-duplicate-{Guid.NewGuid():N}");
        var environment = services.InstallationEnvironment;
        var record = Path.Combine(repair.Backup.Root, "duplicate-cleanup.json");
        var moved = false;
        var pathWritten = false;
        var deleting = false;
        PathSafety.NoReparseAncestors(record);
        if (File.Exists(record)) throw new IOException("Duplicate cleanup already has a record for this repair.");

        void Save(string state, string? error = null)
        {
            PathSafety.NoReparseAncestors(record);
            var pending = record + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var contents = JsonSerializer.Serialize(new
            {
                State = state, Retained = retained, Duplicate = duplicate, Isolated = isolated,
                OriginalPath = originalPath, UpdatedPath = updatedPath, Error = error
            }, new JsonSerializerOptions { WriteIndented = true });
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(contents));
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, record, overwrite: true);
        }

        Save("confirmed");
        try
        {
            PathSafety.NoReparseAncestors(duplicate);
            Directory.Move(duplicate, isolated);
            moved = true;
            if (originalPath != updatedPath)
            {
                environment.WriteUserPath(originalPath, updatedPath);
                pathWritten = true;
            }
            Save("isolated");
            VerifyState(retained, duplicate, repair, services, isolated);
            var discovered = services.Discovery.Discover();
            if (!discovered.Any(candidate => PathSafety.Same(candidate.InstallDir, retained)) ||
                discovered.Any(candidate => PathSafety.Same(candidate.InstallDir, duplicate) || PathSafety.Same(candidate.InstallDir, isolated)) ||
                environment.ReadUserPath() != updatedPath || Directory.Exists(duplicate) || File.Exists(duplicate) ||
                (environment.ReadMachinePath()?.Split(';') ?? []).Any(entry => PointsInto(entry, duplicate) || PointsInto(entry, isolated)))
                throw new IOException("Post-isolation discovery or PATH verification failed.");
            var current = ReadTree(isolated);
            if (!current.Files.SequenceEqual(tree.Files) || !current.Directories.SequenceEqual(tree.Directories))
                throw new IOException("The isolated copy changed after confirmation.");
            VerifyCopy(retained, current);
            VerifyState(retained, duplicate, repair, services, isolated);
            Save("deleting");
            deleting = true;
            // Only delete the inspected files. Unexpected newly created files block directory removal.
            foreach (var file in current.Files)
            {
                var path = Path.Combine(isolated, file.RelativePath);
                PathSafety.NoReparseAncestors(path);
                File.Delete(path);
            }
            foreach (var directory in current.Directories.OrderByDescending(path => path.Length))
            {
                var path = Path.Combine(isolated, directory);
                PathSafety.NoReparseAncestors(path);
                Directory.Delete(path);
            }
            PathSafety.NoReparseAncestors(isolated);
            Directory.Delete(isolated);
            Save("removed");
            Console.WriteLine($"Removed duplicate installation: {duplicate}");
        }
        catch (Exception ex)
        {
            if (deleting)
            {
                Save("deletion-failed", ex.Message);
                throw new IOException($"Removal did not finish. Inspect {isolated} and {record}.", ex);
            }
            var rollbackErrors = new List<string>();
            if (moved)
            {
                try
                {
                    PathSafety.NoReparseAncestors(isolated);
                    Directory.Move(isolated, duplicate);
                }
                catch (Exception rollback) { rollbackErrors.Add(rollback.Message); }
            }
            if (pathWritten)
            {
                try { environment.WriteUserPath(updatedPath, originalPath); }
                catch (Exception rollback) { rollbackErrors.Add(rollback.Message); }
            }
            var result = rollbackErrors.Count == 0 ? "rolled-back" : "rollback-incomplete";
            Save(result, string.Join(Environment.NewLine, rollbackErrors.Prepend(ex.Message)));
            throw new IOException($"{ex.Message} Cleanup state: {result}; see {record}.", ex);
        }
    }
}
