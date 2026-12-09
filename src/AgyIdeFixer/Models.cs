using System.Diagnostics;

namespace AgyIdeFixer;

public enum CliCommand { Auto, Status, Prepare, Repair, Update, Restore, Help, Version, Backups, CleanupBackups }
public enum StagingState { None, Candidate, Incomplete }
public enum SettingsProtectionState { MissingFile, Unprotected, ProtectedFalse, AccessDenied, InvalidJson }
public sealed record ProductMetadata(string? IdeVersion, string? CoreVersion, string? Commit, string? ApplicationName);
public sealed record StagedUpdateInfo(StagingState State, string StagingDir, ProductMetadata? Metadata, string? ValidationIssue);
public sealed record ValidatedInstaller(string PackagePath, Version Version, string Sha256);
public sealed record ProcessMatch(int Pid, int ParentPid, string? ExecutablePath, DateTime StartTimeUtc, string? CommandLine = null);
public sealed record InstallationCandidate(string InstallDir, ProductMetadata? Metadata, StagedUpdateInfo StagedUpdate,
    IReadOnlyList<string> Sources, bool Running);
public sealed record DiagnosisReport(string? InstallDir, string? Error, bool Healthy, ProductMetadata? Metadata,
    StagedUpdateInfo StagedUpdate, IReadOnlyList<ValidatedInstaller> Installers, IReadOnlyList<string> InstallerErrors,
    SettingsProtectionState SettingsState, string SettingsPath, bool LegacyUpdater,
    IReadOnlyList<ProcessMatch> IdeProcesses, IReadOnlyList<ProcessMatch> SetupProcesses, IReadOnlyList<string> HealthIssues);
public sealed record OperationResult(bool Success, string Message, IReadOnlyList<string> Details);
internal sealed record InstallerExit(int ExitCode, bool TimedOut = false);
internal interface IInstallerValidator { ValidatedInstaller Validate(string path, Version? minimumVersion); }
internal interface IRepairHost
{
    IReadOnlyList<ProcessMatch> GetProcesses();
    void StopProcesses(IReadOnlyList<ProcessMatch> processes, bool force, Func<IReadOnlyList<ProcessMatch>, bool>? confirmForceKill = null);
    InstallerExit RunInstaller(ProcessStartInfo startInfo, TimeSpan timeout, Action<TimeSpan>? onHeartbeat = null);
    void LaunchIde(string installDir);
}
internal sealed class RepairServices
{
    internal IInstallerValidator Validator { get; init; } = new InstallerValidator();
    internal IRepairHost Host { get; init; } = new WindowsRepairHost();
    internal BackupService Backups { get; init; } = new();
    internal IInstallationDiscovery Discovery { get; init; } = new WindowsInstallationDiscovery();
    internal IUserInteraction Interaction { get; init; } = new ConsoleUserInteraction();
    internal IInstallationEnvironment InstallationEnvironment { get; init; } = new WindowsInstallationEnvironment();
    internal Func<string, IReadOnlyList<string>> VerifyInstallation { get; init; } = InstallationVerifier.Verify;
    internal TimeSpan InstallerTimeout { get; init; } = TimeSpan.FromMinutes(10);
}
