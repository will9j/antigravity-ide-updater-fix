using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgyIdeFixer;

namespace AgyIdeFixer.Tests;

public static partial class Program
{
    private sealed class FixtureEnvironment(Fixture fixture) : IInstallationEnvironment
    {
        public string DefaultRoot { get; set; } = Path.Combine(fixture.Root, "A_Default");
        public List<string> AdditionalRoots { get; } = [];
        public Func<InstallationInventory, InstallationInventory>? Transform { get; set; }
        public int Reads;
        public int ProtocolRepairCalls;
        public Action? OnProtocolRepair;
        public UserPathSnapshot UserPath = new(null, default);
        public string? MachinePath;
        public UserPathSnapshot ReadUserPath() => UserPath;
        public string? ReadMachinePath() => MachinePath;
        public void WriteUserPath(UserPathSnapshot expected, UserPathSnapshot replacement)
        {
            if (UserPath != expected) throw new IOException("Fixture PATH changed.");
            UserPath = replacement;
        }
        public void ReconcileRuntimeProtocol(string root, PlacementSnapshot before, Action<string> log)
        { ProtocolRepairCalls++; OnProtocolRepair?.Invoke(); }
        public InstallationInventory Read(string? programGroup = null, bool desktopTask = false)
        {
            Reads++;
            var inventory = new InstallationInventory(DefaultRoot, new[] { fixture.Ide }.Concat(AdditionalRoots).ToArray(),
                [new("fixture-user", fixture.Ide, Path.Combine(fixture.Ide, "unins000.exe"), IdeEnvironmentScanner.ReadMetadata(fixture.Ide)?.IdeVersion ?? "2.8.0")],
                [new("fixture-managed-launch", Path.Combine(fixture.Ide, IdeEnvironmentScanner.MainExeName), true)]);
            return Transform?.Invoke(inventory) ?? inventory;
        }
    }

    private static void MakeHealthy(Fixture f, string version = "2.7.0")
    {
        var stage = Path.Combine(f.Ide, "_");
        if (Directory.Exists(stage)) Directory.Move(stage, Path.Combine(f.Root, "retained-stage"));
        CreateIdeTree(f.Ide, version);
        WritePe(Path.Combine(f.Ide, "unins000.exe"));
    }

    private static string SavedSettings(FakeHost host) => host.LastStart!.ArgumentList.Single(a => a.StartsWith("/SAVEINF=", StringComparison.OrdinalIgnoreCase))[9..];

