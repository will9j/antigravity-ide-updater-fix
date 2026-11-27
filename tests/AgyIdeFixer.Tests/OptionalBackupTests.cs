using System.Diagnostics;
using System.Text.Json;
using AgyIdeFixer;

namespace AgyIdeFixer.Tests;

public static partial class Program
{
    private static string[] WithoutBackupChoice(Fixture f, bool interactive = false) => f.Args("repair")
        .Where(a => a != "--backup" && (!interactive || a != "--yes")).ToArray();
    private static string[] SkipFullBackup(Fixture f, params string[] extra) => WithoutBackupChoice(f).Concat(new[] { "--no-backup" }).Concat(extra).ToArray();

    private static void RunOptionalBackupTests()
    {
        Test("Backup flags are explicit, exclusive and limited to install commands", () =>
        {
            foreach (var args in new[] { new[] { "repair", "--backup", "--no-backup" }, new[] { "status", "--backup" }, new[] { "prepare", "--no-backup" }, new[] { "cleanup-backups", "--no-backup" } })
                Assert(!CliOptions.TryParse(args, out _, out _), "Invalid backup policy accepted");
            Assert(CliOptions.TryParse(["repair", "--no-backup"], out var skip, out _) && skip.FullBackup is false, "Skip flag not parsed");
            Assert(CliOptions.TryParse(["update", "--backup"], out var full, out _) && full.FullBackup is true, "Full flag not parsed");
        });
        Test("Unattended yes cannot silently choose backup policy", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); var before = Fingerprint(f.Root);
            Assert(AgyIdeFixer.Program.Run(WithoutBackupChoice(f), f.Services(host)) == 1 && host.RunCalls == 0 && host.StopCalls == 0 && Fingerprint(f.Root) == before, "Unattended missing choice changed state");
        });
        Test("Enter skips full backup and does not ask to delete a nonexistent full backup", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); var ui = new ScriptedInteraction("", "");
            Assert(AgyIdeFixer.Program.Run(WithoutBackupChoice(f, true), SelectionServices(f, new WindowsInstallationDiscovery(() => []), ui, host)) == 0, "Default-skip repair failed");
            Assert(ui.Prompts.Count == 2 && ui.Prompts.Last().Contains("[y/N]"), "Unexpected backup/cleanup prompts");
            AssertRecordsOnly(f, host);
        });
        Test("Explicit yes at backup prompt retains complete verified backup", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); var ui = new ScriptedInteraction("", "y", "");
            Assert(AgyIdeFixer.Program.Run(WithoutBackupChoice(f, true), SelectionServices(f, new WindowsInstallationDiscovery(() => []), ui, host)) == 0, "Full-backup repair failed");
            Assert(File.Exists(Path.Combine(f.BackupRoot(), "installation", "data", "personal.txt")) && File.Exists(Path.Combine(f.BackupRoot(), "extensions-and-profile", "extension.txt")), "Full backup missing source data");
            Assert(BackupManager.List(f.Ide, f.Services()).Single().Kind == "full backup", "Full backup mislabeled");
        });
        Test("Cancelled backup prompt does not start installation", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); var before = Fingerprint(f.Root); var ui = new ScriptedInteraction("");
            Assert(AgyIdeFixer.Program.Run(WithoutBackupChoice(f, true), SelectionServices(f, new WindowsInstallationDiscovery(() => []), ui, host)) == 1 && host.RunCalls == 0 && host.StopCalls == 0 && Fingerprint(f.Root) == before, "Cancelled backup choice changed state");
        });
        Test("No-backup does not read/copy locked IDE and extension payloads", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            using var lockedIde = new FileStream(Path.Combine(f.Ide, "data", "personal.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var lockedExtension = new FileStream(Path.Combine(f.Profile, ".antigravity-ide", "extension.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert(AgyIdeFixer.Program.Run(SkipFullBackup(f), f.Services(host)) == 0, "Skipped backup tried to read protected payloads");
            AssertRecordsOnly(f, host);
        });
        Test("A requested full backup failure never falls back to records-only", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            using var locked = new FileStream(Path.Combine(f.Ide, "data", "personal.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert(Execute(f, "repair", host) == 1 && host.RunCalls == 0, "Full backup failure was bypassed");
            Assert(!File.ReadAllText(Path.Combine(f.BackupRoot(), "recovery.log")).Contains("Full data backup SKIPPED"), "Full backup silently downgraded");
        });
        foreach (var mode in new[] { "failure", "timeout", "reboot", "placement" })
        {
            var selected = mode;
            Test("Records-only protects recovery data after " + selected, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
                if (selected == "failure") host.Exit = new(42);
                if (selected == "timeout") host.Exit = new(1, true);
                if (selected == "reboot") host.Exit = new(3010);
                if (selected == "placement") host.SavedDirectoryOverride = Path.Combine(f.Root, "wrong");
                var result = AgyIdeFixer.Program.Run(SkipFullBackup(f, "--launch"), f.Services(host));
                Assert(result == (selected == "reboot" ? 3010 : 1) && host.LaunchCalls == 0 && !BackupManager.List(f.Ide, f.Services()).Single().CanDelete, "Failed records-only operation was not protected");
            });
        }
        Test("Successful records-only data can be listed and explicitly cleaned", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            Assert(AgyIdeFixer.Program.Run(SkipFullBackup(f), f.Services(host)) == 0, "Repair failed");
            var recovery = f.BackupRoot(); var id = Path.GetFileName(recovery);
            var listed = RunProcess(binary, ["backups", "--ide-dir", f.Ide, "--no-pause"]);
            Assert(listed.Exit == 0 && listed.Output.Contains("operation records (no full backup)"), listed.Output);
            Assert(Manage(f, "cleanup-backups", "--backup-id", id, "--yes") == 0 && !Directory.Exists(recovery) && File.Exists(Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName)), "Records cleanup touched live installation or failed");
        });
        Test("Legacy full backup metadata remains compatible", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); Assert(Execute(f, "repair") == 0, "Repair failed");
            var recovery = f.BackupRoot();
            foreach (var name in new[] { "manifest.json", "operation.json" })
            {
                var path = Path.Combine(recovery, name); var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
                json.Remove("RecoveryMode"); json.Remove("FormatVersion"); File.WriteAllText(path, json.ToJsonString());
            }
            Assert(BackupManager.List(f.Ide, f.Services()).Single().CanDelete, "Legacy full backup was rejected");
        });
        Test("No-backup preview creates neither operation records nor prompts", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); var before = Fingerprint(f.Root);
            Assert(AgyIdeFixer.Program.Run(SkipFullBackup(f, "--dry-run"), f.Services(host)) == 0 && Fingerprint(f.Root) == before && host.RunCalls == 0 && host.StopCalls == 0, "Skip preview mutated state");
        });
        Test("Same-version skip does not require a backup choice", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f, "2.8.0"); var host = f.Host();
            var args = WithoutBackupChoice(f).Select(a => a == "repair" ? "update" : a).ToArray();
            Assert(AgyIdeFixer.Program.Run(args, f.Services(host)) == 0 && host.RunCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "No-op update requested backup policy");
        });
        Test("Records-only still refuses filesystem links before installation", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); var outside = Path.Combine(f.Root, "outside"); Directory.CreateDirectory(outside);
            var link = Path.Combine(f.Profile, ".antigravity-ide", "linked");
            Assert(RunProcess(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "mklink", "/J", link, outside]).Exit == 0, "Test link creation failed");
            Assert(AgyIdeFixer.Program.Run(SkipFullBackup(f), f.Services(host)) == 1 && host.RunCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Link safety was bypassed in records-only mode");
        });
    }

    private static void AssertRecordsOnly(Fixture f, FakeHost host)
    {
        var root = f.BackupRoot();
        foreach (var name in new[] { "installation", "user-data", "extensions-and-profile" })
            Assert(!Directory.Exists(Path.Combine(root, name)), "Skipped backup copied a full source directory");
        Assert(File.Exists(Path.Combine(root, "quarantined-staging", IdeEnvironmentScanner.MainExeName)) && !Directory.Exists(Path.Combine(root, "installation", "_")), "Original stage was lost or duplicated");
        Assert(File.Exists(Path.Combine(root, "settings-before.json")) && File.Exists(Path.Combine(root, "placement-after.json")) && File.Exists(SavedSettings(host)), "Minimal recovery evidence missing");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "manifest.json")));
        Assert(manifest.RootElement.GetProperty("State").GetString() == "recovery-ready" && manifest.RootElement.GetProperty("RecoveryMode").GetString() == "records-only" && manifest.RootElement.GetProperty("Files").GetArrayLength() == 1, "Records mislabeled as a complete backup");
        Assert(BackupManager.List(f.Ide, f.Services()).Single().Kind == "operation records (no full backup)", "Records listing mislabeled");
    }
}
