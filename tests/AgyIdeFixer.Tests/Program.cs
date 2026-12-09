using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AgyIdeFixer;

namespace AgyIdeFixer.Tests;

public static partial class Program
{
    private static string binary = "", testRoot = "";
    private static int passed, failed;
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--fixture-installer") return RunFixtureInstaller(args[1..]);
        binary = Path.GetFullPath(args[0]);
        testRoot = Path.GetFullPath(Path.Combine("artifacts", "tests-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(testRoot);
        Test("Published EXE version and help", () =>
        {
            var version = Cli("--version"); Assert(version.Exit == 0 && version.Output.Contains("antigravity-ide-updater-fix 1.2.3"), version.Output);
            var help = Cli("--help");
            Assert(help.Exit == 0 && help.Output.Contains("antigravity-ide-updater-fix v1.2.3") && help.Output.Contains("--installer-path"), "Help must document app name, version, and installer source");
            Assert(!help.Output.Any(c => c >= 0x4E00 && c <= 0x9FFF), "CLI help must be in English");
        });
        Test("Published EXE starts without shared runtime lookup", () =>
        {
            var emptyRuntime = Path.Combine(testRoot, "empty-dotnet"); Directory.CreateDirectory(emptyRuntime);
            var info = new ProcessStartInfo(binary) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("--version");
            info.Environment["DOTNET_ROOT"] = emptyRuntime; info.Environment["DOTNET_ROOT_X64"] = emptyRuntime; info.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
            Assert(process.WaitForExit(30000), "Self-contained startup timeout"); Task.WaitAll(output, errors);
            Assert(process.ExitCode == 0 && output.Result.Contains("antigravity-ide-updater-fix 1.2.3"), errors.Result);
        });
        Test("Reject legacy updater and gc switches", () =>
        {
            Assert(Cli("--inno-updater-mode").Exit == 1, "Legacy entry remains reachable");
            Assert(Cli("--gc").Exit == 1, "GC entry remains reachable");
        });
        Test("Renamed published EXE cannot act as updater", () =>
        {
            var copy = Path.Combine(testRoot, "inno_updater.exe"); File.Copy(binary, copy);
            Assert(RunProcess(copy, ["--version"]).Exit == 1, "Renamed updater mode allowed");
        });
        Test("Malformed arguments rejected", () =>
        {
            foreach (var values in new[] { new[] { "--installer-path=" }, new[] { "--ide-dir", "--yes" }, new[] { "prepare", "status" }, new[] { "--skip-signature" } })
                Assert(!CliOptions.TryParse(values, out _, out _), string.Join(" ", values));
        });
        Test("Empty and wrong product targets refused", () =>
        {
            var empty = Path.Combine(testRoot, "empty"); Directory.CreateDirectory(empty);
            Assert(IdeEnvironmentScanner.ResolveInstallDir(empty).InstallDir is null, "Empty target accepted");
            File.WriteAllText(Path.Combine(empty, "Antigravity.exe"), "other app");
            Assert(IdeEnvironmentScanner.ResolveInstallDir(empty).InstallDir is null, "Other app accepted");
        });
        Test("Production EXE refuses stage-only repair without mutations", () =>
        {
            var f = Fixture.Create(testRoot); var before = Fingerprint(f.Root);
            var result = RunProcess(binary, f.Args("repair"));
            Assert(result.Exit == 1 && Fingerprint(f.Root) == before && !Directory.Exists(f.Ide + ".agy-recovery"), result.Output);
            Assert(CliFor(f, "status").Exit == 2, "Broken status must return 2");
        });
        Test("Stage is a candidate rather than complete installation", () =>
        { var f = Fixture.Create(testRoot); Assert(IdeEnvironmentScanner.InspectStagedUpdate(f.Ide).State == StagingState.Candidate, "Misleading complete state"); });
        Test("Official-only cache directory", () =>
        {
            var f = Fixture.Create(testRoot);
            var bad = Path.Combine(f.Temp, "antigravity-insider-system-arm64"); Directory.CreateDirectory(bad);
            File.Copy(binary, Path.Combine(bad, "AntigravitySetup-stable-fake.exe"));
            Assert(IdeEnvironmentScanner.ScanCachedInstallerPaths(f.Temp).Count == 0, "Incompatible cache discovered");
        });
        Test("Production Authenticode rejects unsigned EXE", () => Assert(!Authenticode.IsTrustedGoogle(binary), "Unsigned test release trusted"));
        Test("Publisher exact legal organization", () =>
        {
            Assert(Authenticode.IsGoogleSubject(new X500DistinguishedName("CN=Google LLC, O=Google LLC, C=US").RawData), "Google subject refused");
            Assert(!Authenticode.IsGoogleSubject(new X500DistinguishedName("CN=Google LLC, O=Not Google LLC, C=US").RawData), "Wrong organization allowed");
            Assert(!Authenticode.IsGoogleSubject(new X500DistinguishedName("CN=Google LLC Malware, O=Google LLC, C=US").RawData), "Substring publisher allowed");
        });
        foreach (var condition in new[] { "empty", "not-pe", "product", "description", "version", "signature", "downgrade" })
        {
            var name = condition;
            Test("Installer rejection: " + name, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller();
                if (name == "empty") File.WriteAllBytes(f.Installer!, []);
                if (name == "not-pe") File.WriteAllBytes(f.Installer!, new byte[131072]);
                var validator = new InstallerValidator(_ => name != "signature", _ => new(name == "product" ? "Antigravity" : "Antigravity IDE", name == "description" ? "Antigravity IDE" : "Antigravity IDE Setup", name == "version" ? "unknown" : "2.8.0"));
                Throws(() => validator.Validate(f.Installer!, name == "downgrade" ? new Version(2, 9, 0) : null));
            });
        }
        Test("Validated source records hash and version", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller();
            var item = f.Validator.Validate(f.Installer!, new Version(2, 8, 0));
            Assert(item.Version == new Version(2, 8, 0, 0) && item.Sha256 == PathSafety.HashFile(f.Installer!), "Validation fields wrong");
        });
        Test("Identity, signature and hash inspect the same locked file", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var blocked = 0;
            void ProbeWrite(string path) { try { File.AppendAllText(path, "tamper"); } catch (IOException) { blocked++; } }
            var validator = new InstallerValidator(path => { ProbeWrite(path); return true; }, path => { ProbeWrite(path); return new("Antigravity IDE", "Antigravity IDE Setup", "2.8.0"); });
            validator.Validate(f.Installer!, null);
            Assert(blocked == 2, "File could change between metadata and signature verification");
        });
        Test("Legacy restore refuses missing or fabricated backup", () =>
        {
            var f = Fixture.Create(testRoot); File.WriteAllText(f.Updater, IdeEnvironmentScanner.LegacyMarker);
            var before = PathSafety.HashFile(f.Updater);
            Assert(!LegacyUpdaterRestore.Restore(f.Ide, false, []).Success, "Missing original allowed");
            WritePe(Path.Combine(Path.GetDirectoryName(f.Updater)!, "inno_updater.orig.exe"));
            Assert(!LegacyUpdaterRestore.Restore(f.Ide, false, []).Success && PathSafety.HashFile(f.Updater) == before, "Fabricated original restored");
        });
        Test("Cache sorting uses version rather than mtime", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller();
            var older = Path.Combine(Path.GetDirectoryName(f.Installer!)!, "AntigravitySetup-stable-old.exe"); File.Copy(f.Installer!, older); File.SetLastWriteTime(older, DateTime.Now.AddDays(10));
            var services = f.Services(validator: new InstallerValidator(_ => true, path => new("Antigravity IDE", "Antigravity IDE Setup", path.Contains("old") ? "2.8.0" : "2.9.0")));
            Assert(IdeEnvironmentScanner.Scan(f.Options(), services).Installers[0].Version == new Version(2, 9, 0, 0), "Newest timestamp won");
        });
        Test("Prepare keeps comments and official updater", () =>
        {
            var f = Fixture.Create(testRoot); var updater = PathSafety.HashFile(f.Updater);
            Assert(Execute(f, "prepare") == 0, "Prepare failed");
            Assert(PathSafety.HashFile(f.Updater) == updater && File.ReadAllText(f.Settings).Contains("// keep"), "Updater or comments changed");
            Assert(SettingsPatcher.Inspect(f.Settings).State == SettingsProtectionState.ProtectedFalse, "Setting not false");
            Assert(Directory.Exists(Path.Combine(f.Ide, "_")), "Prepare touched stage");
        });
        foreach (var original in new[] { "{\"editor.fontSize\":14}", "{\"update.enableWindowsBackgroundUpdates\":true,\"editor.fontSize\":14}", "{\"update.enableWindowsBackgroundUpdates\":null}", "{\"update.enableWindowsBackgroundUpdates\":{\"x\":[1,2]}}" })
        {
            var content = original;
            Test("Settings restore preserves later preferences: " + original, () =>
            {
                var f = Fixture.Create(testRoot); File.WriteAllText(f.Settings, content);
                Assert(SettingsPatcher.EnsureBackgroundUpdatesDisabled(f.Settings, false).Success, "Patch failed");
                var changed = File.ReadAllText(f.Settings).Replace("{", "{\n\"later.preference\":42,", StringComparison.Ordinal);
                File.WriteAllText(f.Settings, changed);
                Assert(SettingsPatcher.RestoreBackup(f.Settings, false).Success, "Restore failed");
                using var restored = JsonDocument.Parse(File.ReadAllText(f.Settings));
                Assert(restored.RootElement.GetProperty("later.preference").GetInt32() == 42, "Later preference lost");
                using var previous = JsonDocument.Parse(content);
                var existed = previous.RootElement.TryGetProperty(SettingsPatcher.SettingKey, out var oldValue);
                Assert(restored.RootElement.TryGetProperty(SettingsPatcher.SettingKey, out var result) == existed, "Original presence not restored");
                if (existed) Assert(result.GetRawText() == oldValue.GetRawText(), "Original value not restored");
            });
        }
        Test("Restore new settings file keeps later content", () =>
        {
            var f = Fixture.Create(testRoot); File.Delete(f.Settings);
            Assert(SettingsPatcher.EnsureBackgroundUpdatesDisabled(f.Settings, false).Success, "Create failed");
            File.WriteAllText(f.Settings, File.ReadAllText(f.Settings).Replace("{", "{\n\"new\":true,"));
            Assert(SettingsPatcher.RestoreBackup(f.Settings, false).Success && File.ReadAllText(f.Settings).Contains("\"new\":true"), "Created file content lost");
        });
        Test("Restore conflicts do not overwrite user changes", () =>
        {
            var f = Fixture.Create(testRoot); SettingsPatcher.EnsureBackgroundUpdatesDisabled(f.Settings, false);
            File.WriteAllText(f.Settings, "{\"update.enableWindowsBackgroundUpdates\":true,\"new\":7}");
            var before = File.ReadAllText(f.Settings);
            Assert(!SettingsPatcher.RestoreBackup(f.Settings, false).Success && File.ReadAllText(f.Settings) == before, "Conflict overwritten");
        });
        Test("Duplicate update keys refused", () =>
        {
            var f = Fixture.Create(testRoot); File.WriteAllText(f.Settings, "{\"update.enableWindowsBackgroundUpdates\":true,\"update.enableWindowsBackgroundUpdates\":true}");
            var before = File.ReadAllText(f.Settings);
            Assert(!SettingsPatcher.EnsureBackgroundUpdatesDisabled(f.Settings, false).Success && File.ReadAllText(f.Settings) == before, "Duplicate keys rewritten");
        });
        Test("Dry run changes neither files nor processes", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var before = Fingerprint(f.Root); var host = f.Host();
            Assert(Execute(f, "repair", host, "--dry-run", "--launch", "--kill-ide") == 0, "Dry run failed");
            Assert(Fingerprint(f.Root) == before && host.RunCalls == 0 && host.StopCalls == 0 && host.LaunchCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Dry run mutated");
        });
        Test("Official repair preserves user data, updater, old backups and _", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            var updaterHash = PathSafety.HashFile(f.Updater);
            Assert(Execute(f, "repair", host, "--launch") == 0, "Repair failed");
            var backup = f.BackupRoot();
            Assert(File.Exists(Path.Combine(backup, "manifest.json")) && File.Exists(Path.Combine(backup, "quarantined-staging", IdeEnvironmentScanner.MainExeName)), "Stage or manifest not retained");
            Assert(File.ReadAllText(Path.Combine(f.Ide, "data", "personal.txt")) == "user-data", "Portable data lost");
            Assert(File.Exists(Path.Combine(f.Ide, "_old_previous", "evidence.txt")), "Previous backup deleted");
            Assert(PathSafety.HashFile(f.Updater) == updaterHash && host.LaunchCalls == 1, "Updater changed or launch omitted");
            Assert(File.Exists(Path.Combine(backup, "user-data", "User", "settings.json")) && File.Exists(Path.Combine(backup, "extensions-and-profile", "extension.txt")), "Profile backups missing");
            Assert(SettingsPatcher.Inspect(f.Settings).State == SettingsProtectionState.ProtectedFalse, "Setting not applied");
            var arguments = host.LastStart!.ArgumentList;
            Assert(arguments.Contains("/NORESTART") && arguments.Contains("/MERGETASKS=!runcode") && arguments.All(a => !a.StartsWith("/update=", StringComparison.OrdinalIgnoreCase)), "Unsafe installer arguments");
        });
        foreach (var mode in new[] { "failure", "timeout", "verification", "setting", "launch", "reboot" })
        {
            var selected = mode;
            Test("Repair outcome: " + mode, () =>
            {
                var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
                host.Exit = new(selected == "failure" ? 42 : selected == "reboot" ? 3010 : 0, selected == "timeout");
                if (selected == "setting") host.AfterInstall = () => File.WriteAllText(f.Settings, "[");
                if (selected == "launch") host.LaunchFails = true;
                var services = f.Services(host, verify: selected == "verification" ? _ => ["bad payload"] : null);
                var result = AgyIdeFixer.Program.Run(f.Args("repair", "--launch"), services);
                Assert(result == (selected == "reboot" ? 3010 : 1), "Failure masked");
                Assert(Directory.Exists(f.BackupRoot()), "Backup not retained");
                if (selected is "failure" or "timeout" or "verification" or "reboot") Assert(host.LaunchCalls == 0 && File.ReadAllText(f.Settings).Contains("// keep"), "Later work ran after install failure");
                if (selected == "setting") Assert(host.LaunchCalls == 0, "Launched after setting failure");
            });
        }
        Test("Invalid settings stop before process and installer actions", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); File.WriteAllText(f.Settings, "["); var host = f.Host();
            Assert(Execute(f, "repair", host) == 1 && host.StopCalls == 0 && host.RunCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Invalid settings allowed mutations");
        });
        Test("Healthy status and same-version update still apply requested setup", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); CreateIdeTree(f.Ide);
            // Preserve original stage outside installation, as the tool itself does.
            Directory.Move(Path.Combine(f.Ide, "_"), Path.Combine(f.Root, "retained-stage"));
            var host = f.Host();
            Assert(Execute(f, "update", host, "--launch") == 0 && host.RunCalls == 0 && host.LaunchCalls == 1, "Same-version update omitted setup or launch");
            Assert(AgyIdeFixer.Program.Run(f.Args("status"), f.Services()) == 0, "Healthy status not zero");
        });
        Test("Backup preserves empty profile directories", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller();
            Directory.CreateDirectory(Path.Combine(f.Profile, ".antigravity-ide", "empty"));
            Assert(Execute(f, "repair") == 0 && Directory.Exists(Path.Combine(f.BackupRoot(), "extensions-and-profile", "empty")), "Empty folder not backed up");
        });
        Test("Production CLI cannot trust mock installer", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var before = Fingerprint(f.Root);
            Assert(CliFor(f, "repair").Exit == 1 && Fingerprint(f.Root) == before, "Production CLI accepted mocked trust");
        });
        Test("Duplicate false setting is not reported as protected", () =>
        {
            var f = Fixture.Create(testRoot); File.WriteAllText(f.Settings, "{\"update.enableWindowsBackgroundUpdates\":true,\"update.enableWindowsBackgroundUpdates\":false}");
            Assert(SettingsPatcher.Inspect(f.Settings).State == SettingsProtectionState.InvalidJson, "Duplicate false key reported healthy");
        });
        Test("Source changes between scan and execution are refused", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            host.OnSnapshot = call => { if (call == 1) File.AppendAllText(f.Installer!, "tamper"); };
            Assert(Execute(f, "repair", host) == 1 && host.RunCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Changed source executed");
        });
        Test("Unrelated processes and same-name other installations excluded", () =>
        {
            var f = Fixture.Create(testRoot); var time = DateTime.UtcNow;
            ProcessMatch[] processes = [new(10, 1, Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName), time), new(11, 10, Path.Combine(f.Ide, "child.exe"), time.AddSeconds(1)), new(12, 1, Path.Combine(f.Root, "other", IdeEnvironmentScanner.MainExeName), time), new(13, 1, Path.Combine(f.Temp, "other.tmp"), time), new(14, 1, null, time)];
            Assert(ProcessDiscovery.MatchIde(processes, f.Ide).Select(x => x.Pid).Order().SequenceEqual(new[] { 10, 11 }), "Process scope too broad");
            Assert(ProcessDiscovery.MatchSetups(processes, f.Ide, []).Count == 0, "Unrelated tmp selected");
        });
        Test("Installer descendants require correct target command line", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var time = DateTime.UtcNow;
            ProcessMatch[] list = [new(20, 1, f.Installer, time, $"\"{f.Installer}\" /dir=\"{f.Ide}\""), new(21, 20, Path.Combine(f.Temp, "is-child.tmp"), time.AddSeconds(1)), new(22, 1, f.Installer, time, $"\"{f.Installer}\" /dir=\"{f.Ide}-other\"")];
            Assert(ProcessDiscovery.MatchSetups(list, f.Ide, [f.Installer!]).Select(x => x.Pid).Order().SequenceEqual(new[] { 20, 21 }), "Setup target matching wrong");
        });
        Test("Termination revalidates process identity", () =>
        {
            using var current = Process.GetCurrentProcess();
            Throws(() => new WindowsRepairHost().StopProcesses([new(current.Id, 0, "C:\\wrong.exe", current.StartTime.ToUniversalTime())], true));
        });
        Test("Parallel installation mutation refused", () =>
        {
            var f = Fixture.Create(testRoot); using var held = InstallationLock.Acquire(f.Ide);
            var rejected = Task.Run(() => { try { using var another = InstallationLock.Acquire(f.Ide); return false; } catch (IOException) { return true; } }).GetAwaiter().GetResult();
            Assert(rejected, "Concurrent lock accepted");
        });
        Test("Real installer process timeout is bounded", () =>
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            info.ArgumentList.Add("127.0.0.1"); info.ArgumentList.Add("-n"); info.ArgumentList.Add("60");
            var timer = Stopwatch.StartNew(); var result = new WindowsRepairHost().RunInstaller(info, TimeSpan.FromMilliseconds(100));
            Assert(result.TimedOut && timer.Elapsed < TimeSpan.FromSeconds(15), "Timeout did not stop owned process");
        });
        Test("Core checksum corruption is detected", () =>
        {
            var f = Fixture.Create(testRoot); CreateIdeTree(f.Ide);
            Assert(InstallationVerifier.Verify(f.Ide).Count == 0, "Valid fixture refused");
            File.AppendAllText(Path.Combine(f.Ide, "resources", "app", "out", "main.js"), "corruption");
            Assert(InstallationVerifier.Verify(f.Ide).Any(x => x.Contains("Checksum mismatch")), "Checksum corruption accepted");
        });
        Test("Boundary comparison does not accept sibling prefix", () =>
        { Assert(!PathSafety.Within(Path.Combine(testRoot, "IDE-other", "x"), Path.Combine(testRoot, "IDE")), "Sibling prefix accepted"); });
        Test("Restricted registry access falls back safely", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var calls = 0;
            var found = IdeEnvironmentScanner.RegistryInstallDirs((_, _) => ++calls <= 3 ? throw new System.Security.SecurityException("denied") : @"C:\Fallback\Antigravity IDE").ToArray();
            Assert(found.Length > 0 && found[0] == @"C:\Fallback\Antigravity IDE", "Registry fallback failed");
        });
        Test("Trailing slash on install directory is normalized", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var withSlash = f.Ide + Path.DirectorySeparatorChar;
            var resolved = IdeEnvironmentScanner.ResolveInstallDir(withSlash);
            Assert(resolved.InstallDir == f.Ide, $"Expected normalized {f.Ide}, got {resolved.InstallDir}");
            var args = new[] { "repair", "--ide-dir", withSlash, "--settings-path", f.Settings, "--temp-dir", f.Temp, "--yes", "--no-pause", "--backup" };
            Assert(AgyIdeFixer.Program.Run(args, f.Services()) == 0, "Repair with trailing slash failed");
            Assert(!Directory.Exists(Path.Combine(f.Ide, ".agy-recovery")) && Directory.Exists(f.BackupRoot()), "Backup placed inside install dir");
        });
        Test("Settings patcher distinguishes AccessDenied from MissingFile", () =>
        {
            var f = Fixture.Create(testRoot);
            var missingInDir = Path.Combine(f.Root, "missing.json");
            Assert(SettingsPatcher.Inspect(missingInDir).State == SettingsProtectionState.MissingFile, "Missing file in existing dir wrong");
            var missingParent = Path.Combine(f.Root, "no-such-dir", "missing.json");
            Assert(SettingsPatcher.Inspect(missingParent).State == SettingsProtectionState.MissingFile, "Missing parent dir wrong");
            using (var lockStream = new FileStream(f.Settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert(SettingsPatcher.Inspect(f.Settings).State == SettingsProtectionState.AccessDenied, "Locked file not reported as AccessDenied");
            }
            Assert(SettingsPatcher.Inspect(f.Ide).State == SettingsProtectionState.AccessDenied, "Directory path falsely reported as MissingFile");
            Assert(!SettingsPatcher.EnsureBackgroundUpdatesDisabled(f.Ide, true).Success, "Dry-run masked AccessDenied on inaccessible path");
        });
        Test("Orphaned processes inside install dir matched when main exe absent", () =>
        {
            var f = Fixture.Create(testRoot); var time = DateTime.UtcNow;
            ProcessMatch[] processes =
            [
                new(30, 1, Path.Combine(f.Ide, "tools", "inno_updater.exe"), time),
                new(31, 30, Path.Combine(f.Temp, "child.exe"), time.AddSeconds(1)),
                new(32, 1, Path.Combine(f.Ide + "-other", "tools", "inno_updater.exe"), time),
                new(33, 1, Path.Combine(f.Root, "antigravity", "Antigravity.exe"), time)
            ];
            Assert(ProcessDiscovery.MatchIde(processes, f.Ide).Select(x => x.Pid).Order().SequenceEqual(new[] { 30, 31 }), "Orphan matching wrong");
        });
        Test("Repair progress reports stages and backup total file count", () =>
        {
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host(); host.SimulateHeartbeat = true;
            var services = new RepairServices { Validator = f.Validator, Host = host, Backups = new BackupService(f.Profile, false, progressFileStep: 3), InstallationEnvironment = new FixtureEnvironment(f) };
            var writer = new StringWriter(); var previousOut = Console.Out;
            try
            {
                Console.SetOut(writer);
                Assert(AgyIdeFixer.Program.Run(f.Args("repair"), services) == 0, "Repair failed");
            }
            finally { Console.SetOut(previousOut); }
            var consoleText = writer.ToString();
            var logText = File.ReadAllText(Path.Combine(f.BackupRoot(), "recovery.log"));
            Assert(consoleText.Contains("Re-verifying official installer signature and SHA-256"), "Missing installer re-verify progress");
            Assert(consoleText.Contains("Checking running target IDE and setup processes..."), "Missing process check progress");
            Assert(consoleText.Contains("Scanning backup sources and calculating required disk space..."), "Missing pre-scan progress");
            Assert(consoleText.Contains("Backup plan ready: 15 files"), $"Unexpected plan count: {consoleText}");
            Assert(logText.Contains("Starting full backup of 15 files"), "Missing total count in backup start");
            Assert(logText.Contains("Verified and backed up 3 / 15 files (20.0%,"), $"Missing total count/percentage in backup progress:\n{logText}");
            Assert(logText.Contains("Official installer still running... (elapsed 00:20)"), "Missing installer heartbeat");
            Assert(logText.Contains("Official installer finished with exit code 0; verifying installed files"), "Missing post-install verification progress");
            Assert(logText.Contains("Full backup complete: 15 / 15 files"), "Missing total count in backup completion");
        });
        Test("Nested directory junction inside backup source is refused", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var f = Fixture.Create(testRoot); f.AddInstaller(); var host = f.Host();
            var external = Path.Combine(f.Root, "outside"); Directory.CreateDirectory(external); File.WriteAllText(Path.Combine(external, "secret.txt"), "outside");
            var junction = Path.Combine(f.Profile, ".antigravity-ide", "junction");
            var mklink = RunProcess(Path.Combine(Environment.SystemDirectory, "cmd.exe"), ["/c", "mklink", "/J", junction, external]);
            Assert(mklink.Exit == 0, "Failed to create test junction: " + mklink.Output);
            Assert(Execute(f, "repair", host) == 1 && host.RunCalls == 0 && !Directory.Exists(f.Ide + ".agy-recovery"), "Nested junction was not refused before backup");
        });
        Test("Real installer process emits periodic heartbeat", () =>
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            info.ArgumentList.Add("127.0.0.1"); info.ArgumentList.Add("-n"); info.ArgumentList.Add("3");
            var heartbeats = 0;
            var exit = new WindowsRepairHost().RunInstallerCore(info, TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(150), _ => heartbeats++);
            Assert(!exit.TimedOut && exit.ExitCode == 0 && heartbeats >= 1, $"Expected >=1 heartbeat, got {heartbeats}");
        });
        Test("Real multi-process shared grace period is bounded", () =>
        {
            var children = new List<Process>();
            try
            {
                var matches = new List<ProcessMatch>();
                for (var i = 0; i < 5; i++)
                {
                    var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                    info.ArgumentList.Add("127.0.0.1"); info.ArgumentList.Add("-n"); info.ArgumentList.Add("60");
                    var proc = Process.Start(info)!;
                    children.Add(proc);
                    matches.Add(new(proc.Id, 0, proc.MainModule?.FileName, proc.StartTime.ToUniversalTime()));
                }
                var timer = Stopwatch.StartNew();
                new WindowsRepairHost().StopProcessesCore(matches, true, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(5));
                Assert(timer.Elapsed < TimeSpan.FromSeconds(3), $"Expected shared grace window < 3s, took {timer.Elapsed}");
                Assert(children.All(p => p.HasExited), "Not all multi-process targets exited");
            }
            finally
            {
                foreach (var proc in children)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); proc.WaitForExit(1000); } catch { }
                    proc.Dispose();
                }
            }
        });
        Test("Real multi-process interactive callback decline vs accept", () =>
        {
            var children = new List<Process>();
            try
            {
                var matches = new List<ProcessMatch>();
                for (var i = 0; i < 3; i++)
                {
                    var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
                    info.ArgumentList.Add("127.0.0.1"); info.ArgumentList.Add("-n"); info.ArgumentList.Add("60");
                    var proc = Process.Start(info)!;
                    children.Add(proc);
                    matches.Add(new(proc.Id, 0, proc.MainModule?.FileName, proc.StartTime.ToUniversalTime()));
                }
                var seenDecline = 0;
                Throws(() => new WindowsRepairHost().StopProcessesCore(matches, false, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5),
                    remaining => { seenDecline = remaining.Count; return false; }));
                Assert(seenDecline == 3 && children.All(p => !p.HasExited), "Declining force-close still killed processes");
                var seenAccept = 0;
                new WindowsRepairHost().StopProcessesCore(matches, false, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5),
                    remaining => { seenAccept = remaining.Count; return true; });
                Assert(seenAccept == 3 && children.All(p => p.HasExited), "Accepting force-close left processes running");
            }
            finally
            {
                foreach (var proc in children)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); proc.WaitForExit(1000); } catch { }
                    proc.Dispose();
                }
            }
        });
        Test("Interactive force-close prompt handles decline, re-prompt accept, unattended refusal, and graceful exit", () =>
        {
            ProcessMatch[] TargetMatches(Fixture f) =>
            [
                new(501, 1, Path.Combine(f.Ide, IdeEnvironmentScanner.MainExeName), DateTime.UtcNow.AddMinutes(-5)),
                new(502, 501, Path.Combine(f.Ide, "child.exe"), DateTime.UtcNow.AddMinutes(-4))
            ];

            // (a) Interactive decline (default Enter / n) cancels safely before backup or setup
            var fDecline = Fixture.Create(testRoot); fDecline.AddInstaller();
            var hDecline = fDecline.Host(); hDecline.LingeringProcesses = true; hDecline.Processes = TargetMatches(fDecline);
            var uiDecline = new ScriptedInteraction("", "");
            var argsDecline = fDecline.Args("repair").Where(a => a != "--yes" && a != "--backup").Concat(["--no-backup"]).ToArray();
            Assert(AgyIdeFixer.Program.Run(argsDecline, SelectionServices(fDecline, new WindowsInstallationDiscovery(() => []), uiDecline, hDecline)) == 1, "Declining force-close did not abort");
            Assert(hDecline.ConfirmPrompts == 1 && hDecline.RunCalls == 0 && !Directory.Exists(fDecline.Ide + ".agy-recovery"), "Declining force-close mutated files or ran setup");
            Assert(uiDecline.Prompts.Any(p => p.Contains("Force-close remaining target process(es)? [y/N]")), "Missing force-close prompt");

            // (b) Interactive invalid input re-prompts then 'y' accepts and finishes repair
            var fAccept = Fixture.Create(testRoot); fAccept.AddInstaller();
            var hAccept = fAccept.Host(); hAccept.LingeringProcesses = true; hAccept.Processes = TargetMatches(fAccept);
            var uiAccept = new ScriptedInteraction("", "", "maybe", "y");
            var argsAccept = fAccept.Args("repair").Where(a => a != "--yes" && a != "--backup").ToArray();
            Assert(AgyIdeFixer.Program.Run(argsAccept, SelectionServices(fAccept, new WindowsInstallationDiscovery(() => []), uiAccept, hAccept)) == 0, "Accepting force-close failed");
            Assert(hAccept.ConfirmPrompts == 1 && hAccept.RunCalls == 1 && hAccept.Processes.Count == 0, "Force-close accept did not complete repair");
            Assert(uiAccept.Prompts.Count(p => p.Contains("Force-close remaining target process(es)? [y/N]")) == 2, "Invalid input did not re-prompt");

            // (c) Unattended --yes without --kill-ide refuses lingering processes without prompting
            var fYes = Fixture.Create(testRoot); fYes.AddInstaller();
            var hYes = fYes.Host(); hYes.LingeringProcesses = true; hYes.Processes = TargetMatches(fYes);
            var uiYes = new ScriptedInteraction();
            var argsYes = fYes.Args("repair").Where(a => a != "--backup").Concat(["--no-backup"]).ToArray();
            Assert(AgyIdeFixer.Program.Run(argsYes, SelectionServices(fYes, new WindowsInstallationDiscovery(() => []), uiYes, hYes)) == 1, "Unattended --yes bypassed --kill-ide");
            Assert(hYes.ConfirmPrompts == 0 && uiYes.Prompts.Count == 0 && hYes.RunCalls == 0 && !Directory.Exists(fYes.Ide + ".agy-recovery"), "Unattended refusal prompted or mutated");

            // (d) Graceful exit within grace window does not show force-close prompt
            var fGraceful = Fixture.Create(testRoot); fGraceful.AddInstaller();
            var hGraceful = fGraceful.Host(); hGraceful.GracefulExitProcesses = true; hGraceful.Processes = TargetMatches(fGraceful);
            var uiGraceful = new ScriptedInteraction("", "");
            var argsGraceful = fGraceful.Args("repair").Where(a => a != "--yes" && a != "--backup").ToArray();
            Assert(AgyIdeFixer.Program.Run(argsGraceful, SelectionServices(fGraceful, new WindowsInstallationDiscovery(() => []), uiGraceful, hGraceful)) == 0, "Graceful exit repair failed");
            Assert(hGraceful.ConfirmPrompts == 0 && !uiGraceful.Prompts.Any(p => p.Contains("Force-close")) && hGraceful.RunCalls == 1, "Graceful exit prompted force-close");
        });
        Test("Published EXE and embedded PDB do not leak local build paths", () =>
        {
            var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")).TrimEnd('\\', '/');
            var parentSegment = Path.GetFileName(Path.GetDirectoryName(repoRoot)!);
            var exeBytes = File.ReadAllBytes(binary);
            var ascii = Encoding.ASCII.GetString(exeBytes);
            if (!string.IsNullOrEmpty(parentSegment) && parentSegment.Length >= 4)
                Assert(!ascii.Contains(parentSegment, StringComparison.OrdinalIgnoreCase), $"Published EXE leaked path segment: {parentSegment}");
            var mpdbIndex = ascii.IndexOf("MPDB", StringComparison.Ordinal);
            while (mpdbIndex >= 0)
            {
                try
                {
                    using var compressed = new MemoryStream(exeBytes, mpdbIndex + 8, exeBytes.Length - (mpdbIndex + 8));
                    using var deflate = new System.IO.Compression.DeflateStream(compressed, System.IO.Compression.CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    deflate.CopyTo(output);
                    var pdbText = Encoding.UTF8.GetString(output.ToArray());
                    Assert(!pdbText.Contains(repoRoot, StringComparison.OrdinalIgnoreCase) &&
                           (string.IsNullOrEmpty(parentSegment) || parentSegment.Length < 4 || !pdbText.Contains(parentSegment, StringComparison.OrdinalIgnoreCase)),
                        "Embedded PDB leaked local repository path");
                }
                catch (InvalidDataException) { }
                mpdbIndex = ascii.IndexOf("MPDB", mpdbIndex + 4, StringComparison.Ordinal);
            }
        });
        RunDiscoveryAndCleanupTests();
        RunPlacementTests();
        RunOptionalBackupTests();
        RunRuntimeProtocolTests();
        Console.WriteLine($"\nSummary: {passed} passed, {failed} failed\nArtifacts: {testRoot}");
        File.WriteAllText(Path.Combine(testRoot, "results.json"), JsonSerializer.Serialize(new { Passed = passed, Failed = failed, Binary = binary, Sha256 = PathSafety.HashFile(binary) }));
        return failed == 0 ? 0 : 1;
    }
    private static void Test(string name, Action test)
    {
        var stdout = Console.Out; var stderr = Console.Error;
        using var output = new StringWriter();
        Exception? failure = null;
        try { Console.SetOut(output); Console.SetError(output); test(); passed++; }
        catch (Exception ex) { failed++; failure = ex; }
        finally { Console.SetOut(stdout); Console.SetError(stderr); }
        File.AppendAllText(Path.Combine(testRoot, "cases.log"), name + Environment.NewLine + output + Environment.NewLine);
        Console.WriteLine(failure is null ? "[PASS] " + name : "[FAIL] " + name + ": " + failure + Environment.NewLine + output);
    }
    private static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    private static void Throws(Action action) { try { action(); } catch { return; } throw new Exception("Expected rejection"); }
    private static (int Exit, string Output) Cli(string arg) => RunProcess(binary, [arg]);
    private static (int Exit, string Output) CliFor(Fixture f, string command) => RunProcess(binary, f.Args(command));
    private static (int Exit, string Output) RunProcess(string exe, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(); throw new Exception("Test subprocess timed out"); }
        Task.WaitAll(stdout, stderr);
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
    private static int Execute(Fixture f, string command, FakeHost? host = null, params string[] extra) => AgyIdeFixer.Program.Run(f.Args(command, extra), f.Services(host));
    private static string Fingerprint(string root) => string.Join("\n", Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(root, p) + ":" + PathSafety.HashFile(p)));
    internal static void CreateIdeTree(string root, string ideVersion = "2.8.0")
    {
        Directory.CreateDirectory(Path.Combine(root, "resources", "app", "out"));
        WritePe(Path.Combine(root, IdeEnvironmentScanner.MainExeName));
        foreach (var name in new[] { "main.js", "cli.js" }) File.WriteAllText(Path.Combine(root, "resources", "app", "out", name), "fixture");
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("fixture"))).TrimEnd('=');
        File.WriteAllText(Path.Combine(root, "resources", "app", "product.json"), JsonSerializer.Serialize(new { applicationName = "antigravity-ide", ideVersion, version = "1.107.0", commit = "fixture", checksums = new Dictionary<string, string> { ["main.js"] = hash } }));
        File.WriteAllText(Path.Combine(root, "resources", "app", "package.json"), "{\"version\":\"1.107.0\"}");
        Directory.CreateDirectory(Path.Combine(root, "bin")); File.WriteAllText(Path.Combine(root, "bin", "antigravity-ide.cmd"), "fixture");
        foreach (var name in new[] { "ffmpeg.dll", "icudtl.dat", "resources.pak", "v8_context_snapshot.bin" }) File.WriteAllText(Path.Combine(root, name), "fixture");
    }
    private static void WritePe(string path)
    {
        var bytes = new byte[131072]; bytes[0] = 0x4D; bytes[1] = 0x5A; bytes[60] = 0x80; bytes[128] = 0x50; bytes[129] = 0x45; bytes[132] = 0x64; bytes[133] = 0x86;
        File.WriteAllBytes(path, bytes);
    }
    private sealed class Fixture
    {
        public string Root = "", Ide = "", Settings = "", Temp = "", Profile = "", Updater = "";
        public string? Installer;
        public InstallerValidator Validator => new(_ => true, _ => new("Antigravity IDE", "Antigravity IDE Setup", "2.8.0"));
        public static Fixture Create(string root, string installName = "Antigravity IDE")
        {
            var f = new Fixture { Root = Path.Combine(root, Guid.NewGuid().ToString("N")) };
            f.Ide = Path.Combine(f.Root, installName); f.Profile = Path.Combine(f.Root, "profile"); f.Settings = Path.Combine(f.Profile, "AppData", "Roaming", "Antigravity IDE", "User", "settings.json"); f.Temp = Path.Combine(f.Root, "Temp");
            Directory.CreateDirectory(f.Temp); Directory.CreateDirectory(Path.GetDirectoryName(f.Settings)!);
            CreateIdeTree(Path.Combine(f.Ide, "_"));
            Directory.CreateDirectory(Path.Combine(f.Ide, "tools")); f.Updater = Path.Combine(f.Ide, "tools", "inno_updater.exe"); File.WriteAllText(f.Updater, "original-official-updater");
            Directory.CreateDirectory(Path.Combine(f.Ide, "data")); File.WriteAllText(Path.Combine(f.Ide, "data", "personal.txt"), "user-data");
            Directory.CreateDirectory(Path.Combine(f.Ide, "_old_previous")); File.WriteAllText(Path.Combine(f.Ide, "_old_previous", "evidence.txt"), "recovery-evidence");
            Directory.CreateDirectory(Path.Combine(f.Profile, ".antigravity-ide")); File.WriteAllText(Path.Combine(f.Profile, ".antigravity-ide", "extension.txt"), "extensions");
            File.WriteAllText(f.Settings, "{\n// keep\n\"editor.fontSize\":14\n}");
            return f;
        }
        public void AddInstaller() { var cache = Path.Combine(Temp, "antigravity-stable-user-x64"); Directory.CreateDirectory(cache); Installer = Path.Combine(cache, "AntigravitySetup-stable-fixture.exe"); WritePe(Installer); }
        public string[] Args(string command, params string[] extra) => new[] { command, "--ide-dir", Ide, "--settings-path", Settings, "--temp-dir", Temp, "--yes", "--no-pause" }
            .Concat(command is "repair" or "update" ? new[] { "--backup" } : Array.Empty<string>()).Concat(extra).ToArray();
        public CliOptions Options() { CliOptions.TryParse(Args("status"), out var options, out _); return options; }
        public FakeHost Host() => new(this);
        public RepairServices Services(FakeHost? host = null, IInstallerValidator? validator = null, Func<string, IReadOnlyList<string>>? verify = null, FixtureEnvironment? environment = null) => new() { Validator = validator ?? Validator, Host = host ?? Host(), Backups = new BackupService(Profile, false), VerifyInstallation = verify ?? InstallationVerifier.Verify, InstallationEnvironment = environment ?? new FixtureEnvironment(this) };
        public string BackupRoot() => Directory.GetDirectories(Ide + ".agy-recovery").Single();
    }
    private sealed class FakeHost(Fixture fixture) : IRepairHost
    {
        public int RunCalls, StopCalls, LaunchCalls, SnapshotCalls, ConfirmPrompts;
        public ProcessStartInfo? LastStart;
        public InstallerExit Exit = new(0);
        public Action? AfterInstall;
        public Action<int>? OnSnapshot;
        public IReadOnlyList<ProcessMatch> Processes = [];
        public bool LaunchFails, SimulateHeartbeat, LingeringProcesses, GracefulExitProcesses;
        public bool SkipInstall;
        public string? InstallRootOverride, SavedDirectoryOverride, LaunchedRoot;
        public IReadOnlyList<ProcessMatch> GetProcesses() { OnSnapshot?.Invoke(++SnapshotCalls); return Processes; }
        public void StopProcesses(IReadOnlyList<ProcessMatch> list, bool force, Func<IReadOnlyList<ProcessMatch>, bool>? confirmForceKill = null)
        {
            StopCalls++;
            if (GracefulExitProcesses) { Processes = []; return; }
            if (LingeringProcesses)
            {
                if (force) { Processes = []; return; }
                if (confirmForceKill is not null)
                {
                    ConfirmPrompts++;
                    if (confirmForceKill(list)) { Processes = []; return; }
                }
                throw new IOException($"Process {list[0].Pid} did not exit gracefully; close it first or pass --kill-ide.");
            }
            Assert(list.Count == 0, "Unexpected target in test");
        }
        public InstallerExit RunInstaller(ProcessStartInfo info, TimeSpan timeout, Action<TimeSpan>? onHeartbeat = null)
        {
            RunCalls++; LastStart = info; if (SimulateHeartbeat) onHeartbeat?.Invoke(TimeSpan.FromSeconds(20));
            if (Exit.ExitCode == 0 && !Exit.TimedOut)
            {
                var root = InstallRootOverride ?? fixture.Ide;
                if (!SkipInstall) { CreateIdeTree(root); WritePe(Path.Combine(root, "unins000.exe")); }
                var settings = info.ArgumentList.Single(a => a.StartsWith("/SAVEINF=", StringComparison.OrdinalIgnoreCase))[9..];
                File.WriteAllText(settings, "[Setup]\r\nDir=" + (SavedDirectoryOverride ?? root) + "\r\nNoIcons=1\r\n", Encoding.Unicode);
            }
            AfterInstall?.Invoke(); return Exit;
        }
        public void LaunchIde(string root) { LaunchCalls++; LaunchedRoot = root; if (LaunchFails) throw new IOException("fixture launch failure"); }
    }
}
