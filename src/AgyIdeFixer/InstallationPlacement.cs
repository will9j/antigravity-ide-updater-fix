using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace AgyIdeFixer;

internal sealed record InstallRegistration(string Id, string Location, string Uninstaller, string? Version);
internal sealed record InstallLaunchEntry(string Source, string Target, bool Required);
internal sealed record InstallationInventory(string DefaultRoot, IReadOnlyList<string> Roots,
    IReadOnlyList<InstallRegistration> Registrations, IReadOnlyList<InstallLaunchEntry> LaunchEntries);
internal interface IInstallationEnvironment
{
    InstallationInventory Read(string? programGroup = null, bool desktopTask = false);
    InstallationInventory ReadRegistry() => Read();
    InstallationInventory ReadCleanupEntries() => Read();
    UserPathSnapshot ReadUserPath() => throw new NotSupportedException("User PATH editing is unavailable.");
    void WriteUserPath(UserPathSnapshot expected, UserPathSnapshot replacement) => throw new NotSupportedException("User PATH editing is unavailable.");
    string? ReadMachinePath() => null;
    void ReconcileRuntimeProtocol(string root, PlacementSnapshot before, Action<string> log) { }
}

internal sealed class WindowsInstallationEnvironment : IInstallationEnvironment
{
    public void ReconcileRuntimeProtocol(string root, PlacementSnapshot before, Action<string> log)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Protocol registration repair requires Windows.");
        var ownedRoots = before.OtherInstallations.Where(r => r.MainExecutable.Exists && r.Product.Exists &&
            IdeEnvironmentScanner.ReadMetadata(r.Directory)?.ApplicationName == "antigravity-ide").Select(r => r.Directory).Append(root).ToArray();
        RuntimeProtocolRepair.Reconcile(root, ownedRoots, log);
    }

    public InstallationInventory Read(string? programGroup = null, bool desktopTask = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installation placement verification requires Windows.");
        return ReadWindows(programGroup, desktopTask);
    }

    public InstallationInventory ReadRegistry() => OperatingSystem.IsWindows()
        ? ReadWindows(null, false, registryOnly: true) : throw new PlatformNotSupportedException();

    public InstallationInventory ReadCleanupEntries()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var inventory = ReadWindows(null, false, registryOnly: true, allReferences: true);
        var shortcuts = WindowsInstallationDiscovery.ShortcutEvidence(strict: true)
            .Select(entry => new InstallLaunchEntry(entry.Source, entry.Path, true));
        return inventory with { LaunchEntries = inventory.LaunchEntries.Concat(shortcuts).ToArray() };
    }

    public UserPathSnapshot ReadUserPath() => WindowsUserPath.Read();
    public void WriteUserPath(UserPathSnapshot expected, UserPathSnapshot replacement) => WindowsUserPath.Write(expected, replacement);
    public string? ReadMachinePath() => Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine);

    [SupportedOSPlatform("windows")]
    private static InstallationInventory ReadWindows(string? programGroup, bool desktopTask, bool registryOnly = false, bool allReferences = false)
    {
        var roots = registryOnly ? new List<string>() : new WindowsInstallationDiscovery().Discover().Select(c => c.InstallDir).ToList();
        var registrations = new List<InstallRegistration>();
        var launches = new List<InstallLaunchEntry>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            if (registryOnly && !allReferences && hive != RegistryHive.CurrentUser) continue;
            using var key = RegistryKey.OpenBaseKey(hive, view);
            foreach (var id in IdeEnvironmentScanner.UninstallIds)
            {
                using var entry = key.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + id);
                if (entry is null) continue;
                var location = entry.GetValue("InstallLocation") as string;
                var command = entry.GetValue("UninstallString") as string;
                var uninstaller = string.IsNullOrWhiteSpace(command) ? null : ProcessDiscovery.SplitArguments(command).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(location)) location = string.IsNullOrWhiteSpace(uninstaller) ? null : Path.GetDirectoryName(uninstaller);
                if (!string.IsNullOrWhiteSpace(location)) roots.Add(location.Trim('"'));
                var label = hive == RegistryHive.CurrentUser ? $"{view}/{id}" : $"{hive}/{view}/{id}";
                if (hive == RegistryHive.CurrentUser || allReferences)
                    registrations.Add(new(label, location?.Trim('"') ?? "", uninstaller ?? "", entry.GetValue("DisplayVersion") as string));
                if (allReferences)
                {
                    AddIconReference(launches, label, entry.GetValue("DisplayIcon"));
                    if (entry.GetValue("Inno Setup: App Path") is string path)
                        launches.Add(new($"{label} App Path", path, true));
                }
            }
            using var app = key.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + IdeEnvironmentScanner.MainExeName);
            if (app?.GetValue("") is string target && !string.IsNullOrWhiteSpace(target))
            {
                var exe = target.Trim('"');
                roots.Add(Path.GetDirectoryName(exe) ?? throw new IOException("Invalid IDE App Paths registration."));
                if (hive == RegistryHive.CurrentUser || allReferences) launches.Add(new($"App Paths ({hive}, {view})", exe, true));
            }
            if (hive == RegistryHive.CurrentUser || allReferences)
            {
                using var classes = key.OpenSubKey(@"Software\Classes");
                if (classes is not null)
                {
                    var names = classes.GetSubKeyNames().Where(n => n.StartsWith("AntigravityIDE", StringComparison.OrdinalIgnoreCase) ||
                        n.Equals("antigravity-ide", StringComparison.OrdinalIgnoreCase)).Append(@"Applications\Antigravity IDE.exe");
                    foreach (var name in names)
                    {
                        if (allReferences)
                        {
                            using var icon = classes.OpenSubKey(name + @"\DefaultIcon");
                            AddIconReference(launches, $"{hive}/{view}/{name}", icon?.GetValue(""));
                        }
                        using var open = classes.OpenSubKey(name + @"\shell\open\command");
                        if (open?.GetValue("") is not string command || string.IsNullOrWhiteSpace(command)) continue;
                        var executable = ProcessDiscovery.SplitArguments(command).FirstOrDefault() ?? throw new IOException("Invalid IDE open command.");
                        launches.Add(new($"Open command ({hive}, {view}, {name})", executable, true));
                        if (Path.GetFileName(executable).Equals(IdeEnvironmentScanner.MainExeName, StringComparison.OrdinalIgnoreCase))
                            roots.Add(Path.GetDirectoryName(executable) ?? throw new IOException("Invalid IDE open command path."));
                    }
                }
            }
        }
        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Antigravity IDE");
        if (registryOnly) return new(defaultRoot, roots, registrations, launches);
        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Antigravity IDE.lnk");
        var shortcuts = new List<(string Path, bool Required)> { (desktop, desktopTask) };
        if (!string.IsNullOrWhiteSpace(programGroup))
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var group = Path.GetFullPath(Path.Combine(programs, programGroup));
            if (Path.IsPathRooted(programGroup) || !PathSafety.Within(group, programs)) throw new IOException("Installer program group escapes the user's Start menu.");
            shortcuts.Add((Path.Combine(group, "Antigravity IDE.lnk"), true));
        }
        object? shell = null;
        try
        {
            foreach (var shortcut in shortcuts.Where(s => File.Exists(s.Path)))
            {
                PathSafety.NoReparseAncestors(shortcut.Path);
                shell ??= Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Unable to inspect IDE shortcuts."));
                if (shell is null) throw new IOException("Unable to inspect IDE shortcuts.");
                object link = ((dynamic)shell).CreateShortcut(shortcut.Path);
                try { launches.Add(new(shortcut.Path, (string)((dynamic)link).TargetPath, shortcut.Required)); }
                finally { Marshal.FinalReleaseComObject(link); }
            }
        }
        finally { if (shell is not null) Marshal.FinalReleaseComObject(shell); }
        return new(defaultRoot,
            roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), registrations, launches);
    }

    private static void AddIconReference(List<InstallLaunchEntry> launches, string source, object? value)
    {
        if (value is not string path || string.IsNullOrWhiteSpace(path)) return;
        var separator = path.LastIndexOf(',');
        if (separator >= 0 && int.TryParse(path.AsSpan(separator + 1), out _)) path = path[..separator];
        launches.Add(new($"{source} icon", path.Trim().Trim('"'), true));
    }
}

