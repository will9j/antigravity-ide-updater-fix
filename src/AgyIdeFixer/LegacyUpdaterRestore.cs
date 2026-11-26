using System.Diagnostics;

namespace AgyIdeFixer;

internal static class LegacyUpdaterRestore
{
    // The original v0.18.2 / 16e370bbaf binary verified during the rescue audit.
    private const string KnownOriginalHash = "5D8931AC96AB0CB8028AC68CA1158150084B008A827CFD5264D67672593019B8";
    internal static OperationResult Restore(string root, bool dryRun, IReadOnlyList<ProcessMatch> processes)
    {
        if (!IdeEnvironmentScanner.IsLegacyUpdater(root)) return new(true, "No legacy updater shim detected; nothing to restore.", []);
        if (ProcessDiscovery.MatchIde(processes, root).Count > 0) return new(false, "Close Antigravity IDE before restoring the updater.", []);
        var backup = Path.Combine(root, "tools", "inno_updater.orig.exe");
        var target = Path.Combine(root, "tools", "inno_updater.exe");
        if (processes.Any(p => p.ExecutablePath is not null && PathSafety.Same(p.ExecutablePath, target)))
            return new(false, "Updater process is still running; refusing replacement.", []);
        PathSafety.NoReparseAncestors(backup);
        if (!File.Exists(backup) || !InstallationVerifier.IsPe(backup)) return new(false, "Missing valid official updater backup; use repair with an official installer instead.", []);
        var version = FileVersionInfo.GetVersionInfo(backup);
        if (version.ProductName?.Trim() != "Visual Studio Code" || version.FileVersion?.Trim() != "0.18.2" || PathSafety.HashFile(backup) != KnownOriginalHash) return new(false, "Unrecognized updater backup; use repair with an official installer instead.", []);
        if (dryRun) return new(true, "[Dry-Run] Would restore the recognized legacy official updater backup.", []);
        File.Copy(target, target + ".legacy-" + Guid.NewGuid().ToString("N"), false);
        var temporary = target + ".restore-" + Guid.NewGuid().ToString("N");
        if (BackupService.CopyVerified(backup, temporary) != KnownOriginalHash) return new(false, "Updater backup changed during restoration; file was not replaced.", []);
        File.Move(temporary, target, true);
        return new(true, "Preserved legacy shim copy and restored the official updater backup.", []);
    }
}