    private static void RunPlacementTests()
    {
        Test("Auto selecting item 2 upgrades healthy custom 2.7 despite default 2.8", () =>
        {
            var f = Fixture.Create(testRoot, "Z_Custom"); f.AddInstaller(); MakeHealthy(f);
            var host = f.Host(); var environment = new FixtureEnvironment(f); CreateIdeTree(environment.DefaultRoot);
            environment.Transform = inventory => host.RunCalls == 0 ? inventory with
            {
                Registrations = [new("fixture-user", environment.DefaultRoot, Path.Combine(environment.DefaultRoot, "unins000.exe"), "2.8.0")],
                LaunchEntries = [new("fixture-managed-launch", Path.Combine(environment.DefaultRoot, IdeEnvironmentScanner.MainExeName), true)]
            } : inventory;
            var original = Fingerprint(environment.DefaultRoot);
            var discovery = new WindowsInstallationDiscovery(() => [new(environment.DefaultRoot, "Fixture default registry"), new(f.Ide, "Fixture custom PATH")]);
            var ui = new ScriptedInteraction("2", "", "");
            var services = SelectionServices(f, discovery, ui, host, environment);
            Assert(AgyIdeFixer.Program.Run(["--settings-path", f.Settings, "--temp-dir", f.Temp, "--launch", "--no-pause", "--backup"], services) == 0, "Auto upgrade failed");
            Assert(host.RunCalls == 1 && ui.Prompts.Any(p => p.StartsWith("Run update for", StringComparison.Ordinal)), "Healthy older version did not recommend update");
            Assert(host.LastStart!.ArgumentList.Contains("/DIR=" + f.Ide) && host.LastStart.ArgumentList.Contains("/CURRENTUSER"), "Custom target/current-user arguments missing");
            Assert(host.LaunchedRoot == f.Ide && IdeEnvironmentScanner.ReadMetadata(f.Ide)?.IdeVersion == "2.8.0", "Selected installation was not updated/launched");
            Assert(Fingerprint(environment.DefaultRoot) == original && !Directory.Exists(environment.DefaultRoot + ".agy-recovery"), "Default installation was modified or backed up");
            using var operation = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.BackupRoot(), "operation.json")));
            Assert(operation.RootElement.GetProperty("State").GetString() == "verified" && operation.RootElement.GetProperty("Placement").GetProperty("EffectiveRoot").GetString() == f.Ide, "Actual destination was not recorded");
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.BackupRoot(), "manifest.json")));
            Assert(manifest.RootElement.GetProperty("InstallDir").GetString() == f.Ide, "Backup did not use the selected installation");
        });
        foreach (var version in new[] { "2.8.0", "2.8", "2.8.0.0" })
        {
            var selected = version;
            Test("Auto normalizes equal version without reinstall: " + selected, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f, selected); var host = f.Host();
                Assert(AgyIdeFixer.Program.Run(f.Args("repair").Skip(1).ToArray(), f.Services(host)) == 0 && host.RunCalls == 0 && host.StopCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Equal version caused reinstall");
            });
        }
        Test("Auto without trusted installer clearly prepares settings only", () =>
        {
            var f = Fixture.Create(testRoot); MakeHealthy(f); var host = f.Host(); var output = new StringWriter(); var previous = Console.Out;
            try
            {
                Console.SetOut(output);
                Assert(AgyIdeFixer.Program.Run(f.Args("repair").Skip(1).ToArray(), f.Services(host)) == 0, "Settings preparation failed");
            }
            finally { Console.SetOut(previous); }
            Assert(host.RunCalls == 0 && output.ToString().Contains("No trusted installer") && output.ToString().Contains("no IDE installation or update"), "Settings-only result was ambiguous");
        });
        Test("Explicit prepare does not upgrade and explicit installer retains repair behavior", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f); var host = f.Host();
            Assert(Execute(f, "prepare", host) == 0 && host.RunCalls == 0, "Explicit prepare installed IDE");
            CliOptions.TryParse(f.Args("repair").Skip(1).Concat(new[] { "--installer-path", f.Installer! }).ToArray(), out var options, out _);
            Assert(AgyIdeFixer.Program.RecommendAction(IdeEnvironmentScanner.Scan(options, f.Services(host)), options) == CliCommand.Repair, "Explicit installer stopped requesting repair");
        });
        Test("Custom update does not create an absent default installation", () =>
        {
            var f = Fixture.Create(testRoot, "Custom App 空白"); f.AddInstaller(); MakeHealthy(f); var host = f.Host(); var environment = new FixtureEnvironment(f);
            Assert(AgyIdeFixer.Program.Run(f.Args("update"), f.Services(host, environment: environment)) == 0, "Custom update failed");
            Assert(!Directory.Exists(environment.DefaultRoot) && host.LastStart!.ArgumentList.Count(a => a.StartsWith("/DIR=")) == 1, "Another destination was created/passed");
        });
        foreach (var mode in new[] { "ignored-dir", "additional-default", "modified-default", "new-location", "wrong-inf", "missing-inf", "wrong-registration", "wrong-registration-version", "wrong-launch", "unchanged-target", "new-default-staging", "same-version-wrong-dir" })
        {
            var selected = mode;
            Test("Placement rejects false installer success: " + selected, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f, selected == "same-version-wrong-dir" ? "2.8.0" : "2.7.0");
                var host = f.Host(); var environment = new FixtureEnvironment(f);
                if (selected is "modified-default" or "same-version-wrong-dir") CreateIdeTree(environment.DefaultRoot);
                switch (selected)
                {
                    case "ignored-dir": case "same-version-wrong-dir": host.InstallRootOverride = environment.DefaultRoot; break;
                    case "wrong-inf": host.SavedDirectoryOverride = environment.DefaultRoot; break;
                    case "unchanged-target":
                        host.SkipInstall = true;
                        environment.Transform = inventory => inventory with { Registrations = [new("fixture-user", f.Ide, Path.Combine(f.Ide, "unins000.exe"), "2.8.0")] };
                        break;
                    default:
                        host.AfterInstall = () =>
                        {
                            switch (selected)
                            {
                                case "additional-default": CreateIdeTree(environment.DefaultRoot); break;
                                case "modified-default": File.AppendAllText(Path.Combine(environment.DefaultRoot, IdeEnvironmentScanner.MainExeName), "changed"); break;
                                case "new-location": var extra = Path.Combine(f.Root, "unexpected"); CreateIdeTree(extra); environment.AdditionalRoots.Add(extra); break;
                                case "missing-inf": File.Delete(SavedSettings(host)); break;
                                case "wrong-registration": environment.Transform = i => i with { Registrations = [new("fixture-user", environment.DefaultRoot, Path.Combine(environment.DefaultRoot, "unins000.exe"), "2.8.0")] }; break;
                                case "wrong-registration-version": environment.Transform = i => i with { Registrations = [new("fixture-user", f.Ide, Path.Combine(f.Ide, "unins000.exe"), "2.7.0")] }; break;
                                case "wrong-launch": environment.Transform = i => i with { LaunchEntries = [new("fixture-managed-launch", Path.Combine(environment.DefaultRoot, IdeEnvironmentScanner.MainExeName), true)] }; break;
                                case "new-default-staging": CreateIdeTree(Path.Combine(environment.DefaultRoot, "_")); break;
                            }
                        };
                        break;
                }
                Assert(AgyIdeFixer.Program.Run(f.Args("repair", "--launch"), f.Services(host, environment: environment)) == 1 && host.LaunchCalls == 0, "Invalid placement was accepted/launched");
                var backup = f.BackupRoot();
                using var operation = JsonDocument.Parse(File.ReadAllText(Path.Combine(backup, "operation.json")));
                Assert(operation.RootElement.GetProperty("State").GetString() != "verified" && File.Exists(Path.Combine(backup, "failure.txt")) && File.Exists(Path.Combine(backup, "placement-after.json")), "Failure evidence missing or marked successful");
                Assert(!BackupManager.List(f.Ide, f.Services()).Single().CanDelete, "Failed-placement backup eligible for cleanup");
            });
        }
        Test("Read-only preview shows selected directory and creates no probe or backup", () =>
        {
            var f = Fixture.Create(testRoot, "Path with spaces 空白"); f.AddInstaller(); MakeHealthy(f); var host = f.Host(); var environment = new FixtureEnvironment(f);
            var before = Fingerprint(f.Root); var output = new StringWriter(); var previous = Console.Out;
            try
            {
                Console.SetOut(output);
                Assert(AgyIdeFixer.Program.Run(f.Args("update", "--dry-run"), f.Services(host, environment: environment)) == 0, "Preview failed");
            }
            finally { Console.SetOut(previous); }
            Assert(host.RunCalls == 0 && host.StopCalls == 0 && environment.Reads == 0 && Fingerprint(f.Root) == before && output.ToString().Contains("/DIR=\"" + f.Ide + "\""), "Preview changed state or omitted target");
        });
        Test("Offline selected target stops without fallback before process actions", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f); var host = f.Host();
            host.OnSnapshot = call => { if (call == 1) Directory.Move(f.Ide, Path.Combine(f.Root, "offline")); };
            Assert(Execute(f, "update", host) == 1 && host.StopCalls == 0 && host.RunCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Offline target fell back or started installation");
        });
        Test("Unwritable target is rejected before backup and process changes", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f); var host = f.Host();
            var directory = new DirectoryInfo(f.Ide); var original = directory.GetAccessControl();
            var restricted = directory.GetAccessControl();
            restricted.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateFiles, AccessControlType.Deny));
            try
            {
                directory.SetAccessControl(restricted);
                Assert(Execute(f, "repair", host) == 1 && host.RunCalls == 0 && host.StopCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Unwritable target allowed installation");
            }
            finally { directory.SetAccessControl(original); }
        });
        Test("Installer arguments survive a real child process with spaces and Unicode", () =>
        {
            var f = Fixture.Create(testRoot, "Custom destination 空白"); MakeHealthy(f);
            var evidence = Path.Combine(f.Root, "argument evidence"); Directory.CreateDirectory(evidence);
            var settings = Path.Combine(evidence, "installer settings.inf"); var output = Path.Combine(evidence, "arguments.json");
            var info = DirectInstallerRunner.CreateStartInfo("unused-fixture.exe", f.Ide + Path.DirectorySeparatorChar, Path.Combine(evidence, "installer.log"), settings);
            info.FileName = Environment.ProcessPath!;
            if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Insert(0, typeof(Program).Assembly.Location);
            var offset = Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            info.ArgumentList.Insert(offset, "--fixture-installer"); info.ArgumentList.Add("--fixture-output=" + output);
            info.Environment["AGY_FIXTURE_ROOT"] = f.Root;
            var exit = new WindowsRepairHost().RunInstallerCore(info, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(2), null);
            Assert(exit.ExitCode == 0 && !exit.TimedOut, "Fixture child failed");
            using var result = JsonDocument.Parse(File.ReadAllText(output));
            Assert(result.RootElement.GetProperty("Directory").GetString() == f.Ide && result.RootElement.GetProperty("CurrentUser").GetBoolean() && InstallerSettingsReader.Read(settings).Directory == f.Ide, "Child did not receive exact selected directory");
        });
        Test("Alternate drive letter keeps backup, update and saved destination on selected path", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var f = Fixture.Create(testRoot); f.AddInstaller(); MakeHealthy(f);
            var volume = Path.Combine(f.Root, "isolated-volume"); Directory.CreateDirectory(volume);
            var physicalTarget = Path.Combine(volume, "Custom destination 空白");
            Assert(PathSafety.Within(physicalTarget, f.Root), "Fixture move escaped test root");
            Directory.Move(f.Ide, physicalTarget);
            using var alias = new FixtureDrive(volume);
            f.Ide = Path.Combine(alias.Root, "Custom destination 空白"); f.Updater = Path.Combine(f.Ide, "tools", "inno_updater.exe");
            var host = f.Host(); var environment = new FixtureEnvironment(f); CreateIdeTree(environment.DefaultRoot);
            var original = Fingerprint(environment.DefaultRoot);
            Assert(AgyIdeFixer.Program.Run(f.Args("update"), f.Services(host, environment: environment)) == 0, "Alternate-drive update failed");
            Assert(Path.GetPathRoot(f.Ide) != Path.GetPathRoot(f.Temp) && host.LastStart!.ArgumentList.Contains("/DIR=" + f.Ide), "Test did not use different drive letters");
            Assert(InstallerSettingsReader.Read(SavedSettings(host)).Directory == f.Ide && f.BackupRoot().StartsWith(alias.Root, StringComparison.OrdinalIgnoreCase), "Update/backup escaped selected drive");
            Assert(Fingerprint(environment.DefaultRoot) == original, "Unselected physical path changed");
        });
        foreach (var content in new[] { "[Other]\r\nDir={ROOT}\r\n", "[Setup]\r\nDir=relative\r\n", "[Setup]\r\nDir=\r\n" })
        {
            var selected = content;
            Test("Missing or relative saved destination is rejected: " + selected.Split('\r')[0], () =>
            {
                var f = Fixture.Create(testRoot); var path = Path.Combine(f.Root, "invalid.inf"); File.WriteAllText(path, selected.Replace("{ROOT}", f.Ide), Encoding.Unicode);
                Throws(() => InstallerSettingsReader.Read(path));
            });
        }
        File.WriteAllText(Path.Combine(testRoot, "placement-acceptance.json"), JsonSerializer.Serialize(new
        {
            ToolVersion = ConsoleReporter.AppVersion, EvidenceType = "isolated-fixtures-and-real-process-argument-roundtrip",
            ExpectedCase = new { SelectedItem = 2, SelectedBefore = "2.7.0", SelectedAfter = "2.8.0", UnselectedDefault = "2.8.0 unchanged" },
            AlternateDriveLetter = "temporary DOS device alias to isolated test artifacts; not a physical cross-volume official install",
            OfficialInstallerCrossMachineAcceptance = "NOT RUN: no isolated Windows VM/Sandbox is configured; requires real official installer before/after evidence",
            RequiredRecoveryEvidence = new[] { "operation.json", "installer-settings.inf", "placement-before.json", "placement-after.json", "installer.log" }
        }, new JsonSerializerOptions { WriteIndented = true }));
    }

    private sealed class FixtureDrive : IDisposable
    {
        private readonly string name, target;
        public string Root => name + "\\";
        public FixtureDrive(string directory)
        {
            var used = Environment.GetLogicalDrives();
            name = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => ((char)c) + ":").Reverse()
                .First(n => !used.Any(d => d.StartsWith(n, StringComparison.OrdinalIgnoreCase)) && QueryDosDevice(n, new StringBuilder(32768), 32768) == 0);
            target = @"\??\" + Path.GetFullPath(directory);
            if (!PathSafety.Within(directory, testRoot)) throw new IOException("Drive fixture must stay inside test artifacts.");
            if (!DefineDosDevice(0x9, name, target)) throw new IOException("Unable to create isolated drive-letter fixture.");
        }
        public void Dispose()
        {
            // Remove only our exact mapping; never remove another drive definition.
            if (!DefineDosDevice(0xf, name, target)) throw new IOException("Unable to remove isolated drive-letter fixture.");
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DefineDosDevice(uint flags, string device, string target);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint QueryDosDevice(string device, StringBuilder target, uint size);
    }

    private static int RunFixtureInstaller(string[] args)
    {
        var root = Environment.GetEnvironmentVariable("AGY_FIXTURE_ROOT");
        if (string.IsNullOrWhiteSpace(root)) return 1;
        var dir = args.Single(a => a.StartsWith("/DIR="))[5..];
        var settings = args.Single(a => a.StartsWith("/SAVEINF="))[9..];
        var output = args.Single(a => a.StartsWith("--fixture-output="))[17..];
        if (!PathSafety.Within(dir, root) || !PathSafety.Within(settings, root) || !PathSafety.Within(output, root)) return 1;
        File.WriteAllText(settings, "[Setup]\r\nDir=" + dir + "\r\nNoIcons=1\r\n", Encoding.Unicode);
        File.WriteAllText(output, JsonSerializer.Serialize(new { Directory = dir, CurrentUser = args.Contains("/CURRENTUSER") }));
        return 0;
    }
}