internal sealed record InstallerSettings(string Directory, string? ProgramGroup, bool DesktopTask);
internal static class InstallerSettingsReader
{
    internal static InstallerSettings Read(string path)
    {
        PathSafety.NoReparseAncestors(path);
        if (!File.Exists(path) || new FileInfo(path).Length > 1024 * 1024) throw new IOException("Installer did not save a usable /SAVEINF settings file.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installer settings verification requires Windows.");
        var dir = ReadValue(path, "Dir");
        if (!Path.IsPathFullyQualified(dir)) throw new IOException("Installer settings do not contain an absolute destination directory.");
        var noIcons = ReadValue(path, "NoIcons");
        var group = noIcons == "1" ? null : ReadValue(path, "Group");
        var desktop = ReadValue(path, "Tasks").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(task => task.Equals("desktopicon", StringComparison.OrdinalIgnoreCase));
        return new(Path.GetFullPath(dir).TrimEnd('\\', '/'), group, desktop);
    }

    [SupportedOSPlatform("windows")]
    private static string ReadValue(string file, string name)
    {
        var buffer = new StringBuilder(32768);
        var length = GetPrivateProfileString("Setup", name, "", buffer, (uint)buffer.Capacity, file);
        if (length >= buffer.Capacity - 1) throw new IOException("Installer settings value is too long.");
        return buffer.ToString();
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetPrivateProfileString(string section, string key, string defaultValue, StringBuilder value, uint size, string file);
}

internal sealed record PlacementFile(bool Exists, long Length, DateTime LastWriteUtc, string? Sha256);
internal sealed record PlacementRoot(string Directory, bool Exists, PlacementFile MainExecutable, PlacementFile Product,
    PlacementFile StagedMainExecutable, PlacementFile StagedProduct);
internal sealed record PlacementSnapshot(InstallationInventory Inventory, IReadOnlyList<PlacementRoot> OtherInstallations);
internal sealed record PlacementVerification(string SelectedRoot, string EffectiveRoot, string InstallerVersion, bool OtherInstallationsUnchanged,
    bool RegistrationVerified, bool LaunchEntriesVerified, DateTimeOffset CheckedAt);

internal sealed class InstallationPlacement(string selectedRoot, IInstallationEnvironment environment)
{
    internal string Root { get; } = WindowsInstallationDiscovery.NormalizeRoot(selectedRoot);

