using System.Security.Cryptography;
using System.Text.Json;

namespace AgyIdeFixer;

internal static class InstallationVerifier
{
    internal static bool IsPe(string path, bool requireX64 = false)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 64 || reader.ReadUInt16() != 0x5A4D) return false;
            stream.Position = 60;
            var peOffset = reader.ReadInt32();
            if (peOffset < 64 || peOffset > stream.Length - 24) return false;
            stream.Position = peOffset;
            return reader.ReadUInt32() == 0x4550 && (!requireX64 || reader.ReadUInt16() == 0x8664);
        }
        catch (IOException) { return false; }
    }
    internal static IReadOnlyList<string> Verify(string root)
    {
        var issues = new List<string>();
        try
        {
            PathSafety.NoReparseAncestors(root);
            var exe = Path.Combine(root, IdeEnvironmentScanner.MainExeName);
            if (!File.Exists(exe) || !IsPe(exe, true)) issues.Add("Main executable is missing or not a valid x64 PE binary.");
            var meta = IdeEnvironmentScanner.ReadMetadata(root);
            if (meta?.ApplicationName != "antigravity-ide" || !Version.TryParse(meta.IdeVersion, out _)) issues.Add("Invalid Antigravity IDE product identity or version.");
            foreach (var required in new[] { "resources/app/package.json", "resources/app/out/main.js", "resources/app/out/cli.js", "bin/antigravity-ide.cmd", "ffmpeg.dll", "icudtl.dat", "resources.pak", "v8_context_snapshot.bin" })
                if (!File.Exists(Path.Combine(root, required))) issues.Add($"Missing required file: {required}");
            var productFile = Path.Combine(root, "resources/app/product.json");
            var packageFile = Path.Combine(root, "resources/app/package.json");
            if (File.Exists(packageFile))
            {
                using var package = JsonDocument.Parse(File.ReadAllText(packageFile));
                if (package.RootElement.GetProperty("version").GetString() != meta?.CoreVersion) issues.Add("package.json core version does not match product.json.");
            }
            if (File.Exists(productFile))
            {
                using var product = JsonDocument.Parse(File.ReadAllText(productFile));
                if (!product.RootElement.TryGetProperty("checksums", out var checksums) || checksums.ValueKind != JsonValueKind.Object || !checksums.EnumerateObject().Any())
                    issues.Add("product.json is missing core file checksums.");
                else foreach (var entry in checksums.EnumerateObject())
                {
                    var path = Path.GetFullPath(Path.Combine(root, "resources/app/out", entry.Name));
                    if (!PathSafety.Within(path, Path.Combine(root, "resources/app/out"))) { issues.Add("Checksum path escapes the application directory."); continue; }
                    PathSafety.NoReparseAncestors(path);
                    if (!File.Exists(path)) { issues.Add($"Checksummed file missing: {entry.Name}"); continue; }
                    using var stream = File.OpenRead(path);
                    var actual = Convert.ToBase64String(SHA256.HashData(stream)).TrimEnd('=');
                    if (actual != entry.Value.GetString()) issues.Add($"Checksum mismatch: {entry.Name}");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        { issues.Add($"Verification failed: {ex.Message}"); }
        return issues;
    }
}
