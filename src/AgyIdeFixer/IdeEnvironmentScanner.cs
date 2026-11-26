using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace AgyIdeFixer;

public static class IdeEnvironmentScanner
{
    public const string MainExeName = "Antigravity IDE.exe";
    internal static readonly string[] UninstallIds = ["{AA73B3E3-C6C8-45C8-B1DC-4AE56C751432}_is1", "{BEE6BE00-C896-407F-9BF9-C566EB74E37C}_is1", "{057BEF68-E891-4AD8-871C-3C9893C9F8A7}_is1", "{4841970B-1B53-4CBA-9308-BEBC95883104}_is1"];
    internal const string LegacyMarker = "agy-ide-fixer-safe-inno-updater-v1";
    internal static DiagnosisReport Scan(CliOptions options, RepairServices services)
    {
        var (root, error) = ResolveInstallDir(options.IdeDir);
        var settings = Path.GetFullPath(options.SettingsPath ?? GetDefaultSettingsPath());
        var staged = root is null ? new(StagingState.None, "", null, null) : InspectStagedUpdate(root);
        var metadata = root is null ? null : ReadMetadata(root);
        var health = root is null ? new[] { error ?? "Installation directory not found." } : services.VerifyInstallation(root);
        var (settingsState, _, settingsError) = SettingsPatcher.Inspect(settings);
        var minimumText = metadata?.IdeVersion ?? staged.Metadata?.IdeVersion;
        Version.TryParse(minimumText, out var minimum);
        var installers = new List<ValidatedInstaller>();
        var installerErrors = new List<string>();
        var temp = Path.GetFullPath(options.TempDir ?? Path.GetTempPath());
        var candidates = options.InstallerPath is not null ? new[] { Path.GetFullPath(options.InstallerPath) }
            : ScanCachedInstallerPaths(temp);
        foreach (var candidate in candidates)
        {
            try { installers.Add(services.Validator.Validate(candidate, minimum)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.Cryptography.CryptographicException)
            { installerErrors.Add($"{Path.GetFileName(candidate)}: {ex.Message}"); }
        }
        var processes = root is null ? [] : services.Host.GetProcesses();
        return new(root, error ?? (settingsState is SettingsProtectionState.InvalidJson or SettingsProtectionState.AccessDenied ? settingsError : null),
            health.Count == 0, metadata, staged, installers.OrderByDescending(x => x.Version).ThenBy(x => x.PackagePath, StringComparer.OrdinalIgnoreCase).ToArray(),
            installerErrors, settingsState, settings, root is not null && IsLegacyUpdater(root),
            root is null ? [] : ProcessDiscovery.MatchIde(processes, root),
            root is null ? [] : ProcessDiscovery.MatchSetups(processes, root, candidates), health);
    }
    public static string GetDefaultSettingsPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Antigravity IDE", "User", "settings.json");
    public static (string? InstallDir, string? Error) ResolveInstallDir(string? explicitDir)
    {
        var candidates = string.IsNullOrWhiteSpace(explicitDir)
            ? EnumerateDefaultInstallDirs()
            : [explicitDir];
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var full = Path.GetFullPath(candidate);
            var root = PathSafety.Same(full, Path.GetPathRoot(full)!) ? full : full.TrimEnd('\\', '/');
            if (!Directory.Exists(root)) continue;
            PathSafety.NoReparseAncestors(root);
            if (PathSafety.Same(root, Path.GetPathRoot(root)!) || PathSafety.Same(root, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))) continue;
            var installed = ReadMetadata(root);
            var staged = ReadMetadata(Path.Combine(root, "_"));
            if (installed?.ApplicationName == "antigravity-ide" || staged?.ApplicationName == "antigravity-ide") return (root, null);
        }
        return (null, "Safety refusal: no Antigravity IDE installation with matching product identity was found; empty directories and the standalone Antigravity App are not accepted.");
    }
    private static IEnumerable<string> EnumerateDefaultInstallDirs()
    {
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Antigravity IDE");
        if (OperatingSystem.IsWindows())
            foreach (var dir in RegistryInstallDirs()) yield return dir;
    }
    [SupportedOSPlatform("windows")]
    internal static IEnumerable<string> RegistryInstallDirs(Func<RegistryKey, string, string?>? readLocation = null)
    {
        readLocation ??= (hive, subKeyPath) =>
        {
            using var key = hive.OpenSubKey(subKeyPath);
            return key?.GetValue("InstallLocation") as string;
        };
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var id in UninstallIds)
        {
            string? path;
            try { path = readLocation(hive, @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + id); }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { continue; }
            if (!string.IsNullOrWhiteSpace(path)) yield return path;
        }
    }
    public static ProductMetadata? ReadMetadata(string root)
    {
        try
        {
            using var product = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "resources", "app", "product.json")));
            var p = product.RootElement;
            string? Read(string name) => p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new(Read("ideVersion"), Read("version"), Read("commit"), Read("applicationName"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }
    public static StagedUpdateInfo InspectStagedUpdate(string root)
    {
        var stage = Path.Combine(root, "_");
        if (!Directory.Exists(stage)) return new(StagingState.None, stage, null, null);
        var metadata = ReadMetadata(stage);
        var state = metadata?.ApplicationName == "antigravity-ide" && File.Exists(Path.Combine(stage, MainExeName)) ? StagingState.Candidate : StagingState.Incomplete;
        return new(state, stage, metadata, "For diagnosis and backup only; never swapped into place automatically.");
    }
    internal static IReadOnlyList<string> ScanCachedInstallerPaths(string temp)
    {
        var cache = Path.Combine(temp, "antigravity-stable-user-x64");
        if (!Directory.Exists(cache)) return [];
        PathSafety.NoReparseAncestors(cache);
        return Directory.GetFiles(cache, "AntigravitySetup-stable-*.exe");
    }
    internal static bool IsLegacyUpdater(string root)
    {
        var path = Path.Combine(root, "tools", "inno_updater.exe");
        return File.Exists(path) && new FileInfo(path).Length < 10 * 1024 * 1024 && File.ReadAllBytes(path).AsSpan().IndexOf("agy-ide-fixer-safe-inno-updater-v1"u8) >= 0;
    }
    public static string FormatVersion(ProductMetadata? value) => value is null ? "unknown" : $"IDE {value.IdeVersion ?? "?"} / Core {value.CoreVersion ?? "?"} / {value.Commit ?? "?"}";
}
