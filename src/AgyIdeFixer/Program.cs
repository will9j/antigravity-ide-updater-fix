using System.Text;

namespace AgyIdeFixer;

public static class Program
{
    public static int Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch (IOException) { }
        // A renamed binary must never act as an updater or garbage collector.
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "inno_updater", StringComparison.OrdinalIgnoreCase))
        { Console.Error.WriteLine("Updater shim mode is disabled; use the official installer to restore the official updater."); return 1; }
        var result = Run(args, new RepairServices());
        if (CliOptions.TryParse(args, out var options, out _) && ConsoleReporter.ShouldPause(options))
        { Console.Write("Press Enter to exit..."); Console.ReadLine(); }
        return result;
    }
    internal static int Run(string[] args, RepairServices services)
    {
        try
        {
            if (!CliOptions.TryParse(args, out var options, out var error)) throw new ArgumentException(error);
            if (options.Command == CliCommand.Version)
            { Console.WriteLine($"{ConsoleReporter.AppName} {ConsoleReporter.AppVersion}"); return 0; }
            if (options.Command == CliCommand.Help) { ConsoleReporter.PrintHelp(); return 0; }
            if (options.Command is CliCommand.Backups or CliCommand.CleanupBackups)
                return BackupManager.Run(options, services);
            var selected = InstallationSelector.Select(options, services);
            if (selected.Path is null) return selected.ExitCode;
            options = options with { IdeDir = selected.Path };
            var report = IdeEnvironmentScanner.Scan(options, services);
            ConsoleReporter.PrintDiagnosis(report);
            if (report.InstallDir is null) return 1;
            if (options.Command == CliCommand.Status) return report.Error is not null ? 1 : report.Healthy && report.SettingsState == SettingsProtectionState.ProtectedFalse && !report.LegacyUpdater && report.StagedUpdate.State == StagingState.None ? 0 : 2;
            if (report.Error is not null) throw new InvalidOperationException(report.Error);
            if (options.Command == CliCommand.Auto)
            {
                var action = options.InstallerPath is not null || !report.Healthy || report.StagedUpdate.State != StagingState.None ? CliCommand.Repair : CliCommand.Prepare;
                options = options with { Command = action };
            }
            if (options.DryRun)
            {
                if (options.Command is CliCommand.Repair or CliCommand.Update)
                    return DirectInstallerRunner.Repair(report, options, services);
                var preview = options.Command == CliCommand.Restore ? SettingsPatcher.RestoreBackup(report.SettingsPath, true) : SettingsPatcher.EnsureBackgroundUpdatesDisabled(report.SettingsPath, true);
                ConsoleReporter.WriteStepResult(preview);
                return preview.Success ? 0 : 1;
            }
            if (options.Command is CliCommand.Repair or CliCommand.Update)
                Console.WriteLine($"Full recovery backup destination: {report.InstallDir}.agy-recovery");
            if (!Confirm($"Run {options.Command.ToString().ToLowerInvariant()} for {report.InstallDir}?", options, services.Interaction)) return 1;
            using var installationLock = InstallationLock.Acquire(report.InstallDir);
            if (options.Command is CliCommand.Repair or CliCommand.Update)
            {
                var result = DirectInstallerRunner.Repair(report, options, services);
                // Repair has released its installer file handle before cleanup can be offered.
                if (result == 0) BackupManager.OfferAfterRepair(report.InstallDir, options, services);
                return result;
            }
            PathSafety.NoReparseAncestors(report.SettingsPath);
            if (options.Command == CliCommand.Restore)
            {
                var settings = SettingsPatcher.RestoreBackup(report.SettingsPath, false);
                ConsoleReporter.WriteStepResult(settings);
                if (!settings.Success) return 1;
                var updater = LegacyUpdaterRestore.Restore(report.InstallDir, false, services.Host.GetProcesses());
                ConsoleReporter.WriteStepResult(updater);
                return updater.Success ? 0 : 1;
            }
            if (report.LegacyUpdater) throw new InvalidOperationException("Legacy updater shim detected; run restore first or repair using an official installer.");
            var prepared = SettingsPatcher.EnsureBackgroundUpdatesDisabled(report.SettingsPath, false);
            ConsoleReporter.WriteStepResult(prepared);
            return prepared.Success ? 0 : 1;
        }
        catch (Exception ex)
        { Console.Error.WriteLine($"[FAIL] {ex.Message}"); return 1; }
    }
    private static bool Confirm(string prompt, CliOptions options, IUserInteraction interaction)
    {
        if (options.Yes || options.DryRun) return true;
        if (!interaction.CanPrompt) return false;
        var input = interaction.ReadLine($"{prompt} [Enter to confirm / n to cancel] ");
        return input is not null && (input.Length == 0 || input.Equals("y", StringComparison.OrdinalIgnoreCase));
    }
}
