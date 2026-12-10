using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AgyIdeFixer;

public static class ConsoleReporter
{
    public const string AppName = "antigravity-ide-updater-fix";
    public static string AppVersion => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.2.4";

    public static void WriteProgress(string message) => Console.WriteLine($"[{DateTimeOffset.Now:O}] {message}");

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes} B"),
        < 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KiB"),
        < 1024L * 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F1} MiB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GiB")
    };

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);
    public static bool ShouldPause(CliOptions options)
    {
        if (!OperatingSystem.IsWindows() || options.NoPause || options.Yes || Console.IsInputRedirected) return false;
        return GetConsoleProcessList(new uint[4], 4) == 1;
    }
    public static void PrintDiagnosis(DiagnosisReport report)
    {
        Console.WriteLine($"{AppName} v{AppVersion} — Official Installer Recovery");
        Console.WriteLine($"Install dir: {report.InstallDir ?? report.Error}");
        Console.WriteLine($"Status: {(report.Healthy ? "Core file verification passed" : "Recovery needed")}; {IdeEnvironmentScanner.FormatVersion(report.Metadata)}");
        Console.WriteLine($"Staging (_): {report.StagedUpdate.State}; {IdeEnvironmentScanner.FormatVersion(report.StagedUpdate.Metadata)} (backed up only, never applied directly)");
        Console.WriteLine($"Update setting: {report.SettingsState}; {report.SettingsPath}");
        Console.WriteLine($"Updater: {(report.LegacyUpdater ? "Legacy shim detected; restoration required" : "Official updater preserved")}");
        Console.WriteLine($"Target processes: IDE {report.IdeProcesses.Count}; Setup {report.SetupProcesses.Count}");
        foreach (var installer in report.Installers) Console.WriteLine($"Trusted installer: {installer.PackagePath} / {installer.Version} / SHA256 {installer.Sha256}");
        foreach (var error in report.InstallerErrors) Console.WriteLine($"Rejected installer: {error}");
        foreach (var issue in report.HealthIssues) Console.WriteLine($"Check: {issue}");
        if (report.Error is not null) Console.WriteLine($"Diagnosis error: {report.Error}");
    }
    public static void PrintCandidates(IReadOnlyList<InstallationCandidate> candidates)
    {
        Console.WriteLine($"Detected IDE installations: {candidates.Count}");
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            Console.WriteLine($"  {i + 1}. {candidate.InstallDir}");
            Console.WriteLine($"     {IdeEnvironmentScanner.FormatVersion(candidate.Metadata ?? candidate.StagedUpdate.Metadata)}; " +
                $"{(candidate.Metadata is null ? "staging only" : "installed")}; {(candidate.Running ? "running" : "not observed running")}");
            Console.WriteLine($"     Sources: {string.Join(", ", candidate.Sources)}");
        }
    }
    public static void WriteStepResult(OperationResult result)
    {
        Console.WriteLine($"[{(result.Success ? "OK" : "FAIL")}] {result.Message}");
        foreach (var line in result.Details) Console.WriteLine("  " + line);
    }
    public static void PrintHelp() => Console.WriteLine($"""
        {AppName} v{AppVersion} — Windows x64 Official Installer Recovery
        Usage: {AppName} [status|prepare|repair|update|restore|backups|cleanup-backups] [options]
          (none)   Recommend repair, update to a newer trusted installer, or settings-only preparation
          status   Read-only file and Windows registration diagnosis; exit 0 healthy, 2 action needed, 1 error
          prepare  Disable Windows background staged updates only; keeps official updater and notifications
          repair   Verify signature, choose optional full backup, preserve _, install, verify, and configure
          update   Same as repair; refuses downgrades and skips reinstall if already healthy on same version
          restore  Restore only the setting modified by this tool and any recognized legacy updater backup
          backups  List recovery backups, sizes, outcomes, and cleanup eligibility (read-only)
          cleanup-backups  Permanently delete explicitly selected successful recovery backups
        Options:
          --ide-dir <path>         Existing, verified Antigravity IDE installation directory
          --settings-path <path>   Explicit JSONC settings.json path
          --temp-dir <path>        Cache root directory; searches only antigravity-stable-user-x64
          --installer-path <path>  Explicit official installer path; still verified for signature and version
          --backup-id <id>         Exact folder identifier for cleanup-backups (never a path)
          --backup                 Create a full verified backup before installation
          --no-backup              Skip full data copying; retain settings/registry snapshots and operation records
          --dry-run                Preview actions without creating backups or modifying files/processes
          --kill-ide               Allow terminating verified target IDE/setup processes without prompting
          --launch                 Launch Antigravity IDE after verified repair/update
          -y, --yes                Confirm action; does not choose installation, backup policy, force-kill, or offer duplicate removal
          --no-pause               Do not wait for Enter before exiting
          --help / --version       Show help or version
        Multiple installations require an interactive choice or --ide-dir; running/default locations have no priority.
        Installation is pinned to the selected path; /SAVEINF, other installation locations, and registration are checked before success.
        After a verified interactive installation, an eligible duplicate can be removed by typing DELETE followed by its full path.
        No duplicate cleanup prompt with --yes, --dry-run, --launch, redirected input, or a skipped reinstall.
        Full backup prompt defaults to No. Unattended installation requires --backup or --no-backup explicitly.
        Backups are kept in <install-dir>.agy-recovery. Successful backups can be permanently deleted after confirmation.
        cleanup-backups --yes requires --ide-dir and --backup-id. Failed/incomplete/in-use backups are protected.
        Legacy updater shims, manual _ swaps, and --gc mode have been removed. Exit 3010 means reboot required (no auto-reboot).
        """);
}
