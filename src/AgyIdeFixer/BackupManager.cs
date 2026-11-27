using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgyIdeFixer;

internal sealed record BackupEntry(string Id, string Directory, DateTimeOffset? Created, long Bytes,
    string State, string? ProtectedReason, string Kind = "full backup")
{
    internal bool CanDelete => ProtectedReason is null;
}

internal static class BackupManager
{
    internal static bool IsBackupId(string id) => Regex.IsMatch(id, @"\A[0-9]{8}-[0-9]{6}-[0-9a-fA-F]{32}\z", RegexOptions.CultureInvariant);

    internal static int Run(CliOptions options, RepairServices services)
    {
        if (options.Command == CliCommand.CleanupBackups && options.Yes && (options.IdeDir is null || options.BackupId is null))
            throw new ArgumentException("cleanup-backups --yes requires both --ide-dir and --backup-id; nothing was deleted.");
        if (options.Command == CliCommand.Backups && options.IdeDir is null)
        {
            var candidates = services.Discovery.Discover();
            ConsoleReporter.PrintCandidates(candidates);
            foreach (var candidate in candidates) Print(List(candidate.InstallDir, services), candidate.InstallDir);
            if (candidates.Count == 0) Console.WriteLine("Use backups --ide-dir <original-install-dir> to list backups for a removed installation.");
            return 0;
        }
        var selected = InstallationSelector.Select(options, services, allowMissing: true);
        if (selected.Path is null) return selected.ExitCode;
        var root = selected.Path;
        using var operationLock = InstallationLock.Acquire(root);
        var entries = List(root, services);
        Print(entries, root);
        if (options.Command == CliCommand.Backups) return 0;
        if (options.BackupId is not null)
        {
            var entry = entries.SingleOrDefault(e => e.Id.Equals(options.BackupId, StringComparison.Ordinal));
            if (entry is null) throw new IOException("The requested backup identifier was not found under this installation's recovery directory.");
            EnsureEligible(entry);
            if (options.DryRun) { Console.WriteLine($"[Dry-Run] Would permanently delete: {entry.Directory}"); return 0; }
            if (!options.Yes && !ConfirmDeletion([entry], services.Interaction)) return 0;
            Delete(root, entry, services);
            return 0;
        }
        if (options.DryRun)
        { Console.WriteLine("[Dry-Run] Listing only; use --backup-id to preview deletion of one backup."); return 0; }
        if (!services.Interaction.CanPrompt) throw new IOException("Cleanup requires interactive selection or --ide-dir, --backup-id and --yes.");
        return SelectAndDelete(root, entries, services);
    }

    // Called while the repair's installation mutex is still held, after all installer handles are released.
    internal static void OfferAfterRepair(string root, CliOptions options, RepairServices services)
    {
        Console.WriteLine($"Backups retained at {root}.agy-recovery");
        Console.WriteLine($"Manage them with: cleanup-backups --ide-dir \"{root}\"");
        if (options.Yes || !services.Interaction.CanPrompt) return;
        try
        {
            var entries = List(root, services);
            Print(entries, root);
            if (entries.Any(e => e.CanDelete) && SelectAndDelete(root, entries, services) != 0)
                Console.Error.WriteLine("[WARN] Repair succeeded; backup cleanup was not completed.");
        }
        catch (Exception ex)
        { Console.Error.WriteLine($"[WARN] Repair succeeded; backup cleanup failed: {ex.Message}. Any remaining recovery files are retained."); }
    }

    internal static IReadOnlyList<BackupEntry> List(string installDir, RepairServices services)
    {
        var root = WindowsInstallationDiscovery.NormalizeRoot(installDir);
        var parent = root + ".agy-recovery";
        PathSafety.NoReparseAncestors(parent);
        if (!Directory.Exists(parent)) return [];
        var processes = services.Host.GetProcesses();
        return Directory.EnumerateDirectories(parent).OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
            .Select(dir => Inspect(root, dir, processes)).ToArray();
    }

