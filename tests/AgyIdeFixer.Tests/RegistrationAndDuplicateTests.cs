using System.Text.Json;
using AgyIdeFixer;
using Microsoft.Win32;

namespace AgyIdeFixer.Tests;

public static partial class Program
{
    private static void RunRegistrationAndDuplicateTests()
    {
        Test("Healthy selected files still report conflicting Windows registration", () =>
        {
            var f = Fixture.Create(testRoot);
            MakeHealthy(f);
            Assert(SettingsPatcher.EnsureBackgroundUpdatesDisabled(f.Settings, false).Success, "Fixture settings not protected");
            var environment = new FixtureEnvironment(f);
            var services = f.Services(environment: environment);
            var expected = Fingerprint(f.Root);
            Assert(AgyIdeFixer.Program.Run(f.Args("status"), services) == 0, "Matching Windows registration failed");

            var alternate = environment.DefaultRoot;
            environment.Transform = inventory => inventory with
            {
                Registrations = [new("other-user", alternate, Path.Combine(alternate, "unins000.exe"), "2.8.0")],
                LaunchEntries = [new("other-url", Path.Combine(alternate, IdeEnvironmentScanner.MainExeName), true)]
            };
            Assert(AgyIdeFixer.Program.Run(f.Args("status"), services) == 2, "Other Windows installation went unnoticed");
            var issues = InstallationPlacement.RegistryIssues(environment.Read(), f.Ide, "2.7.0");
            Assert(issues.Count == 2 && issues.All(issue => issue.Contains(alternate) && issue.Contains(f.Ide)), "Mismatch diagnostics omit actual or selected location");
            environment.Transform = inventory => inventory with { Registrations = [inventory.Registrations[0] with { Version = "2.8.0" }] };
            Assert(AgyIdeFixer.Program.Run(f.Args("status"), services) == 2, "Wrong registry version went unnoticed");
            environment.Transform = inventory => inventory with { Registrations = [] };
            Assert(AgyIdeFixer.Program.Run(f.Args("status"), services) == 2, "Missing registration went unnoticed");
            environment.Transform = _ => throw new UnauthorizedAccessException("Fixture registration cannot be read");
            Assert(AgyIdeFixer.Program.Run(f.Args("status"), services) == 1 && Fingerprint(f.Root) == expected,
                "Registry inspection failure was ignored or status wrote files");
        });

        foreach (var scenario in new[] { "remove", "cancel", "wrong-token", "yes", "launch", "dry-run", "skip", "failed-repair", "reboot",
                     "registered", "shortcut", "extra-file", "portable", "junction", "active", "busy", "machine-path", "nested-user-path",
                     "rollback", "partial-delete" })
        {
            Test("Verified duplicate cleanup: " + scenario, () => RunDuplicateCase(scenario));
        }
    }

