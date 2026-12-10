using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AgyIdeFixer;

internal interface IInstallationDiscovery
{
    IReadOnlyList<InstallationCandidate> Discover();
}

internal sealed record InstallationEvidence(string Path, string Source, bool Running = false);

internal sealed class WindowsInstallationDiscovery(Func<IEnumerable<InstallationEvidence>>? enumerateEvidence = null) : IInstallationDiscovery
{
    public IReadOnlyList<InstallationCandidate> Discover() => Collect(enumerateEvidence?.Invoke() ?? EnumerateEvidence());

    internal static IReadOnlyList<InstallationCandidate> Collect(IEnumerable<InstallationEvidence> evidence)
    {
        var candidates = new Dictionary<string, InstallationCandidate>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in evidence)
        {
            try
            {
                var root = NormalizeRoot(item.Path);
                if (!Directory.Exists(root)) continue;
                var metadata = IdeEnvironmentScanner.ReadMetadata(root);
                if (metadata?.ApplicationName is string productName && productName != "antigravity-ide") continue;
                if (metadata?.ApplicationName != "antigravity-ide") metadata = null;
                var staged = IdeEnvironmentScanner.InspectStagedUpdate(root);
                if (metadata is null && staged.Metadata?.ApplicationName != "antigravity-ide") continue;
                if (candidates.TryGetValue(root, out var previous))
                    candidates[root] = previous with { Sources = previous.Sources.Append(item.Source).Distinct().ToArray(), Running = previous.Running || item.Running };
                else candidates[root] = new(root, metadata, staged, [item.Source], item.Running);
            }
            catch (Exception ex) when (IsDiscoveryError(ex)) { }
        }
        return candidates.Values.OrderBy(c => c.InstallDir, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static string NormalizeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var root = full.TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(root) || PathSafety.Same(full, Path.GetPathRoot(full)!) ||
            PathSafety.Same(full, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            throw new IOException("A drive root or user profile cannot be an IDE installation target.");
        var parts = root.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p.EndsWith(".agy-recovery", StringComparison.OrdinalIgnoreCase) ||
            p.Equals("quarantined-staging", StringComparison.OrdinalIgnoreCase) || p.StartsWith("_old_", StringComparison.OrdinalIgnoreCase)) ||
            Path.GetFileName(root) == "_")
            throw new IOException("Recovery copies and update staging folders cannot be installation targets.");
        PathSafety.NoReparseAncestors(root);
        return root;
    }

    private static bool IsDiscoveryError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        ArgumentException or NotSupportedException or System.Security.SecurityException or COMException;

    private static IEnumerable<InstallationEvidence> EnumerateEvidence()
    {
        var result = new List<InstallationEvidence>();
        void Attempt(Action action) { try { action(); } catch (Exception ex) when (IsDiscoveryError(ex)) { } }
        result.Add(new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Antigravity IDE"), "Default location"));
        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            Attempt(() => result.AddRange(PathEvidence(Environment.GetEnvironmentVariable("PATH", scope), $"PATH ({scope})")));
        if (OperatingSystem.IsWindows())
        {
            Attempt(() => result.AddRange(RegistryEvidence()));
            Attempt(() => result.AddRange(ShortcutEvidence()));
            Attempt(() =>
            {
                foreach (var process in ProcessDiscovery.Snapshot())
                    if (process.ExecutablePath is string path && Path.GetFileName(path).Equals(IdeEnvironmentScanner.MainExeName, StringComparison.OrdinalIgnoreCase))
                        result.Add(new(Path.GetDirectoryName(path)!, "Running IDE", true));
            });
        }
        return result;
    }

    internal static IEnumerable<InstallationEvidence> PathEvidence(string? path, string source)
    {
        var result = new List<InstallationEvidence>();
        foreach (var entry in (path ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var dir = Environment.ExpandEnvironmentVariables(entry.Trim('"'));
                if (!Path.IsPathFullyQualified(dir)) continue;
                if (File.Exists(Path.Combine(dir, IdeEnvironmentScanner.MainExeName))) result.Add(new(dir, source));
                if (Path.GetFileName(dir.TrimEnd('\\', '/')).Equals("bin", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(dir, "antigravity-ide.cmd")))
                    result.Add(new(Path.GetDirectoryName(dir.TrimEnd('\\', '/'))!, source));
            }
            catch (Exception ex) when (IsDiscoveryError(ex)) { }
        }
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<InstallationEvidence> RegistryEvidence()
    {
        var result = new List<InstallationEvidence>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                foreach (var id in IdeEnvironmentScanner.UninstallIds)
                {
                    try
                    {
                        using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + id);
                        if (key?.GetValue("InstallLocation") is string location && !string.IsNullOrWhiteSpace(location))
                            result.Add(new(location.Trim('"'), $"Uninstall registry ({hive}, {view})"));
                        else if (key?.GetValue("UninstallString") is string command && ProcessDiscovery.SplitArguments(command).FirstOrDefault() is string uninstaller)
                            result.Add(new(Path.GetDirectoryName(uninstaller)!, $"Uninstall registry ({hive}, {view})"));
                    }
                    catch (Exception ex) when (IsDiscoveryError(ex)) { }
                }
                using var app = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\App Paths\" + IdeEnvironmentScanner.MainExeName);
                if (app?.GetValue("") is string exe && !string.IsNullOrWhiteSpace(exe))
                    result.Add(new(Path.GetDirectoryName(exe.Trim('"'))!, $"App Paths ({hive}, {view})"));
            }
            catch (Exception ex) when (IsDiscoveryError(ex)) { }
        }
        return result;
    }

    [SupportedOSPlatform("windows")]
    internal static IEnumerable<InstallationEvidence> ShortcutEvidence(IEnumerable<string>? searchFolders = null, bool strict = false)
    {
        var result = new List<InstallationEvidence>();
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        var shellObject = shellType is null ? null : Activator.CreateInstance(shellType);
        if (shellObject is null)
        {
            if (strict) throw new IOException("Unable to inspect Windows shortcuts.");
            return result;
        }
        try
        {
            dynamic shell = shellObject;
            var folders = searchFolders ?? new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
                Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu }
                .Select(Environment.GetFolderPath);
            if (strict && searchFolders is null)
                folders = folders.Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"));
            foreach (var folder in folders.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var stack = new Stack<string>(); stack.Push(folder);
                while (stack.TryPop(out var current))
                {
                    try
                    {
                        PathSafety.NoReparseAncestors(current);
                        foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos())
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                if (strict) throw new IOException($"Shortcut location contains a reparse point: {entry.FullName}");
                                continue;
                            }
                            if (entry is DirectoryInfo) { stack.Push(entry.FullName); continue; }
                            if (!entry.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) continue;
                            object? linkObject = null;
                            try
                            {
                                linkObject = shell.CreateShortcut(entry.FullName);
                                string? target = ((dynamic)linkObject).TargetPath;
                                if (strict && !string.IsNullOrWhiteSpace(target))
                                    result.Add(new(target, entry.FullName));
                                else if (target is not null && string.Equals(Path.GetFileName(target), IdeEnvironmentScanner.MainExeName, StringComparison.OrdinalIgnoreCase))
                                    result.Add(new(Path.GetDirectoryName(target)!, "Desktop/Start menu shortcut"));
                            }
                            catch (Exception ex) when (!strict && IsDiscoveryError(ex)) { }
                            finally { if (linkObject is not null && Marshal.IsComObject(linkObject)) Marshal.FinalReleaseComObject(linkObject); }
                        }
                    }
                    catch (DirectoryNotFoundException) when (strict && current == folder) { }
                    catch (Exception ex) when (!strict && IsDiscoveryError(ex)) { }
                }
            }
        }
        finally { Marshal.FinalReleaseComObject(shellObject); }
        return result;
    }
}