    private static BackupEntry Inspect(string installDir, string directory, IReadOnlyList<ProcessMatch> processes)
    {
        var id = Path.GetFileName(directory);
        DateTimeOffset? created = null;
        long bytes = 0;
        var state = "unrecognized";
        var kind = "unrecognized";
        try
        {
            ValidateBoundary(installDir, directory);
            var tree = ReadTree(directory);
            bytes = tree.Bytes;
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "manifest.json")));
            var record = manifest.RootElement;
            if (!PathSafety.Same(RequiredString(record, "InstallDir"), installDir)) throw new IOException("Manifest belongs to a different installation.");
            var mode = record.TryGetProperty("RecoveryMode", out var modeValue) ? modeValue.GetString() : "full";
            var ready = RequiredString(record, "State");
            if (mode == "full" && ready == "backup-complete") kind = "full backup";
            else if (mode == "records-only" && ready == "recovery-ready" && record.GetProperty("FormatVersion").GetInt32() == 2) kind = "operation records (no full backup)";
            else throw new IOException("Recovery data is incomplete or its mode is unrecognized.");
            created = record.GetProperty("Created").GetDateTimeOffset();
            foreach (var file in record.GetProperty("Files").EnumerateArray())
            {
                var relative = RequiredString(file, "Backup");
                if (Path.IsPathRooted(relative) || !PathSafety.Within(Path.GetFullPath(Path.Combine(directory, relative)), directory))
                    throw new IOException("Manifest contains a path outside its backup directory.");
                _ = RequiredString(file, "Source");
                if (!Regex.IsMatch(RequiredString(file, "Sha256"), @"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant))
                    throw new IOException("Manifest contains an invalid file checksum.");
            }
            if (File.Exists(Path.Combine(directory, "failure.txt"))) throw new IOException("A failure record is present; recovery data is protected.");
            using var operation = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "operation.json")));
            state = RequiredString(operation.RootElement, "State");
            if (state != "verified") throw new IOException("Repair did not finish with a verified result (including pending reboot).");
            var operationMode = operation.RootElement.TryGetProperty("RecoveryMode", out var operationModeValue) ? operationModeValue.GetString() : "full";
            if (operationMode != mode) throw new IOException("Recovery mode does not match the operation metadata.");
            if (!PathSafety.Same(RequiredString(operation.RootElement, "Target"), installDir) ||
                !PathSafety.Same(RequiredString(operation.RootElement, "Backup"), directory))
                throw new IOException("Operation metadata does not match this installation and backup.");
            if (processes.Any(p => p.ExecutablePath is string path && (PathSafety.Same(path, directory) || PathSafety.Within(path, directory))))
                throw new IOException("A process is running from this backup.");
            return new(id, directory, created, bytes, state, null, kind);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { return new(id, directory, created, bytes, state, ex.Message, kind); }
    }

    private static string RequiredString(JsonElement element, string name)
    {
        var value = element.GetProperty(name).GetString();
        return !string.IsNullOrWhiteSpace(value) ? value : throw new IOException($"Missing backup metadata field: {name}.");
    }

    private static void ValidateBoundary(string installDir, string directory)
    {
        var normalized = WindowsInstallationDiscovery.NormalizeRoot(installDir);
        var parent = normalized + ".agy-recovery";
        var full = Path.GetFullPath(directory);
        if (!PathSafety.Same(Path.GetDirectoryName(full)!, parent) || !IsBackupId(Path.GetFileName(full)))
            throw new IOException("Only recognized direct children of this installation's recovery directory can be deleted.");
        PathSafety.NoReparseAncestors(full);
    }

    private static (List<string> Files, List<string> Directories, long Bytes) ReadTree(string root)
    {
        var files = new List<string>();
        var directories = new List<string>();
        long bytes = 0;
        var timer = Stopwatch.StartNew();
        var stack = new Stack<string>(); stack.Push(root);
        while (stack.TryPop(out var dir))
        {
            PathSafety.NoReparseAncestors(dir);
            directories.Add(dir);
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                // Enumeration already supplies attributes and lengths; avoid extra per-file stat calls.
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Recovery backup contains a reparse point / symlink.");
                if (!PathSafety.Within(entry.FullName, root)) throw new IOException("Backup entry escapes its directory.");
                if (entry is DirectoryInfo) stack.Push(entry.FullName);
                else if (entry is FileInfo file) { files.Add(file.FullName); bytes = checked(bytes + file.Length); }
                if (timer.Elapsed >= TimeSpan.FromSeconds(4))
                {
                    ConsoleReporter.WriteProgress($"Inspecting backup {Path.GetFileName(root)}: {files.Count:N0} files found...");
                    timer.Restart();
                }
            }
        }
        return (files, directories, bytes);
    }

    private static void Print(IReadOnlyList<BackupEntry> entries, string root)
    {
        Console.WriteLine($"Recovery backups and operation records for {root}: {entries.Count}");
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            Console.WriteLine($"  {i + 1}. {entry.Id} | {entry.Created?.ToString("O", CultureInfo.InvariantCulture) ?? "unknown time"} | {ConsoleReporter.FormatBytes(entry.Bytes)} | {entry.State} | {entry.Kind}");
            Console.WriteLine($"     {entry.Directory}");
            Console.WriteLine(entry.CanDelete ? "     Eligible for confirmed permanent deletion." : $"     PROTECTED: {entry.ProtectedReason}");
        }
    }

    private static int SelectAndDelete(string root, IReadOnlyList<BackupEntry> entries, RepairServices services)
    {
        if (!entries.Any(e => e.CanDelete)) { Console.WriteLine("No successful backups are eligible for cleanup."); return 0; }
        var input = services.Interaction.ReadLine("Backup numbers to permanently delete (comma separated), or Enter to keep all: ")?.Trim();
        if (string.IsNullOrEmpty(input)) return 0;
        var selected = new List<BackupEntry>();
        foreach (var token in input.Split(','))
        {
            if (!int.TryParse(token.Trim(), out var number) || number < 1 || number > entries.Count)
                throw new ArgumentException("Invalid backup selection; nothing was deleted.");
            var entry = entries[number - 1];
            EnsureEligible(entry);
            if (!selected.Contains(entry)) selected.Add(entry);
        }
        if (!ConfirmDeletion(selected, services.Interaction)) return 0;
        // Revalidate every selected backup before deleting any of them.
        var processes = services.Host.GetProcesses();
        foreach (var entry in selected) EnsureEligible(Inspect(root, entry.Directory, processes));
        foreach (var entry in selected) Delete(root, entry, services);
        return 0;
    }

    private static bool ConfirmDeletion(IReadOnlyList<BackupEntry> selected, IUserInteraction interaction)
    {
        if (!interaction.CanPrompt) throw new IOException("Deletion requires interactive confirmation or explicit --ide-dir, --backup-id and --yes.");
        Console.WriteLine("PERMANENT DELETION: these recovery copies cannot be restored by this tool:");
        foreach (var entry in selected) Console.WriteLine($"  {entry.Directory} ({ConsoleReporter.FormatBytes(entry.Bytes)})");
        return interaction.ReadLine("Type DELETE to permanently delete these backups; anything else keeps them: ") == "DELETE";
    }

    private static void EnsureEligible(BackupEntry entry)
    {
        if (!entry.CanDelete) throw new IOException($"Backup {entry.Id} is protected: {entry.ProtectedReason}");
    }

    private static void Delete(string root, BackupEntry entry, RepairServices services)
    {
        ValidateBoundary(root, entry.Directory);
        EnsureEligible(Inspect(root, entry.Directory, services.Host.GetProcesses()));
        var tree = ReadTree(entry.Directory);
        try
        {
            var deleted = 0;
            var timer = Stopwatch.StartNew();
            foreach (var file in tree.Files)
            {
                PathSafety.NoReparseAncestors(file);
                File.Delete(file);
                deleted++;
                if (timer.Elapsed >= TimeSpan.FromSeconds(4))
                {
                    ConsoleReporter.WriteProgress($"Permanently deleted {deleted:N0} / {tree.Files.Count:N0} files from backup {entry.Id}...");
                    timer.Restart();
                }
            }
            foreach (var directory in tree.Directories.AsEnumerable().Reverse())
            {
                PathSafety.NoReparseAncestors(directory);
                Directory.Delete(directory, recursive: false);
            }
            Console.WriteLine($"Permanently deleted backup: {entry.Directory}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new IOException($"Cleanup stopped for backup {entry.Id}; some files may already have been deleted. Remaining files are retained. {ex.Message}", ex); }
    }
}
