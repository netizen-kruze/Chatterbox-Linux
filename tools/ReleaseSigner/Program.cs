using System.IO.Compression;
using System.Security.Cryptography;
using Chatterbox;

// ReleaseSigner keygen <private-key.pem>
//     Makes the publisher key pair. Writes the private key (refuses to
//     overwrite one) and prints the public key for ReleaseManifest.cs.
//
// ReleaseSigner sign <release file> <version> <private-key.pem> [platform] [exe-name]
//     Writes <file>.manifest.json and <file>.manifest.sig beside the release
//     file and prints the SHA-256 line for the release notes (versions
//     before 1.8.0 read it). The Linux release (platform linux-x64, the
//     default here) is the program itself: the manifest names that one
//     file as both the asset and the program. Platform win-x64 signs a zip
//     holding exe-name, as the Windows build's copy of this tool does.
//
// ReleaseSigner verify <release file> <public-key.pem | ->
//     Checks a signed release the way the app will ("-" = the key built
//     into ReleaseManifest.cs).
return args.FirstOrDefault() switch
{
    "keygen" when args.Length == 2 => KeyGen(args[1]),
    "sign" when args.Length is >= 4 and <= 6 => Sign(args[1], args[2], args[3],
        args.Length > 4 ? args[4] : ReleaseManifest.LinuxPlatform,
        args.Length > 5 ? args[5] : (args.Length > 4 && args[4] == ReleaseManifest.WindowsPlatform ? "Chatterbox.exe" : "Chatterbox")),
    "verify" when args.Length == 3 => Verify(args[1], args[2]),
    _ => Usage(),
};

static int Usage()
{
    Console.Error.WriteLine("usage: ReleaseSigner keygen <private-key.pem> | sign <file> <version> <private-key.pem> [platform] [exe] | verify <file> <public-key.pem|->");
    return 2;
}

static int KeyGen(string path)
{
    if (File.Exists(path)) { Console.Error.WriteLine($"{path} exists — not overwriting a signing key"); return 1; }
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
    File.WriteAllText(path, key.ExportPkcs8PrivateKeyPem());
    Console.WriteLine(key.ExportSubjectPublicKeyInfoPem());
    return 0;
}

static string Sha(Stream s) => Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();

static int Sign(string zipPath, string version, string keyPath, string platform, string exeName)
{
    var zipInfo = new FileInfo(zipPath);
    string zipSha;
    using (var s = zipInfo.OpenRead()) zipSha = Sha(s);
    long exeSize;
    string exeSha;
    if (platform == ReleaseManifest.LinuxPlatform)
    {
        // The release file is the program.
        exeSize = zipInfo.Length;
        exeSha = zipSha;
    }
    else
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e => e.FullName == exeName)
            ?? throw new InvalidOperationException($"{exeName} is not at the top of {zipPath}");
        exeSize = entry.Length;
        using var s = entry.Open();
        exeSha = Sha(s);
    }
    var manifest = new ReleaseManifest(ReleaseManifest.ProductName, platform, Version.Parse(version),
        zipInfo.Name, zipInfo.Length, zipSha, exeName, exeSize, exeSha);
    var signature = ReleaseManifest.Sign(manifest.ToJson(), File.ReadAllText(keyPath), out var bytes);
    File.WriteAllBytes(zipPath + ReleaseManifest.ManifestSuffix, bytes);
    File.WriteAllText(zipPath + ReleaseManifest.SignatureSuffix, signature);
    // Prove the pair verifies before anyone uploads it.
    using (var key = ECDsa.Create())
    {
        key.ImportFromPem(File.ReadAllText(keyPath));
        ReleaseManifest.Verify(bytes, signature, key.ExportSubjectPublicKeyInfoPem());
    }
    Console.WriteLine($"SHA-256: {zipSha}");
    return 0;
}

static int Verify(string zipPath, string publicKeyPath)
{
    var pem = publicKeyPath == "-" ? ReleaseManifest.PublisherPublicKeyPem : File.ReadAllText(publicKeyPath);
    var m = ReleaseManifest.Verify(File.ReadAllBytes(zipPath + ReleaseManifest.ManifestSuffix),
        File.ReadAllText(zipPath + ReleaseManifest.SignatureSuffix), pem);
    string sha;
    using (var s = File.OpenRead(zipPath)) sha = Sha(s);
    if (sha != m.Sha256 || new FileInfo(zipPath).Length != m.Size) { Console.Error.WriteLine("the release file does not match its manifest"); return 1; }
    if (m.Platform == ReleaseManifest.LinuxPlatform && (m.ExeSha256 != m.Sha256 || m.ExeSize != m.Size || m.Exe != "Chatterbox"))
    { Console.Error.WriteLine("a linux-x64 manifest must name the file itself as the program Chatterbox"); return 1; }
    Console.WriteLine($"OK: {m.Product} {m.Version.ToString(3)} {m.Platform}, signed");
    return 0;
}