    private static void RunDuplicateCase(string scenario)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var f = Fixture.Create(testRoot);
        f.AddInstaller();
        MakeHealthy(f, scenario == "skip" ? "2.8.0" : "2.7.0");
        var environment = new FixtureEnvironment(f);
        var duplicate = environment.DefaultRoot;
        CreateIdeTree(duplicate);
        WritePe(Path.Combine(duplicate, "unins000.exe"));
        File.WriteAllText(Path.Combine(duplicate, "unins000.dat"), "fixture uninstall data for the duplicate");
        File.WriteAllText(Path.Combine(f.Ide, "unins000.dat"), "fixture uninstall data for the retained IDE");
        if (scenario == "extra-file") File.WriteAllText(Path.Combine(duplicate, "notes.txt"), "only copy");
        if (scenario == "portable")
        {
            Directory.CreateDirectory(Path.Combine(duplicate, "data"));
            File.Copy(Path.Combine(f.Ide, "data", "personal.txt"), Path.Combine(duplicate, "data", "personal.txt"));
        }
        var outside = Path.Combine(f.Root, "outside");
        if (scenario == "junction")
        {
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "sentinel"), "must survive");
            Assert(RunProcess("cmd.exe", ["/c", "mklink", "/J", Path.Combine(duplicate, "linked"), outside]).Exit == 0, "Fixture junction setup failed");
        }
        var original = Fingerprint(duplicate);
        var bin = Path.Combine(duplicate, "bin");
        var retainedBin = Path.Combine(f.Ide, "bin");
        var nearby = scenario == "nested-user-path" ? bin + "-other" : Path.Combine(duplicate + "-other", "bin");
        var expectedPath = $"%SystemRoot%;;{retainedBin};{nearby};";
        var originalPath = new UserPathSnapshot($"%SystemRoot%;\"{bin}\\\";;{retainedBin};{nearby};", RegistryValueKind.ExpandString);
        environment.UserPath = originalPath;
        if (scenario == "machine-path") environment.MachinePath = bin;
        var host = f.Host();
        if (scenario == "failed-repair") host.Exit = new(5);
        if (scenario == "reboot") host.Exit = new(3010);
        environment.Transform = inventory => scenario switch
        {
            "registered" => inventory with { Registrations = [.. inventory.Registrations, new("duplicate", duplicate, Path.Combine(duplicate, "unins000.exe"), "2.8.0")] },
            "shortcut" => inventory with { LaunchEntries = [.. inventory.LaunchEntries, new("Unmanaged shortcut", Path.Combine(duplicate, IdeEnvironmentScanner.MainExeName), false)] },
            _ => inventory
        };
        if (scenario == "active")
            host.AfterInstall = () => host.Processes = [new(41, 0, Path.Combine(duplicate, IdeEnvironmentScanner.MainExeName), DateTime.UtcNow)];
        Stream? heldFile = null;
        var discovery = new WindowsInstallationDiscovery(() =>
        {
            if (!Directory.Exists(duplicate))
            {
                if (scenario == "rollback") return [];
                if (scenario == "partial-delete" && heldFile is null)
                {
                    var isolated = Directory.GetDirectories(f.Root, "_old_agy-duplicate-*").Single();
                    heldFile = new FileStream(Path.Combine(isolated, "v8_context_snapshot.bin"), FileMode.Open, FileAccess.Read, FileShare.Read);
                }
            }
            return [new(f.Ide, "Fixture selected"), new(duplicate, "Fixture duplicate")];
        });
        using var lockReady = new ManualResetEventSlim();
        using var releaseLock = new ManualResetEventSlim();
        var otherOperation = scenario == "busy" ? Task.Run(() =>
        {
            using var held = InstallationLock.Acquire(duplicate);
            lockReady.Set();
            releaseLock.Wait();
        }) : null;
        if (otherOperation is not null) lockReady.Wait();
        var ui = new ScriptedInteraction("", scenario == "cancel" ? "" : "1",
            scenario == "wrong-token" ? "DELETE" : $"DELETE {duplicate}", "");
        try
        {
            var command = scenario == "skip" ? "update" : "repair";
            var flags = scenario switch { "dry-run" => new[] { "--dry-run" }, "launch" => ["--launch"], _ => [] };
            var args = f.Args(command, flags).Where(arg => scenario == "yes" || arg != "--yes").ToArray();
            var code = AgyIdeFixer.Program.Run(args, SelectionServices(f, discovery, ui, host, environment));
            var expectedCode = scenario switch { "failed-repair" => 1, "reboot" => 3010, _ => 0 };
            Assert(code == expectedCode, "Cleanup changed the repair result");
            var special = scenario is "remove" or "rollback" or "partial-delete";
            if (special)
            {
                using var operation = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.BackupRoot(), "operation.json")));
                Assert(operation.RootElement.GetProperty("State").GetString() == "verified", "Verified repair evidence was lost");
                using var journal = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.BackupRoot(), "duplicate-cleanup.json")));
                var state = scenario switch { "rollback" => "rolled-back", "partial-delete" => "deletion-failed", _ => "removed" };
                var isolated = journal.RootElement.GetProperty("Isolated").GetString()!;
                Assert(journal.RootElement.GetProperty("State").GetString() == state, "Wrong cleanup outcome recorded");
                Assert(Directory.Exists(isolated) == (scenario == "partial-delete"), "Unexpected isolated directory state");
                if (scenario == "partial-delete")
                    Assert(File.Exists(Path.Combine(isolated, "v8_context_snapshot.bin")) && !File.Exists(Path.Combine(isolated, IdeEnvironmentScanner.MainExeName)),
                        "Partial removal did not preserve remaining files");
            }
            if (scenario is "remove" or "partial-delete")
                Assert(!Directory.Exists(duplicate) && environment.UserPath == (originalPath with { Value = expectedPath }), "Duplicate or exact PATH update not applied");
            else
                Assert(Directory.Exists(duplicate) && Fingerprint(duplicate) == original && environment.UserPath == originalPath, "Duplicate or unrelated PATH changed");
            Assert(File.Exists(Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName)), "Cleanup changed the selected IDE");
            if (scenario == "junction") Assert(File.ReadAllText(Path.Combine(outside, "sentinel")) == "must survive", "Junction target touched");
            if (scenario is "yes" or "launch" or "dry-run" or "skip" or "failed-repair" or "reboot" or "registered" or "shortcut")
                Assert(ui.Prompts.All(prompt => !prompt.StartsWith("Select one duplicate", StringComparison.Ordinal)), "Unexpected duplicate prompt");
        }
        finally
        {
            heldFile?.Dispose();
            releaseLock.Set();
            otherOperation?.GetAwaiter().GetResult();
        }
    }
}
