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
            if (options.Command == CliCommand.Status) return ReportStatus(report, services);
            if (report.Error is not null) throw new InvalidOperationException(report.Error);
            if (options.Command == CliCommand.Auto)
            {
                options = options with { Command = RecommendAction(report, options) };
            }
            if (options.Command is CliCommand.Repair or CliCommand.Update)
                Console.WriteLine($"Selected installation: {report.InstallDir}; current IDE {report.Metadata?.IdeVersion ?? "missing"}; installer {report.Installers.FirstOrDefault()?.Version.ToString() ?? "unavailable"}; action {options.Command.ToString().ToLowerInvariant()}.");
            else if (options.Command == CliCommand.Prepare)
            {
                Console.WriteLine("Selected action: configure background update protection only; no IDE installation or update will run.");
                if (report.Installers.Count == 0) Console.WriteLine("No trusted installer is available. To upgrade, use update with --installer-path pointing to an official installer.");
            }
            if (options.DryRun)
            {
                if (options.Command is CliCommand.Repair or CliCommand.Update)
                    return DirectInstallerRunner.Repair(report, options, services, out _);
                var preview = options.Command == CliCommand.Restore ? SettingsPatcher.RestoreBackup(report.SettingsPath, true) : SettingsPatcher.EnsureBackgroundUpdatesDisabled(report.SettingsPath, true);
                ConsoleReporter.WriteStepResult(preview);
                return preview.Success ? 0 : 1;
            }
            if (options.Command is CliCommand.Repair or CliCommand.Update)
                Console.WriteLine($"Recovery records destination: {report.InstallDir}.agy-recovery");
            if (!Confirm($"Run {options.Command.ToString().ToLowerInvariant()} for {report.InstallDir}?", options, services.Interaction)) return 1;
            if (options.Command is CliCommand.Repair or CliCommand.Update && DirectInstallerRunner.NeedsInstall(report, options))
                options = options with { FullBackup = ChooseFullBackup(options, services.Interaction) };
            using var installationLock = InstallationLock.Acquire(report.InstallDir);
            if (options.Command is CliCommand.Repair or CliCommand.Update)
            {
                var result = DirectInstallerRunner.Repair(report, options, services, out var completed);
                // Repair has released its installer file handle before cleanup can be offered.
                if (result == 0 && completed is not null)
                {
                    var cleanupOk = DuplicateCleanup.Offer(report.InstallDir, completed, options, services);
                    if (cleanupOk && options.FullBackup is true) BackupManager.OfferAfterRepair(report.InstallDir, options, services);
                }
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
    private static int ReportStatus(DiagnosisReport report, RepairServices services)
    {
        if (report.Error is not null) return 1;
        var registryIssues = InstallationPlacement.RegistryIssues(
            services.InstallationEnvironment.ReadRegistry(), report.InstallDir!, report.Metadata?.IdeVersion);
        if (registryIssues.Count == 0) Console.WriteLine("Windows registration matches the selected installation.");
        foreach (var issue in registryIssues) Console.WriteLine($"Registration check: {issue}");
        return registryIssues.Count == 0 && report.Healthy && report.SettingsState == SettingsProtectionState.ProtectedFalse &&
            !report.LegacyUpdater && report.StagedUpdate.State == StagingState.None ? 0 : 2;
    }
    internal static CliCommand RecommendAction(DiagnosisReport report, CliOptions options)
    {
        if (options.InstallerPath is not null || !report.Healthy || report.StagedUpdate.State != StagingState.None)
            return CliCommand.Repair;
        return Version.TryParse(report.Metadata?.IdeVersion, out var current) && report.Installers.Count > 0 &&
            report.Installers[0].Version > InstallerValidator.Normalize(current) ? CliCommand.Update : CliCommand.Prepare;
    }
    private static bool ChooseFullBackup(CliOptions options, IUserInteraction interaction)
    {
        if (options.FullBackup.HasValue) return options.FullBackup.Value;
        if (options.Yes || !interaction.CanPrompt)
            throw new ArgumentException("Unattended installation requires --backup or --no-backup; --yes does not choose backup policy.");
        Console.WriteLine("Full backup copies the IDE, user data, and extensions. Skipping keeps settings/registry snapshots and operation records only; a full restore will not be available.");
        while (true)
        {
            var input = interaction.ReadLine("Create a full recovery backup? [y/N] ")?.Trim();
            if (input is null) throw new IOException("Backup choice cancelled; installation was not started.");
            if (input.Length == 0 || input.Equals("n", StringComparison.OrdinalIgnoreCase) || input.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            if (input.Equals("y", StringComparison.OrdinalIgnoreCase) || input.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
            Console.WriteLine("Enter y for a full backup or n/Enter to skip it.");
        }
    }
    private static bool Confirm(string prompt, CliOptions options, IUserInteraction interaction)
    {
        if (options.Yes || options.DryRun) return true;
        if (!interaction.CanPrompt) return false;
        var input = interaction.ReadLine($"{prompt} [Enter to confirm / n to cancel] ");
        return input is not null && (input.Length == 0 || input.Equals("y", StringComparison.OrdinalIgnoreCase));
    }
}
