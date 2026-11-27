using System.Runtime.InteropServices;
using System.Text.Json;
using AgyIdeFixer;

namespace AgyIdeFixer.Tests;

public static partial class Program
{
    private static void RunDiscoveryAndCleanupTests()
    {
        Test("PATH discovers custom CLI and merges installation evidence", () =>
        {
            var f = Fixture.Create(testRoot); CreateIdeTree(f.Ide);
            var evidence = WindowsInstallationDiscovery.PathEvidence($"relative-entry;\"{Path.Combine(f.Ide, "bin")}\";{f.Ide}", "Fixture PATH")
                .Append(new(f.Ide + Path.DirectorySeparatorChar, "Fixture shortcut"))
                .Append(new(f.Ide.ToUpperInvariant(), "Fixture running process", true));
            var candidates = WindowsInstallationDiscovery.Collect(evidence);
            Assert(candidates.Count == 1 && candidates[0].Sources.Count == 3 && candidates[0].Running, "Evidence not merged into the custom installation");
        });
        Test("Real shell shortcut reader finds custom installation in isolated folder", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var f = Fixture.Create(testRoot); CreateIdeTree(f.Ide);
            var folder = Path.Combine(f.Root, "shortcuts"); Directory.CreateDirectory(folder);
            var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            object? link = null;
            try
            {
                link = ((dynamic)shell).CreateShortcut(Path.Combine(folder, "Renamed editor.lnk"));
                ((dynamic)link).TargetPath = Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName);
                ((dynamic)link).Save();
                var found = WindowsInstallationDiscovery.Collect(WindowsInstallationDiscovery.ShortcutEvidence([folder]));
                Assert(found.Count == 1 && PathSafety.Same(found[0].InstallDir, f.Ide), "Custom shortcut target was missed");
            }
            finally { if (link is not null) Marshal.FinalReleaseComObject(link); Marshal.FinalReleaseComObject(shell); }
        });
        Test("Select custom installation over running default staging remnant", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); CreateIdeTree(f.Ide);
            var other = Path.Combine(f.Root, "default-remnant"); CreateIdeTree(Path.Combine(other, "_"));
            var before = Fingerprint(other);
            var discovery = FixtureDiscovery(f.Ide, other);
            var candidates = discovery.Discover();
            var index = candidates.Select((c, i) => (c, i)).Single(x => PathSafety.Same(x.c.InstallDir, f.Ide)).i + 1;
            var interaction = new ScriptedInteraction(index.ToString(), "", "");
            var host = f.Host();
            var services = SelectionServices(f, discovery, interaction, host);
            string[] args = ["repair", "--settings-path", f.Settings, "--temp-dir", f.Temp, "--no-pause", "--backup"];
            Assert(AgyIdeFixer.Program.Run(args, services) == 0, "Custom repair failed");
            Assert(host.LastStart!.ArgumentList.Contains("/DIR=" + f.Ide), "Installer was sent to another path");
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.BackupRoot(), "manifest.json")));
            Assert(PathSafety.Same(manifest.RootElement.GetProperty("InstallDir").GetString()!, f.Ide), "Backup source disagreed with selected installation");
            Assert(Fingerprint(other) == before && !Directory.Exists(other + ".agy-recovery"), "Unselected installation was modified");
            Assert(interaction.Prompts.Any(p => p.Contains("permanently delete")), "Post-repair backup choice was missing");
        });
        Test("Multiple installations cannot be auto-selected by yes or read-only commands", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var other = Path.Combine(f.Root, "other"); CreateIdeTree(other);
            var discovery = FixtureDiscovery(f.Ide, other); var host = f.Host(); var ui = new ScriptedInteraction();
            var services = SelectionServices(f, discovery, ui, host); var before = Fingerprint(f.Root);
            foreach (var (command, flags, expected) in new[] { ("repair", new[] { "--yes" }, 1), ("status", Array.Empty<string>(), 2), ("repair", new[] { "--dry-run" }, 2) })
                Assert(AgyIdeFixer.Program.Run(new[] { command, "--settings-path", f.Settings, "--temp-dir", f.Temp, "--no-pause" }.Concat(flags).ToArray(), services) == expected, "Ambiguous selection exit code wrong");
            Assert(ui.Prompts.Count == 0 && host.RunCalls == 0 && host.StopCalls == 0 && Fingerprint(f.Root) == before, "Ambiguous target allowed prompts or mutations");
        });
        Test("Explicit invalid target never invokes discovery or falls back", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            var services = SelectionServices(f, new WindowsInstallationDiscovery(() => throw new Exception("Discovery must not run")), new ScriptedInteraction(), host);
            var missing = Path.Combine(f.Root, "missing");
            Assert(AgyIdeFixer.Program.Run(["repair", "--ide-dir", missing, "--yes", "--no-pause"], services) == 1 && host.RunCalls == 0, "Invalid target fell back");
            Assert(AgyIdeFixer.Program.Run(f.Args("repair"), services) == 0 && host.LastStart!.ArgumentList.Contains("/DIR=" + f.Ide), "Explicit target ignored");
        });
        Test("Manual path entry and cancellation have deterministic behavior", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller();
            var none = new WindowsInstallationDiscovery(() => []);
            var host = f.Host(); var before = Fingerprint(f.Root);
            var cancel = SelectionServices(f, none, new ScriptedInteraction(""), host);
            Assert(AgyIdeFixer.Program.Run(["repair"], cancel) == 1 && Fingerprint(f.Root) == before, "Cancelled target selection changed data");
            var manual = SelectionServices(f, none, new ScriptedInteraction("p", f.Ide, "", ""), host);
            Assert(AgyIdeFixer.Program.Run(["repair", "--settings-path", f.Settings, "--temp-dir", f.Temp, "--backup"], manual) == 0, "Manual custom path failed");
        });
        Test("Recovery copies, nested staging and wrong products cannot be installation candidates", () =>
        {
            var f = Fixture.Create(testRoot);
            var copy = Path.Combine(f.Ide + ".agy-recovery", "retained", "installation"); CreateIdeTree(copy);
            var wrong = Path.Combine(f.Root, "wrong"); CreateIdeTree(wrong);
            File.WriteAllText(Path.Combine(wrong, "resources", "app", "product.json"), "{\"applicationName\":\"antigravity\"}");
            CreateIdeTree(Path.Combine(wrong, "_"));
            var found = WindowsInstallationDiscovery.Collect([new(copy, "copy"), new(Path.Combine(f.Ide, "_"), "stage"), new(wrong, "wrong"), new(f.Ide, "valid parent")]);
            Assert(found.Count == 1 && PathSafety.Same(found[0].InstallDir, f.Ide) && found[0].Metadata is null, "Non-installation candidate accepted");
        });
        Test("Interactive repair can delete its current backup after installer handles are released", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            var interaction = new ScriptedInteraction("", "1", "DELETE");
            var services = SelectionServices(f, new WindowsInstallationDiscovery(() => []), interaction, host);
            var args = f.Args("repair").Where(a => a != "--yes").ToArray();
            Assert(AgyIdeFixer.Program.Run(args, services) == 0 && host.RunCalls == 1, "Repair failed");
            Assert(!Directory.EnumerateDirectories(f.Ide + ".agy-recovery").Any(), "Current backup could not be deleted after repair");
            Assert(File.Exists(Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName)), "Cleanup touched live installation");
        });
        Test("Repair yes retains backup and standalone cleanup yes needs explicit identifier", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot(); var before = Fingerprint(backup);
            Assert(Manage(f, "cleanup-backups", "--yes") == 1 && Fingerprint(backup) == before, "Bare yes deleted a backup");
            Assert(Manage(f, "backups") == 0 && Fingerprint(backup) == before, "Listing mutated backup");
            Assert(Manage(f, "cleanup-backups", "--backup-id", Path.GetFileName(backup), "--dry-run") == 0 && Fingerprint(backup) == before, "Dry-run deleted data");
        });
        Test("Published CLI lists and removes a legacy-format backup with explicit consent", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot(); var id = Path.GetFileName(backup);
            var listed = RunProcess(binary, ["backups", "--ide-dir", f.Ide, "--no-pause"]);
            Assert(listed.Exit == 0 && listed.Output.Contains(id) && listed.Output.Contains("Eligible"), listed.Output);
            var deleted = RunProcess(binary, ["cleanup-backups", "--ide-dir", f.Ide, "--backup-id", id, "--yes", "--no-pause"]);
            Assert(deleted.Exit == 0 && !Directory.Exists(backup) && File.Exists(f.Settings), deleted.Output);
        });
        Test("Cleanup works after original installation directory is removed", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot(); Directory.Move(f.Ide, Path.Combine(f.Root, "retired-installation"));
            Assert(Manage(f, "cleanup-backups", "--backup-id", Path.GetFileName(backup), "--yes") == 0 && !Directory.Exists(backup), "Orphan backup could not be managed");
        });
        Test("Cleanup selection defaults to keep and requires DELETE confirmation", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot();
            foreach (var replies in new[] { new[] { "" }, new[] { "1", "n" }, new[] { "1", "delete" } })
            {
                var services = SelectionServices(f, new WindowsInstallationDiscovery(() => []), new ScriptedInteraction(replies), f.Host());
                Assert(AgyIdeFixer.Program.Run(["cleanup-backups", "--ide-dir", f.Ide], services) == 0 && Directory.Exists(backup), "Unconfirmed deletion occurred");
            }
        });
        foreach (var protection in new[] { "failure", "incomplete", "reboot", "foreign", "escaped", "malformed", "running" })
        {
            var selected = protection;
            Test("Backup cleanup protects " + selected, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
                var backup = f.BackupRoot(); var manifestPath = Path.Combine(backup, "manifest.json"); var operationPath = Path.Combine(backup, "operation.json");
                var host = f.Host();
                switch (selected)
                {
                    case "failure": File.WriteAllText(Path.Combine(backup, "failure.txt"), "fixture failure"); break;
                    case "incomplete": File.Delete(manifestPath); break;
                    case "reboot": File.WriteAllText(operationPath, JsonSerializer.Serialize(new { State = "installer-running", Target = f.Ide })); break;
                    case "foreign": File.WriteAllText(operationPath, JsonSerializer.Serialize(new { State = "verified", Target = f.Root, Backup = backup })); break;
                    case "escaped": File.WriteAllText(manifestPath, JsonSerializer.Serialize(new { InstallDir = f.Ide, State = "backup-complete", Created = DateTimeOffset.Now, Files = new[] { new { Source = f.Settings, Backup = "../outside", Sha256 = new string('a', 64) } } })); break;
                    case "malformed": File.WriteAllText(manifestPath, "["); break;
                    case "running": host.Processes = [new(123, 0, Path.Combine(backup, "installer", "fixture.exe"), DateTime.UtcNow)]; break;
                }
                var before = Fingerprint(backup);
                var result = AgyIdeFixer.Program.Run(["cleanup-backups", "--ide-dir", f.Ide, "--backup-id", Path.GetFileName(backup), "--yes"], f.Services(host));
                Assert(result == 1 && Fingerprint(backup) == before, "Protected backup was changed");
            });
        }
        Test("Cleanup rejects traversal identifiers and wrong installation boundaries", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot(); var before = Fingerprint(backup);
            foreach (var id in new[] { "..", backup, "../" + Path.GetFileName(backup), Path.GetFileName(backup) + "\n" })
                Assert(Manage(f, "cleanup-backups", "--backup-id", id, "--yes") == 1, "Unsafe identifier accepted");
            Assert(AgyIdeFixer.Program.Run(["cleanup-backups", "--ide-dir", f.Ide + "-other", "--backup-id", Path.GetFileName(backup), "--yes"], f.Services()) == 1 && Fingerprint(backup) == before, "Another recovery directory was deleted");
        });
        Test("Cleanup rejects nested and top-level junctions without touching external data", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot(); var outside = Path.Combine(f.Root, "outside"); Directory.CreateDirectory(outside);
            var sentinel = Path.Combine(outside, "keep.txt"); File.WriteAllText(sentinel, "must survive");
            var junction = Path.Combine(backup, "linked-data");
            Assert(RunProcess(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "mklink", "/J", junction, outside]).Exit == 0, "Test junction creation failed");
            Assert(Manage(f, "cleanup-backups", "--backup-id", Path.GetFileName(backup), "--yes") == 1 && File.ReadAllText(sentinel) == "must survive", "Nested junction was traversed");
            var topId = "20000101-000000-" + Guid.NewGuid().ToString("N");
            Assert(RunProcess(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "mklink", "/J", Path.Combine(f.Ide + ".agy-recovery", topId), outside]).Exit == 0, "Top-level junction creation failed");
            Assert(Manage(f, "cleanup-backups", "--backup-id", topId, "--yes") == 1 && File.Exists(sentinel), "Top-level junction was traversed");
        });
        Test("Concurrent cleanup is refused by the repair mutex", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var backup = f.BackupRoot(); using var held = InstallationLock.Acquire(f.Ide);
            var result = Task.Run(() => Manage(f, "cleanup-backups", "--backup-id", Path.GetFileName(backup), "--yes")).GetAwaiter().GetResult();
            Assert(result == 1 && Directory.Exists(backup), "Active repair lock bypassed");
        });
        Test("Cleanup failure does not turn successful repair into failure", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); FileStream? held = null;
            var ui = new ScriptedInteraction("", "1", "DELETE")
            {
                BeforeRead = prompt =>
                {
                    if (prompt.StartsWith("Type DELETE", StringComparison.Ordinal))
                        held = new FileStream(Path.Combine(f.BackupRoot(), "installation", "tools", "inno_updater.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
                }
            };
            try
            {
                var result = AgyIdeFixer.Program.Run(f.Args("repair").Where(a => a != "--yes").ToArray(), SelectionServices(f, new WindowsInstallationDiscovery(() => []), ui, f.Host()));
                Assert(result == 0 && SettingsPatcher.Inspect(f.Settings).State == SettingsProtectionState.ProtectedFalse && Directory.Exists(f.BackupRoot()), "Cleanup error masked repair success");
            }
            finally { held?.Dispose(); }
        });
    }

    private static WindowsInstallationDiscovery FixtureDiscovery(string custom, string other) => new(() =>
        [new(custom, "Fixture custom shortcut"), new(other, "Fixture default/running", true)]);
    private static RepairServices SelectionServices(Fixture f, IInstallationDiscovery discovery, IUserInteraction interaction, FakeHost host, FixtureEnvironment? environment = null) => new()
    {
        Validator = f.Validator, Host = host, Backups = new BackupService(f.Profile, false), Discovery = discovery, Interaction = interaction,
        InstallationEnvironment = environment ?? new FixtureEnvironment(f)
    };
    private static int Manage(Fixture f, string command, params string[] flags) => AgyIdeFixer.Program.Run(
        new[] { command, "--ide-dir", f.Ide, "--no-pause" }.Concat(flags).ToArray(), f.Services());
    private sealed class ScriptedInteraction(params string[] replies) : IUserInteraction
    {
        private readonly Queue<string> remaining = new(replies);
        public bool CanPrompt => true;
        public List<string> Prompts { get; } = [];
        public Action<string>? BeforeRead { get; init; }
        public string? ReadLine(string prompt)
        {
            Prompts.Add(prompt); BeforeRead?.Invoke(prompt);
            return remaining.TryDequeue(out var reply) ? reply : null;
        }
    }
}
