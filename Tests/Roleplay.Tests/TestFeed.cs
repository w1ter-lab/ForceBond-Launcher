using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForceBond.Updates;

namespace ForceBond.Launcher.Tests;

// Builds a signed manifest and package from a folder, so an update can be tested without publishing anything.
// Usage: dotnet run --project Tests/Roleplay.Tests -- make-feed <package folder> <output folder> [version] [product]
internal static class TestFeed
{
    public static RSA NewKey() => RSA.Create(3072);

    public static (SignedRelease Signed, string Zip) Build(string sourceFolder, string outputFolder, RSA key, string version, string? product = "roleplay",
        string? url = null, string notes = "Test release.", Func<ReleaseManifest, ReleaseManifest>? tweak = null)
    {
        Directory.CreateDirectory(outputFolder);
        string zip = Path.Combine(outputFolder, $"roleplay-{version}.zip");
        if (File.Exists(zip)) File.Delete(zip);
        var files = new List<PackageFile>();
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            foreach (string path in Directory.EnumerateFiles(sourceFolder, "*", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
            {
                string relative = Path.GetRelativePath(sourceFolder, path).Replace('\\', '/');
                archive.CreateEntryFromFile(path, relative, CompressionLevel.Optimal);
                files.Add(new PackageFile(relative, new FileInfo(path).Length, UpdateFiles.Hash(path)));
            }
        var manifest = new ReleaseManifest(1, version, notes, url ?? $"https://example.invalid/roleplay-{version}.zip", new FileInfo(zip).Length, UpdateFiles.Hash(zip), files.ToArray(), product);
        if (tweak is not null) manifest = tweak(manifest);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateFiles.Json);
        byte[] signature = key.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var signed = new SignedRelease(Convert.ToBase64String(payload), Convert.ToBase64String(signature));
        File.WriteAllBytes(Path.Combine(outputFolder, "roleplay-manifest.json"), JsonSerializer.SerializeToUtf8Bytes(signed, UpdateFiles.Json));
        return (signed, zip);
    }

    public static int Run(string[] args)
    {
        if (args.Length < 3) { Console.Error.WriteLine("make-feed <package folder> <output folder> [version] [product]"); return 2; }
        string output = Path.GetFullPath(args[2]); string keyFile = Path.Combine(output, "test-signing-key.pem");
        using var key = NewKey();
        Directory.CreateDirectory(output);
        File.WriteAllText(keyFile, key.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(Path.Combine(output, "test-public-key.pem"), key.ExportSubjectPublicKeyInfoPem());
        Build(Path.GetFullPath(args[1]), output, key, args.Length > 3 ? args[3] : "0.0.1", args.Length > 4 ? args[4] : "roleplay");
        Console.WriteLine("Wrote manifest, package and a throw-away test key to " + output);
        return 0;
    }
}
