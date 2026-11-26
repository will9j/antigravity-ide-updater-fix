using System.Diagnostics;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace AgyIdeFixer;

internal sealed record BinaryIdentity(string? ProductName, string? Description, string? Version);
internal sealed class InstallerValidator : IInstallerValidator
{
    private readonly Func<string, bool> verifySignature;
    private readonly Func<string, BinaryIdentity> readIdentity;
    internal InstallerValidator(Func<string, bool>? verifySignature = null, Func<string, BinaryIdentity>? readIdentity = null)
    {
        this.verifySignature = verifySignature ?? Authenticode.IsTrustedGoogle;
        this.readIdentity = readIdentity ?? (path =>
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return new(info.ProductName, info.FileDescription, info.ProductVersion);
        });
    }
    public ValidatedInstaller Validate(string path, Version? minimumVersion)
    {
        path = Path.GetFullPath(path);
        PathSafety.NoReparseAncestors(path);
        using var heldFile = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (heldFile.Length < 65536 || !InstallationVerifier.IsPe(path))
            throw new InvalidDataException($"Installer is missing, too small, or not a valid PE binary: {path}");
        var identity = readIdentity(path);
        if (identity.ProductName?.Trim() != "Antigravity IDE" || identity.Description?.Trim() != "Antigravity IDE Setup")
            throw new InvalidDataException("Installer product metadata does not match Antigravity IDE Setup.");
        if (!Version.TryParse(identity.Version?.Trim(), out var version)) throw new InvalidDataException("Unable to parse installer version.");
        version = Normalize(version);
        if (minimumVersion is not null && version < Normalize(minimumVersion)) throw new InvalidDataException($"Downgrade refused: installer version {version} is older than {minimumVersion}.");
        if (!verifySignature(path)) throw new InvalidDataException("Installer failed Google LLC Authenticode signature verification.");
        return new(path, version, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(heldFile)));
    }
    internal static Version Normalize(Version value) => new(value.Major, value.Minor, Math.Max(0, value.Build), Math.Max(0, value.Revision));
}

internal static class Authenticode
{
    internal static bool IsTrustedGoogle(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = path };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        Marshal.StructureToPtr(file, filePtr, false);
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = 2, UnionChoice = 1,
            File = filePtr, StateAction = 1, ProviderFlags = 0x80 };
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        try
        {
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0) return false;
            // Read the signer from the chain actually accepted by WinVerifyTrust,
            // rather than independently selecting a possibly different embedded signer.
            var provider = WTHelperProvDataFromStateData(data.State);
            if (provider == IntPtr.Zero) return false;
            var signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == IntPtr.Zero) return false;
            var providerCert = WTHelperGetProvCertFromChain(signer, 0);
            if (providerCert == IntPtr.Zero) return false;
            var certificate = Marshal.PtrToStructure<ProviderCertificate>(providerCert);
            var context = Marshal.PtrToStructure<CertificateContext>(certificate.Certificate);
            if (context.Size == 0 || context.Size > 1024 * 1024) return false;
            var encoded = new byte[context.Size];
            Marshal.Copy(context.Encoded, encoded, 0, encoded.Length);
            using var cert = X509CertificateLoader.LoadCertificate(encoded);
            return IsGoogleSubject(cert.SubjectName.RawData);
        }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
        finally
        {
            data.StateAction = 2;
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            Marshal.DestroyStructure<TrustFile>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }
    internal static bool IsGoogleSubject(byte[] subject)
    {
        var reader = new AsnReader(subject, AsnEncodingRules.DER).ReadSequence();
        string? organization = null, commonName = null;
        while (reader.HasData)
        {
            var set = reader.ReadSetOf();
            while (set.HasData)
            {
                var attribute = set.ReadSequence();
                var oid = attribute.ReadObjectIdentifier();
                if (oid is "2.5.4.10" or "2.5.4.3")
                {
                    var tag = attribute.PeekTag();
                    var value = attribute.ReadCharacterString((UniversalTagNumber)tag.TagValue);
                    if (oid == "2.5.4.10") organization = value;
                    else commonName = value;
                }
            }
        }
        return organization == "Google LLC" && commonName == "Google LLC";
    }
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)] private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
    [StructLayout(LayoutKind.Sequential)] private struct ProviderCertificate { public uint Size; public IntPtr Certificate; }
    [StructLayout(LayoutKind.Sequential)] private struct CertificateContext { public uint Encoding; public IntPtr Encoded; public uint Size; public IntPtr Info; public IntPtr Store; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TrustFile { public uint Size; [MarshalAs(UnmanagedType.LPWStr)] public string Path; public IntPtr FileHandle; public IntPtr Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size; public IntPtr Policy; public IntPtr Sip; public uint UiChoice; public uint RevocationChecks;
        public uint UnionChoice; public IntPtr File; public uint StateAction; public IntPtr State;
        public IntPtr Url; public uint ProviderFlags; public uint UiContext; public IntPtr SignatureSettings;
    }
}
