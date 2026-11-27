using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AgyIdeFixer;

internal static class RuntimeProtocolRepair
{
    // This protocol is registered by the IDE at runtime, so setup can leave an older copy's command behind.
    [SupportedOSPlatform("windows")]
    internal static void Reconcile(string root, IReadOnlyList<string> ownedRoots, Action<string> log)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view);
            using var protocol = user.OpenSubKey(@"Software\Classes\antigravity-ide", true);
            if (protocol is null) continue; // Do not create a new handler or change other URL schemes.
            using var command = protocol.OpenSubKey(@"shell\open\command", true);
            if (command?.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string previous) continue;
            var replacement = RelocateCommand(previous, root, ownedRoots);
            if (replacement is null) continue;
            if (!protocol.GetValueNames().Contains("URL Protocol", StringComparer.OrdinalIgnoreCase) || command.GetValueKind("") != RegistryValueKind.String)
                throw new IOException("Existing IDE URL protocol has an unexpected registration format; it was not changed.");
            // Compare again immediately before writing; unexpected concurrent changes must not be overwritten.
            if (command.GetValue("") as string != previous) throw new IOException("IDE URL protocol changed during repair.");
            command.SetValue("", replacement, RegistryValueKind.String);
            using var icon = protocol.OpenSubKey("DefaultIcon", true);
            if (icon is not null) icon.SetValue("", "\"" + Path.Combine(root, IdeEnvironmentScanner.MainExeName) + "\",0", RegistryValueKind.String);
            log($"Existing current-user antigravity-ide URL protocol migrated to {root}; original registry snapshot retained.");
        }
    }

    internal static string? RelocateCommand(string command, string root, IReadOnlyList<string> ownedRoots)
    {
        var arguments = ProcessDiscovery.SplitArguments(command).ToArray();
        if (arguments.Length > 0 && Path.IsPathFullyQualified(arguments[0]) &&
            PathSafety.Same(arguments[0], Path.Combine(root, IdeEnvironmentScanner.MainExeName))) return null;
        if (arguments.Length != 4 || arguments[1] != "--open-url" || arguments[2] != "--" || arguments[3] != "%1" ||
            !Path.IsPathFullyQualified(arguments[0]) ||
            !ownedRoots.Any(known => PathSafety.Same(arguments[0], Path.Combine(known, IdeEnvironmentScanner.MainExeName))))
            throw new IOException("Existing IDE URL protocol is not a recognized command from a known IDE installation; it was not changed.");
        var match = Regex.Match(command, "^\\s*(?:\"[^\"]+\"|\\S+)(?<tail>\\s+.*)$", RegexOptions.Singleline);
        if (!match.Success) throw new IOException("Unable to preserve IDE URL protocol arguments; it was not changed.");
        return "\"" + Path.Combine(root, IdeEnvironmentScanner.MainExeName) + "\"" + match.Groups["tail"].Value;
    }
}
