using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AgyIdeFixer;

internal static class ProcessDiscovery
{
    internal static IReadOnlyList<ProcessMatch> Snapshot()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) throw new IOException("Unable to capture process snapshot.");
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), Name = "" };
            if (Process32FirstW(snapshot, ref entry))
                do { parents[(int)entry.Pid] = (int)entry.ParentPid; } while (Process32NextW(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
        var result = new List<ProcessMatch>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId) continue;
                    var path = process.MainModule?.FileName;
                    result.Add(new(process.Id, parents.GetValueOrDefault(process.Id), path, process.StartTime.ToUniversalTime(), ReadCommandLine(process.Handle)));
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        return result;
    }
    internal static IReadOnlyList<ProcessMatch> MatchIde(IReadOnlyList<ProcessMatch> processes, string root)
    {
        var exe = Path.Combine(root, IdeEnvironmentScanner.MainExeName);
        var roots = processes.Where(p => p.ExecutablePath is not null && (PathSafety.Same(p.ExecutablePath, exe) || PathSafety.Within(p.ExecutablePath, root))).ToArray();
        return Descendants(processes, roots);
    }
    internal static IReadOnlyList<ProcessMatch> MatchSetups(IReadOnlyList<ProcessMatch> processes, string root, IEnumerable<string> installerPaths)
    {
        var paths = installerPaths.ToArray();
        var roots = processes.Where(p => p.ExecutablePath is not null && paths.Any(path => PathSafety.Same(path, p.ExecutablePath)) && TargetsInstallation(p.CommandLine, root, p.ExecutablePath)).ToArray();
        return Descendants(processes, roots);
    }
    internal static bool TargetsInstallation(string? commandLine, string root, string setupPath)
    {
        if (string.IsNullOrEmpty(commandLine)) return false;
        foreach (var arg in SplitArguments(commandLine))
        {
            if (arg.StartsWith("/dir=", StringComparison.OrdinalIgnoreCase) && PathSafety.Same(arg[5..], root)) return true;
            // Background user setup omits /dir. Accept its exact flag only for the default install.
            if (arg.StartsWith("/update=", StringComparison.OrdinalIgnoreCase) &&
                PathSafety.Same(arg[8..], Path.ChangeExtension(setupPath, ".flag")) &&
                PathSafety.Same(root, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Antigravity IDE"))) return true;
        }
        return false;
    }
    internal static IReadOnlyList<ProcessMatch> Descendants(IReadOnlyList<ProcessMatch> processes, IReadOnlyList<ProcessMatch> roots)
    {
        var matches = roots.ToDictionary(p => p.Pid);
        bool changed;
        do
        {
            changed = false;
            foreach (var p in processes)
                if (p.ExecutablePath is not null && !matches.ContainsKey(p.Pid) && matches.TryGetValue(p.ParentPid, out var parent) && p.StartTimeUtc >= parent.StartTimeUtc)
                { matches.Add(p.Pid, p); changed = true; }
        } while (changed);
        return matches.Values.ToArray();
    }
    internal static IEnumerable<string> SplitArguments(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero) yield break;
        try { for (var i = 0; i < count; i++) yield return Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? ""; }
        finally { LocalFree(argv); }
    }
    private static string? ReadCommandLine(IntPtr handle)
    {
        var status = NtQueryInformationProcess(handle, 60, IntPtr.Zero, 0, out var size);
        if (size < Marshal.SizeOf<UnicodeString>() || size > 1024 * 1024) return null;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            status = NtQueryInformationProcess(handle, 60, buffer, size, out _);
            if (status != 0) return null;
            var value = Marshal.PtrToStructure<UnicodeString>(buffer);
            if (value.Length % 2 != 0 || value.Buffer.ToInt64() < buffer.ToInt64() || value.Buffer.ToInt64() + value.Length > buffer.ToInt64() + size) return null;
            return Marshal.PtrToStringUni(value.Buffer, value.Length / 2);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Pid; public UIntPtr Heap; public uint Module, Threads, ParentPid; public int Priority; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
    }
    [StructLayout(LayoutKind.Sequential)] private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32FirstW(IntPtr handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32NextW(IntPtr handle, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(IntPtr handle, int infoClass, IntPtr buffer, int size, out int required);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(string text, out int count);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
}

internal sealed class WindowsRepairHost : IRepairHost
{
    internal static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan DefaultKillTimeout = TimeSpan.FromSeconds(5);

    public IReadOnlyList<ProcessMatch> GetProcesses() => ProcessDiscovery.Snapshot();
    public void StopProcesses(IReadOnlyList<ProcessMatch> processes, bool force, Func<IReadOnlyList<ProcessMatch>, bool>? confirmForceKill = null) =>
        StopProcessesCore(processes, force, DefaultGracePeriod, DefaultKillTimeout, confirmForceKill);

    internal void StopProcessesCore(IReadOnlyList<ProcessMatch> processes, bool force, TimeSpan gracePeriod, TimeSpan killTimeout,
        Func<IReadOnlyList<ProcessMatch>, bool>? confirmForceKill = null)
    {
        if (processes.Count == 0) return;
        // Order oldest-first so main window / root processes are closed and terminated before child processes.
        var ordered = processes.DistinctBy(p => p.Pid).OrderBy(p => p.StartTimeUtc).ToArray();
        foreach (var match in ordered)
        {
            using var process = FindSameProcess(match);
            process?.CloseMainWindow();
        }
        var graceWatch = Stopwatch.StartNew();
        foreach (var match in ordered)
        {
            using var process = FindSameProcess(match);
            if (process is null) continue;
            var remainingMs = Math.Max(0, (int)Math.Ceiling((gracePeriod - graceWatch.Elapsed).TotalMilliseconds));
            process.WaitForExit(remainingMs);
        }
        var survivors = new List<ProcessMatch>();
        foreach (var match in ordered)
        {
            using var process = FindSameProcess(match);
            if (process is not null && !process.WaitForExit(0)) survivors.Add(match);
        }
        if (survivors.Count == 0) return;
        if (!force && confirmForceKill?.Invoke(survivors) != true)
            throw new IOException($"Process {survivors[0].Pid} did not exit gracefully; close it first or pass --kill-ide.");
        foreach (var match in survivors)
        {
            using var process = FindSameProcess(match);
            if (process is null) continue;
            try { process.Kill(entireProcessTree: false); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (!process.HasExited) throw;
            }
        }
        var killWatch = Stopwatch.StartNew();
        foreach (var match in survivors)
        {
            using var process = FindSameProcess(match);
            if (process is null) continue;
            var remainingMs = Math.Max(0, (int)Math.Ceiling((killTimeout - killWatch.Elapsed).TotalMilliseconds));
            if (!process.WaitForExit(remainingMs)) throw new IOException($"Process {match.Pid} failed to terminate.");
        }
    }
    private static Process? FindSameProcess(ProcessMatch match)
    {
        Process process;
        try { process = Process.GetProcessById(match.Pid); }
        catch (ArgumentException) { return null; }
        if (process.HasExited) { process.Dispose(); return null; }
        try
        {
            if (match.ExecutablePath is null || process.StartTime.ToUniversalTime() != match.StartTimeUtc ||
                process.MainModule?.FileName is not string path || !PathSafety.Same(path, match.ExecutablePath))
                throw new IOException($"Process {match.Pid} identity changed; refusing to terminate.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }
    public InstallerExit RunInstaller(ProcessStartInfo startInfo, TimeSpan timeout, Action<TimeSpan>? onHeartbeat = null)
    {
        return RunInstallerCore(startInfo, timeout, TimeSpan.FromSeconds(10), onHeartbeat);
    }
    internal InstallerExit RunInstallerCore(ProcessStartInfo startInfo, TimeSpan timeout, TimeSpan heartbeatInterval, Action<TimeSpan>? onHeartbeat)
    {
        using var process = Process.Start(startInfo) ?? throw new IOException("Unable to launch the official installer.");
        var stopwatch = Stopwatch.StartNew();
        var nextHeartbeat = heartbeatInterval;
        while (true)
        {
            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            var slice = onHeartbeat is null ? remaining : TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds, Math.Max(25, (nextHeartbeat - stopwatch.Elapsed).TotalMilliseconds)));
            var waitMs = (int)Math.Min(int.MaxValue, Math.Ceiling(slice.TotalMilliseconds));
            if (process.WaitForExit(waitMs)) return new(process.ExitCode);
            if (onHeartbeat is not null && stopwatch.Elapsed >= nextHeartbeat && stopwatch.Elapsed < timeout)
            {
                onHeartbeat(stopwatch.Elapsed);
                while (nextHeartbeat <= stopwatch.Elapsed) nextHeartbeat += heartbeatInterval;
            }
        }
        var owned = new ProcessMatch(process.Id, 0, startInfo.FileName, process.StartTime.ToUniversalTime());
        StopProcesses(ProcessDiscovery.Descendants(GetProcesses(), [owned]), true);
        return new(1, true);
    }
    public void LaunchIde(string installDir)
    {
        var expected = Path.Combine(WindowsInstallationDiscovery.NormalizeRoot(installDir), IdeEnvironmentScanner.MainExeName);
        PathSafety.NoReparseAncestors(expected);
        if (GetProcesses().Any(p => p.ExecutablePath is string path && Path.GetFileName(path).Equals(IdeEnvironmentScanner.MainExeName, StringComparison.OrdinalIgnoreCase) && !PathSafety.Same(path, expected)))
            throw new IOException("Another IDE installation is running; close it before launching the selected installation.");
        using var process = Process.Start(new ProcessStartInfo(expected)
        { WorkingDirectory = installDir, UseShellExecute = true });
        if (process is null) throw new IOException("Unable to launch Antigravity IDE.");
        if (process.WaitForExit(2000))
        {
            if (process.ExitCode != 0) throw new IOException($"Antigravity IDE exited immediately with code {process.ExitCode}.");
            if (!GetProcesses().Any(p => p.ExecutablePath is string path && PathSafety.Same(path, expected)))
                throw new IOException("Unable to verify an IDE process at the selected launch path.");
        }
        else if (process.MainModule?.FileName is not string actual || !PathSafety.Same(actual, expected))
            throw new IOException("The launched IDE process does not match the selected installation path.");
    }
}