internal static class InstallationSelector
{
    internal static (string? Path, int ExitCode) Select(CliOptions options, RepairServices services, bool allowMissing = false)
    {
        if (options.IdeDir is not null) return Validate(options.IdeDir, allowMissing);
        var candidates = services.Discovery.Discover();
        ConsoleReporter.PrintCandidates(candidates);
        if (candidates.Count == 1) return (candidates[0].InstallDir, 0);
        if (options.Command == CliCommand.Status || options.DryRun || options.Yes || !services.Interaction.CanPrompt)
        {
            Console.Error.WriteLine("Specify --ide-dir explicitly; no installation was selected and no changes were made.");
            return (null, candidates.Count > 1 && (options.Command == CliCommand.Status || options.DryRun) ? 2 : 1);
        }
        while (true)
        {
            var input = services.Interaction.ReadLine("Select an installation number, P to enter a path, or Enter to cancel: ")?.Trim();
            if (string.IsNullOrEmpty(input)) return (null, 1);
            if (int.TryParse(input, out var index) && index > 0 && index <= candidates.Count) return (candidates[index - 1].InstallDir, 0);
            if (input.Equals("p", StringComparison.OrdinalIgnoreCase))
            {
                var path = services.Interaction.ReadLine("Existing IDE installation path: ")?.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(path)) return (null, 1);
                var selection = Validate(path, allowMissing);
                if (selection.Path is not null) return selection;
            }
            else Console.Error.WriteLine("Invalid selection.");
        }
    }

    private static (string? Path, int ExitCode) Validate(string path, bool allowMissing)
    {
        try
        {
            var root = WindowsInstallationDiscovery.NormalizeRoot(path);
            if (allowMissing) return (root, 0);
            var result = IdeEnvironmentScanner.ResolveInstallDir(root);
            if (result.InstallDir is not null) return (result.InstallDir, 0);
            Console.Error.WriteLine(result.Error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Console.Error.WriteLine(ex.Message); }
        return (null, 1);
    }
}
