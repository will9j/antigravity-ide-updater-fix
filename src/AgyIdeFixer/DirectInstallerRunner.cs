using System.Diagnostics;
using System.Text.Json;

namespace AgyIdeFixer;

internal sealed record VerifiedRepair(RecoveryBackup Backup, PlacementSnapshot Before, ValidatedInstaller Installer);

internal static class DirectInstallerRunner
{
    internal static bool NeedsInstall(DiagnosisReport report, CliOptions options) => !(options.Command == CliCommand.Update &&
        report.Healthy && !report.LegacyUpdater && report.StagedUpdate.State == StagingState.None &&
        report.Installers.Count > 0 && Version.TryParse(report.Metadata?.IdeVersion, out var current) &&
        InstallerValidator.Normalize(current) == report.Installers[0].Version);

    internal static int Repair(DiagnosisReport report, CliOptions options, RepairServices services, out VerifiedRepair? completed)
    {
        completed = null;
        var root = WindowsInstallationDiscovery.NormalizeRoot(report.InstallDir!);
        if (report.Installers.Count == 0) throw new InvalidOperationException("No trusted official Antigravity IDE installer found; preserving _ and existing installation. Download the official installer from https://antigravity.google/download and pass it via --installer-path.");
        var installer = report.Installers[0];
        if (!NeedsInstall(report, options))
        {
            Console.WriteLine("Installed version is already healthy and up to date; skipping reinstall.");
            var preparation = SettingsPatcher.EnsureBackgroundUpdatesDisabled(report.SettingsPath, options.DryRun);
            ConsoleReporter.WriteStepResult(preparation);
            if (!preparation.Success) return 1;
            if (options.LaunchAfter && !options.DryRun) services.Host.LaunchIde(root);
            return 0;
        }
        if (options.DryRun)
        {
            Console.WriteLine($"[Dry-Run] Selected destination: {root}; IDE {report.Metadata?.IdeVersion ?? "missing"} -> {installer.Version}.");
            Console.WriteLine($"[Dry-Run] Full backup: {(options.FullBackup is true ? "enabled" : options.FullBackup is false ? "skipped" : "ask before execution (default: skip)")}; settings/registry snapshots and operation records are retained.");
            Console.WriteLine($"[Dry-Run] Would preserve _, and run {installer.PackagePath} directly while preserving the official updater.");
            Console.WriteLine($"[Dry-Run] /CURRENTUSER /DIR=\"{root}\" /SAVEINF=<recovery-dir>/installer-settings.inf /NORESTART; verify effective destination, other installations, registration, and core files before success.");
            return 0;
        }
        var fullBackup = options.FullBackup ?? throw new ArgumentException("Choose --backup or --no-backup before installation.");
        PathSafety.NoReparseAncestors(root);
        PathSafety.NoReparseAncestors(report.SettingsPath);
        // Recheck source before taking any destructive action or stopping processes.
        ConsoleReporter.WriteProgress($"Re-verifying official installer signature and SHA-256 ({ConsoleReporter.FormatBytes(new FileInfo(installer.PackagePath).Length)})...");
        var checkedInstaller = services.Validator.Validate(installer.PackagePath, installer.Version);
        if (checkedInstaller.Sha256 != installer.Sha256) throw new IOException("Installer file changed after diagnosis.");
        var preflight = SettingsPatcher.EnsureBackgroundUpdatesDisabled(report.SettingsPath, true);
        if (!preflight.Success) throw new IOException(preflight.Message);
        var placement = new InstallationPlacement(root, services.InstallationEnvironment);
        if (IdeEnvironmentScanner.ReadMetadata(root) != report.Metadata ||
            IdeEnvironmentScanner.InspectStagedUpdate(root).Metadata != report.StagedUpdate.Metadata)
            throw new IOException("Selected installation changed after diagnosis; refusing to continue or select another directory.");
        placement.RequireWritableTarget();
        ConsoleReporter.WriteProgress("Recording other installation locations before making changes...");
        var before = placement.Capture();
        ConsoleReporter.WriteProgress("Checking running target IDE and setup processes...");
        var processes = services.Host.GetProcesses();
        var targets = ProcessDiscovery.MatchIde(processes, root).Concat(ProcessDiscovery.MatchSetups(processes, root, [installer.PackagePath])).DistinctBy(x => x.Pid).ToArray();
        if (targets.Length > 0)
            ConsoleReporter.WriteProgress($"Stopping {targets.Length} target process(es) ({string.Join(", ", targets.Select(x => $"PID {x.Pid}"))})...");
        services.Host.StopProcesses(targets, options.KillIde,
            options.KillIde || options.Yes || !services.Interaction.CanPrompt
                ? null
                : remaining => ConfirmForceCloseProcesses(remaining, services.Interaction));
        var stillRunning = services.Host.GetProcesses();
        if (ProcessDiscovery.MatchIde(stillRunning, root).Count != 0 || ProcessDiscovery.MatchSetups(stillRunning, root, [installer.PackagePath]).Count != 0)
            throw new IOException("Target IDE or setup processes are still running; aborting repair.");
        if (targets.Length > 0)
            ConsoleReporter.WriteProgress("All target processes have exited.");
        var backup = fullBackup ? services.Backups.Create(root, report.SettingsPath, installer) : services.Backups.CreateRecords(root, report.SettingsPath, installer);
        try
        {
            File.WriteAllText(Path.Combine(backup.Root, "placement-before.json"), JsonSerializer.Serialize(before, new JsonSerializerOptions { WriteIndented = true }));
            backup.Log($"Copying and re-verifying official installer ({ConsoleReporter.FormatBytes(new FileInfo(installer.PackagePath).Length)}) into backup...");
            var copiedInstaller = Path.Combine(backup.Root, "installer", Path.GetFileName(installer.PackagePath));
            if (BackupService.CopyVerified(installer.PackagePath, copiedInstaller) != installer.Sha256) throw new IOException("Copied installer SHA-256 mismatch.");
            var verifiedCopy = services.Validator.Validate(copiedInstaller, installer.Version);
            if (verifiedCopy.Sha256 != installer.Sha256 || verifiedCopy.Version != installer.Version) throw new IOException("Copied installer identity or version changed.");
            // Keep the verified bytes locked against replacement through process creation and exit.
            using var installerLease = new FileStream(copiedInstaller, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (PathSafety.HashFile(copiedInstaller) != installer.Sha256) throw new IOException("Pre-execution installer SHA-256 mismatch.");
            var stage = Path.Combine(root, "_");
            if (Directory.Exists(stage))
            {
                PathSafety.NoReparseAncestors(stage);
                Directory.Move(stage, Path.Combine(backup.Root, "quarantined-staging"));
                backup.Log(fullBackup ? "Original _ moved to quarantined-staging; a full copy is also retained under installation/_." :
                    "Original _ preserved in quarantined-staging by move; no duplicate staging copy was created.");
            }
            var installerSettings = Path.Combine(backup.Root, "installer-settings.inf");
            // Windows INI APIs preserve Unicode when the destination already has a UTF-16 BOM.
            using (var settingsFile = new FileStream(installerSettings, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                settingsFile.Write(System.Text.Encoding.Unicode.GetPreamble());
            var start = CreateStartInfo(copiedInstaller, root, Path.Combine(backup.Root, "installer.log"), installerSettings);
            backup.Log($"Starting direct official installation for {root}: {report.Metadata?.IdeVersion ?? "missing"} -> {installer.Version} (without /update=, auto-reboot disabled).");
            File.WriteAllText(Path.Combine(backup.Root, "operation.json"), JsonSerializer.Serialize(new
            {
                State = "installer-running", Target = root, BeforeVersion = report.Metadata?.IdeVersion, Installer = verifiedCopy,
                RecoveryMode = fullBackup ? "full" : "records-only",
                Arguments = start.ArgumentList.ToArray(), SettingsFile = "installer-settings.inf"
            }, new JsonSerializerOptions { WriteIndented = true }));
            var exit = services.Host.RunInstaller(start, services.InstallerTimeout,
                elapsed => backup.Log($"Official installer still running... (elapsed {(int)elapsed.TotalMinutes:D2}:{elapsed.Seconds:D2})"));
            if (exit.TimedOut) throw new IOException("Official installer exceeded the 10-minute timeout and was terminated; all backups are preserved and no rollback is claimed.");
            if (exit.ExitCode == 3010) { backup.Log("Official installer requested a reboot (exit code 3010); IDE was not launched and repair is not marked complete. Reboot and re-run status."); return 3010; }
            if (exit.ExitCode != 0) throw new IOException($"Official installer failed with exit code {exit.ExitCode}; inspect installer.log.");
            Version? actualVersion = null;
            backup.Log("Verifying saved installer destination, other installations, current-user registration, and launch entries...");
            var verification = placement.Verify(before, installerSettings, installer.Version, Path.Combine(backup.Root, "placement-after.json"),
                () =>
                {
                    backup.Log("Official installer finished with exit code 0; verifying installed files and product.json checksums...");
                    var issues = services.VerifyInstallation(root);
                    if (issues.Count != 0) throw new IOException("Post-install verification failed: " + string.Join("; ", issues));
                    if (!Version.TryParse(IdeEnvironmentScanner.ReadMetadata(root)?.IdeVersion, out actualVersion) || InstallerValidator.Normalize(actualVersion) != installer.Version)
                        throw new IOException("Installed IDE version does not match the verified installer.");
                    if (IdeEnvironmentScanner.IsLegacyUpdater(root)) throw new IOException("Legacy updater shim is still present after installation.");
                    services.InstallationEnvironment.ReconcileRuntimeProtocol(root, before, backup.Log);
                });
            backup.Log($"Placement verified: {verification.EffectiveRoot}; no additional or changed unselected installation detected.");
            var settings = SettingsPatcher.EnsureBackgroundUpdatesDisabled(report.SettingsPath, false);
            ConsoleReporter.WriteStepResult(settings);
            if (!settings.Success) throw new IOException("Installation completed, but updating settings failed: " + settings.Message);
            if (options.LaunchAfter) services.Host.LaunchIde(root);
            File.WriteAllText(Path.Combine(backup.Root, "operation.json"), JsonSerializer.Serialize(new
            {
                State = "verified", Target = root, Version = actualVersion!.ToString(), Backup = backup.Root,
                BeforeVersion = report.Metadata?.IdeVersion, Placement = verification, RecoveryMode = fullBackup ? "full" : "records-only",
                LaunchedFrom = options.LaunchAfter ? Path.Combine(root, IdeEnvironmentScanner.MainExeName) : null
            }, new JsonSerializerOptions { WriteIndented = true }));
            backup.Log("Official installation, core verification, and requested configuration/launch steps completed. Recovery data is retained.");
            if (!fullBackup) Console.WriteLine($"Full backup was skipped. Operation records retained at {backup.Root}; manage successful records with cleanup-backups --ide-dir \"{root}\".");
            completed = new(backup, before, verifiedCopy);
            return 0;
        }
        catch (Exception ex)
        {
            backup.Log("Repair did not complete: " + ex.Message + "; no rollback is claimed. Backup location: " + backup.Root);
            File.WriteAllText(Path.Combine(backup.Root, "failure.txt"), ex.ToString());
            throw;
        }
    }
    internal static bool ConfirmForceCloseProcesses(IReadOnlyList<ProcessMatch> remaining, IUserInteraction interaction)
    {
        Console.WriteLine($"{remaining.Count} target IDE/setup process(es) did not exit within the graceful timeout ({string.Join(", ", remaining.Select(x => $"PID {x.Pid}"))}). Force-closing may lose unsaved changes in Antigravity IDE.");
        while (true)
        {
            var input = interaction.ReadLine("Force-close remaining target process(es)? [y/N] ")?.Trim();
            if (input is null || input.Length == 0 || input.Equals("n", StringComparison.OrdinalIgnoreCase) || input.Equals("no", StringComparison.OrdinalIgnoreCase))
                return false;
            if (input.Equals("y", StringComparison.OrdinalIgnoreCase) || input.Equals("yes", StringComparison.OrdinalIgnoreCase))
            {
                ConsoleReporter.WriteProgress($"Force-closing {remaining.Count} remaining target process(es)...");
                return true;
            }
            Console.WriteLine("Enter y to force-close target processes or n/Enter to cancel.");
        }
    }

    internal static ProcessStartInfo CreateStartInfo(string installer, string root, string log, string? settingsFile = null)
    {
        var info = new ProcessStartInfo(installer) { WorkingDirectory = Path.GetDirectoryName(installer), UseShellExecute = false, CreateNoWindow = true };
        root = WindowsInstallationDiscovery.NormalizeRoot(root);
        foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/SP-", "/CURRENTUSER", "/NORESTART", "/RESTARTEXITCODE=3010", "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS", "/MERGETASKS=!runcode", "/DIR=" + root, "/LOG=" + log,
            "/SAVEINF=" + (settingsFile ?? Path.Combine(Path.GetDirectoryName(log)!, "installer-settings.inf")) }) info.ArgumentList.Add(arg);
        return info;
    }
}