    internal static bool MatchesRegistration(InstallRegistration registration, string root, Version version) =>
        Path.IsPathFullyQualified(registration.Location) && PathSafety.Same(registration.Location, root) &&
        Path.IsPathFullyQualified(registration.Uninstaller) && PathSafety.Within(registration.Uninstaller, root) &&
        File.Exists(registration.Uninstaller) &&
        IsUninstallerName(Path.GetFileName(registration.Uninstaller)) &&
        Version.TryParse(registration.Version, out var registered) && InstallerValidator.Normalize(registered) == version;

    internal static bool IsUninstallerName(string name) => System.Text.RegularExpressions.Regex.IsMatch(
        name, @"\Aunins[0-9]{3}\.exe\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static IReadOnlyList<string> RegistryIssues(InstallationInventory inventory, string root, string? version)
    {
        var issues = new List<string>();
        if (inventory.Registrations.Count == 0) issues.Add($"No current-user IDE uninstall registration for {root}.");
        foreach (var registration in inventory.Registrations)
            if (!Version.TryParse(version, out var parsed) || !MatchesRegistration(registration, root, InstallerValidator.Normalize(parsed)))
                issues.Add($"Uninstall registration {registration.Id}: location '{registration.Location}', version '{registration.Version ?? "unknown"}', uninstaller '{registration.Uninstaller}'; expected {root} (IDE {version ?? "unknown"}).");
        var executable = Path.Combine(root, IdeEnvironmentScanner.MainExeName);
        foreach (var launch in inventory.LaunchEntries)
            if (!Path.IsPathFullyQualified(launch.Target) || !PathSafety.Same(launch.Target, executable))
                issues.Add($"{launch.Source} targets '{launch.Target}'; expected '{executable}'.");
        return issues;
    }

    internal void RequireWritableTarget()
    {
        PathSafety.NoReparseAncestors(Root);
        if (!Directory.Exists(Root)) throw new IOException("Selected installation is unavailable; refusing to use another directory.");
        foreach (var directory in new[] { Root, Path.Combine(Root, "resources", "app"), Path.Combine(Root, "tools") }.Where(Directory.Exists))
        {
            PathSafety.NoReparseAncestors(directory);
            var probe = Path.Combine(directory, ".agy-write-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
            using var held = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
    }

    internal PlacementSnapshot Capture()
    {
        var inventory = environment.Read();
        var others = NormalizeRoots(inventory).Where(path => !PathSafety.Same(path, Root)).ToArray();
        foreach (var other in others)
            if (PathSafety.Within(other, Root) || PathSafety.Within(Root, other))
                throw new IOException("Selected and other known installation directories overlap; installation stopped.");
        return new(inventory, others.Select(ReadRoot).ToArray());
    }

    internal PlacementVerification Verify(PlacementSnapshot before, string settingsPath, Version version, string evidencePath,
        Action? validateInstalledFilesAndProtocol = null)
    {
        InstallerSettings? settings = null;
        string? settingsError = null;
        try { settings = InstallerSettingsReader.Read(settingsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { settingsError = ex.Message; }
        var after = environment.Read(settings?.ProgramGroup, settings?.DesktopTask ?? false);
        var roots = NormalizeRoots(after).Concat(before.OtherInstallations.Select(r => r.Directory)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var observations = roots.Where(path => !PathSafety.Same(path, Root)).Select(ReadRoot).ToArray();
        File.WriteAllText(evidencePath, System.Text.Json.JsonSerializer.Serialize(new { Before = before, After = after, OtherInstallations = observations, InstallerSettings = settings, SettingsError = settingsError },
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        if (settings is null) throw new IOException(settingsError ?? "Missing installer destination evidence.");
        if (!PathSafety.Same(settings.Directory, Root)) throw new IOException("Installer destination differs from the selected installation; no success is claimed.");
        foreach (var current in observations)
        {
            var previous = before.OtherInstallations.SingleOrDefault(p => PathSafety.Same(p.Directory, current.Directory));
            if (previous is null)
            {
                if (current.MainExecutable.Exists || current.Product.Exists || current.StagedMainExecutable.Exists || current.StagedProduct.Exists)
                    throw new IOException($"An additional installation was detected at {current.Directory}; backup and evidence are retained.");
            }
            else if (previous.MainExecutable != current.MainExecutable || previous.Product != current.Product ||
                previous.StagedMainExecutable != current.StagedMainExecutable || previous.StagedProduct != current.StagedProduct ||
                (previous.Exists && !current.Exists))
                throw new IOException($"An unselected installation changed at {current.Directory}; backup and evidence are retained.");
        }
        if (!after.Registrations.Any(r => MatchesRegistration(r, Root, version)))
            throw new IOException("Current-user uninstall registration does not confirm the selected directory and version.");
        if (validateInstalledFilesAndProtocol is not null)
        {
            var beforeProtocolRepair = after;
            validateInstalledFilesAndProtocol();
            after = environment.Read(settings.ProgramGroup, settings.DesktopTask);
            File.WriteAllText(evidencePath, System.Text.Json.JsonSerializer.Serialize(new { Before = before, BeforeProtocolRepair = beforeProtocolRepair,
                After = after, OtherInstallations = observations, InstallerSettings = settings, SettingsError = settingsError },
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        foreach (var entry in after.LaunchEntries)
        {
            var previous = before.Inventory.LaunchEntries.FirstOrDefault(e => e.Source.Equals(entry.Source, StringComparison.OrdinalIgnoreCase));
            if ((entry.Required || previous is null || !string.Equals(previous.Target, entry.Target, StringComparison.OrdinalIgnoreCase)) &&
                (!Path.IsPathFullyQualified(entry.Target) || !PathSafety.Same(entry.Target, Path.Combine(Root, IdeEnvironmentScanner.MainExeName))))
                throw new IOException("An installer-managed launch entry does not target the selected installation.");
        }
        return new(Root, settings.Directory, version.ToString(), true, true, true, DateTimeOffset.Now);
    }

    private static IEnumerable<string> NormalizeRoots(InstallationInventory inventory) => inventory.Roots.Append(inventory.DefaultRoot)
        .Select(WindowsInstallationDiscovery.NormalizeRoot).Distinct(StringComparer.OrdinalIgnoreCase);

    internal static PlacementRoot ReadRoot(string root)
    {
        PathSafety.NoReparseAncestors(root);
        var attributes = ReadAttributes(root);
        if (attributes is not null && (attributes.Value & FileAttributes.Directory) == 0) throw new IOException("Known installation location is not a directory.");
        return new(root, attributes is not null, ReadFile(Path.Combine(root, IdeEnvironmentScanner.MainExeName)),
            ReadFile(Path.Combine(root, "resources", "app", "product.json")),
            ReadFile(Path.Combine(root, "_", IdeEnvironmentScanner.MainExeName)), ReadFile(Path.Combine(root, "_", "resources", "app", "product.json")));
    }

    private static PlacementFile ReadFile(string path)
    {
        PathSafety.NoReparseAncestors(path);
        var attributes = ReadAttributes(path);
        if (attributes is null) return new(false, 0, default, null);
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("Installation evidence must be a regular file.");
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new(true, held.Length, File.GetLastWriteTimeUtc(path), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(held)));
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
