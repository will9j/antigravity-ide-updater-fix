using AgyIdeFixer;

namespace AgyIdeFixer.Tests;

public static partial class Program
{
    private static void RunRuntimeProtocolTests()
    {
        Test("Runtime URL protocol moves only a known IDE executable and preserves arguments", () =>
        {
            var f = Fixture.Create(testRoot, "Custom 空白"); var old = Path.Combine(f.Root, "Old installation");
            var suffix = " \"--open-url\" \"--\" \"%1\"";
            var command = "\"" + Path.Combine(old, IdeEnvironmentScanner.MainExeName) + "\"" + suffix;
            var expected = "\"" + Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName) + "\"" + suffix;
            Assert(RuntimeProtocolRepair.RelocateCommand(command, f.Ide, [old]) == expected, "Protocol arguments changed");
            Assert(RuntimeProtocolRepair.RelocateCommand(expected, f.Ide, [old]) is null, "Correct handler was rewritten");
        });
        foreach (var mode in new[] { "foreign-executable", "unknown-installation", "unexpected-switch", "missing-url", "relative-executable" })
        {
            var selected = mode;
            Test("Runtime URL protocol refuses unrecognized command: " + selected, () =>
            {
                var f = Fixture.Create(testRoot); var old = Path.Combine(f.Root, "Old");
                var exe = Path.Combine(old, IdeEnvironmentScanner.MainExeName);
                var suffix = " --open-url -- \"%1\"";
                if (selected == "foreign-executable") exe = Path.Combine(old, "other.exe");
                if (selected == "unknown-installation") exe = Path.Combine(f.Root, "unknown", IdeEnvironmentScanner.MainExeName);
                if (selected == "unexpected-switch") suffix = " --inspect -- \"%1\"";
                if (selected == "missing-url") suffix = " --open-url --";
                if (selected == "relative-executable") exe = IdeEnvironmentScanner.MainExeName;
                Throws(() => RuntimeProtocolRepair.RelocateCommand("\"" + exe + "\"" + suffix, f.Ide, [old]));
            });
        }
        Test("Runtime protocol reconciliation follows placement and core checks then re-verifies launch entries", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f); var host = f.Host(); var environment = new FixtureEnvironment(f);
            CreateIdeTree(environment.DefaultRoot); var oldDefault = Fingerprint(environment.DefaultRoot);
            var repaired = false; var coreChecked = false;
            environment.Transform = inventory => inventory with { LaunchEntries = [new("runtime-url-protocol", Path.Combine(repaired ? f.Ide : environment.DefaultRoot, IdeEnvironmentScanner.MainExeName), true)] };
            environment.OnProtocolRepair = () => { Assert(coreChecked, "Protocol changed before core verification"); repaired = true; };
            var services = f.Services(host, verify: root => { coreChecked = true; return InstallationVerifier.Verify(root); }, environment: environment);
            Assert(AgyIdeFixer.Program.Run(SkipFullBackup(f, "--launch"), services) == 0 && host.LaunchCalls == 1 && environment.ProtocolRepairCalls == 1, "Protocol repair did not finish safely");
            Assert(Fingerprint(environment.DefaultRoot) == oldDefault && File.ReadAllText(Path.Combine(f.BackupRoot(), "placement-after.json")).Contains("BeforeProtocolRepair"), "Other installation changed or evidence missing");
        });
        foreach (var mode in new[] { "wrong-destination", "invalid-core", "protocol-write-failure" })
        {
            var selected = mode;
            Test("Runtime protocol reconciliation protects failed repair: " + selected, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f); var host = f.Host(); var environment = new FixtureEnvironment(f);
                if (selected == "wrong-destination") host.SavedDirectoryOverride = environment.DefaultRoot;
                if (selected == "protocol-write-failure") environment.OnProtocolRepair = () => throw new IOException("Fixture protocol is unwritable");
                var services = f.Services(host, verify: selected == "invalid-core" ? _ => ["invalid core"] : null, environment: environment);
                Assert(AgyIdeFixer.Program.Run(SkipFullBackup(f, "--launch"), services) == 1 && host.LaunchCalls == 0 && !BackupManager.List(f.Ide, services).Single().CanDelete, "Protocol failure allowed success/cleanup");
                Assert(environment.ProtocolRepairCalls == (selected == "protocol-write-failure" ? 1 : 0), "Protocol was changed before placement/core passed");
            });
        }
    }
}
