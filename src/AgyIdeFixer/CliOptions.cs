namespace AgyIdeFixer;

public sealed record CliOptions(CliCommand Command = CliCommand.Auto, string? IdeDir = null,
    string? SettingsPath = null, string? TempDir = null, string? InstallerPath = null,
    bool Yes = false, bool DryRun = false, bool LaunchAfter = false, bool NoPause = false, bool KillIde = false,
    string? BackupId = null, bool? FullBackup = null)
{
    public static bool TryParse(string[] args, out CliOptions options, out string? error)
    {
        options = new();
        error = null;
        var explicitCommand = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var lower = arg.ToLowerInvariant();
            var command = lower switch
            {
                "status" => CliCommand.Status, "prepare" => CliCommand.Prepare, "repair" => CliCommand.Repair,
                "update" => CliCommand.Update, "restore" => CliCommand.Restore,
                "backups" => CliCommand.Backups, "cleanup-backups" => CliCommand.CleanupBackups,
                "help" or "--help" or "-h" or "/?" => CliCommand.Help,
                "--version" or "-v" => CliCommand.Version, _ => (CliCommand?)null
            };
            if (command is not null)
            {
                if (explicitCommand) { error = "Cannot specify more than one command."; return false; }
                options = options with { Command = command.Value };
                explicitCommand = true;
                continue;
            }
            switch (lower)
            {
                case "--yes": case "-y": options = options with { Yes = true }; continue;
                case "--dry-run": options = options with { DryRun = true }; continue;
                case "--launch": options = options with { LaunchAfter = true }; continue;
                case "--no-pause": options = options with { NoPause = true }; continue;
                case "--kill-ide": options = options with { KillIde = true }; continue;
                case "--backup": case "--no-backup":
                    var fullBackup = lower == "--backup";
                    if (options.FullBackup.HasValue && options.FullBackup.Value != fullBackup)
                    { error = "--backup and --no-backup cannot be combined."; return false; }
                    options = options with { FullBackup = fullBackup }; continue;
            }
            var equal = arg.IndexOf('=');
            var flag = (equal < 0 ? arg : arg[..equal]).ToLowerInvariant();
            if (flag is not ("--ide-dir" or "--settings-path" or "--temp-dir" or "--installer-path" or "--backup-id"))
            { error = $"Unknown argument: {arg}. Legacy updater shim and --gc modes have been removed."; return false; }
            string value;
            if (equal >= 0) value = arg[(equal + 1)..];
            else if (i + 1 < args.Length && !args[i + 1].StartsWith('-')) value = args[++i];
            else { error = $"{flag} requires a path value."; return false; }
            if (string.IsNullOrWhiteSpace(value)) { error = $"{flag} does not accept an empty path."; return false; }
            options = flag switch
            {
                "--ide-dir" => options with { IdeDir = value },
                "--settings-path" => options with { SettingsPath = value },
                "--temp-dir" => options with { TempDir = value },
                "--backup-id" => options with { BackupId = value },
                _ => options with { InstallerPath = value }
            };
        }
        if (options.InstallerPath is not null && options.Command is not (CliCommand.Auto or CliCommand.Status or CliCommand.Repair or CliCommand.Update))
        { error = "--installer-path is only valid for diagnosis, repair, or update."; return false; }
        if (options.FullBackup.HasValue && options.Command is not (CliCommand.Auto or CliCommand.Repair or CliCommand.Update))
        { error = "--backup and --no-backup are only valid for automatic diagnosis, repair, or update."; return false; }
        if (options.BackupId is not null && (options.Command != CliCommand.CleanupBackups || !BackupManager.IsBackupId(options.BackupId)))
        { error = "--backup-id requires cleanup-backups and an exact backup folder identifier (no paths)."; return false; }
        if (options.Command is CliCommand.Backups or CliCommand.CleanupBackups &&
            (options.SettingsPath is not null || options.TempDir is not null || options.KillIde || options.LaunchAfter))
        { error = "Backup management accepts --ide-dir, --backup-id (cleanup only), --yes, --dry-run, and --no-pause."; return false; }
        return true;
    }
}
