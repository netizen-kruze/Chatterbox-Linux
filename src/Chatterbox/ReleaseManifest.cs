using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Chatterbox;

// What a release is, signed by the publisher: published beside the release
// file as <file>.manifest.json plus <file>.manifest.sig (the signature, base64,
// over the manifest file's exact bytes). The updater installs nothing a
// manifest signed with the key below does not describe, so a release can
// only come from whoever holds the private key — not from anyone who can
// edit a GitHub release, and not from a look-alike source.
//
// ECDSA P-256 with SHA-256, IEEE P1363 signature format: built into .NET,
// no extra package. tools/ReleaseSigner makes the key pair and signs; the
// private key never enters this repository.
public sealed record ReleaseManifest(
    string Product, string Platform, Version Version, string Asset, long Size, string Sha256,
    string Exe, long ExeSize, string ExeSha256)
{
    public const int Format = 1;
    public const string ProductName = "Chatterbox";
    public const string WindowsPlatform = "win-x64";
    // The Linux release is the program itself (one file, no zip): its
    // manifest names that file as both the asset and the program, with the
    // same size and hash for both.
    public const string LinuxPlatform = "linux-x64";
    public const string ManifestSuffix = ".manifest.json";
    public const string SignatureSuffix = ".manifest.sig";

    // The publisher's public key. Changing it means every installed copy
    // stops accepting updates (they would have to be downloaded by hand).
    public const string PublisherPublicKeyPem = """
-----BEGIN PUBLIC KEY-----
MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEuhbuOO/4TJshf0dbsrtsPdnrgk3W
jr8h+ivX7XDnaQWQ2rAmnkC/QzgD5fmmX0VbU69Ja1yvf9a58qyZ5VPt+w==
-----END PUBLIC KEY-----
""";

    public string ToJson() => new JObject
    {
        ["format"] = Format,
        ["product"] = Product,
        ["platform"] = Platform,
        ["version"] = Version.ToString(3),
        ["asset"] = Asset,
        ["size"] = Size,
        ["sha256"] = Sha256,
        ["exe"] = Exe,
        ["exeSize"] = ExeSize,
        ["exeSha256"] = ExeSha256,
    }.ToString(Formatting.Indented);

    // Throws FormatException with the reason when the manifest is not
    // usable; the signature is checked BEFORE anything in it is read.
    public static ReleaseManifest Verify(byte[] manifestBytes, string signatureBase64, string publicKeyPem)
    {
        byte[] signature;
        try { signature = Convert.FromBase64String(signatureBase64.Trim()); }
        catch (FormatException) { throw new FormatException("the release signature is not readable"); }
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(publicKeyPem);
            if (!key.VerifyData(manifestBytes, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                throw new FormatException("the release is not signed by Chatterbox's publisher key — nothing was installed");
        }
        JObject j;
        try { j = JObject.Parse(Encoding.UTF8.GetString(manifestBytes)); }
        catch (JsonException) { throw new FormatException("the signed release manifest is not readable"); }
        if (j["format"]?.Value<int>() != Format) throw new FormatException("the release manifest has an unknown format");
        var version = Version.TryParse(j["version"]?.ToString(), out var v) && v.Build >= 0 && v.Revision < 0
            ? v : throw new FormatException("the release manifest has no x.y.z version");
        string Str(string name) => j[name]?.ToString() is { Length: > 0 } v ? v : throw new FormatException($"the release manifest has no {name}");
        long Num(string name)
        {
            long n = j[name]?.Value<long?>() ?? 0;
            return n > 0 ? n : throw new FormatException($"the release manifest has no {name}");
        }
        string Hash(string name) => Str(name) is { Length: 64 } h && IsHex(h) ? h.ToLowerInvariant() : throw new FormatException($"the release manifest's {name} is not a SHA-256");
        return new ReleaseManifest(Str("product"), Str("platform"), version, Str("asset"), Num("size"), Hash("sha256"),
            Str("exe"), Num("exeSize"), Hash("exeSha256"));
    }

    public static string Sign(string manifestJson, string privateKeyPem, out byte[] manifestBytes)
    {
        manifestBytes = Encoding.UTF8.GetBytes(manifestJson);
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        return Convert.ToBase64String(key.SignData(manifestBytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    private static bool IsHex(string s)
    {
        foreach (var c in s) if (!Uri.IsHexDigit(c)) return false;
        return true;
    }
}
