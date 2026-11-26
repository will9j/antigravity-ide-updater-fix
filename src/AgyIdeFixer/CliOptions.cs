namespace AgyIdeFixer;

public sealed record CliOptions(CliCommand Command = CliCommand.Auto, string? IdeDir = null,
    string? SettingsPath = null, string? TempDir = null, string? InstallerPath = null,
    bool Yes = false, bool DryRun = false, bool LaunchAfter = false, bool NoPause = false, bool KillIde = false)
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
            }
            var equal = arg.IndexOf('=');
            var flag = (equal < 0 ? arg : arg[..equal]).ToLowerInvariant();
            if (flag is not ("--ide-dir" or "--settings-path" or "--temp-dir" or "--installer-path"))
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
                _ => options with { InstallerPath = value }
            };
        }
        if (options.InstallerPath is not null && options.Command is not (CliCommand.Auto or CliCommand.Status or CliCommand.Repair or CliCommand.Update))
        { error = "--installer-path is only valid for diagnosis, repair, or update."; return false; }
        return true;
    }
}
