// Release helper for iPrtSc's in-app updates.
//
//   keygen <private-key.pem>
//       Makes a new ECDSA P-256 key pair: writes the private key (keep it secret and backed
//       up; never commit it) and prints the public key to paste into UpdateService.PublicKey.
//
//   manifest <setup.exe> <version> <download-url> <private-key.pem> <latest.json> [notes.md]
//       Writes latest.json for a release: version, url, size, SHA-256 of the setup and a
//       signature over them. The app installs only a setup whose hash matches a manifest
//       signed with the key whose public half it carries.
//
// The signed text must match UpdateService.SignedText in the app.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static string SignedText(string version, string sha256, long size) =>
    $"iPrtSc update\n{version}\n{sha256}\n{size}";

try
{
    switch (args.FirstOrDefault())
    {
        case "keygen" when args.Length == 2:
        {
            if (File.Exists(args[1])) throw new InvalidOperationException($"{args[1]} already exists; not overwriting a key.");
            using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
            File.WriteAllText(args[1], ec.ExportPkcs8PrivateKeyPem());
            Console.WriteLine($"Private key: {Path.GetFullPath(args[1])}");
            Console.WriteLine("Public key (UpdateService.PublicKey):");
            Console.WriteLine(Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()));
            return 0;
        }
        case "manifest" when args.Length is 6 or 7:
        {
            string setup = args[1], version = args[2], url = args[3], keyPath = args[4], output = args[5];
            string notes = args.Length == 7 ? File.ReadAllText(args[6]).Trim() : "";

            byte[] hash;
            using (var fs = File.OpenRead(setup)) hash = SHA256.HashData(fs);
            string sha = Convert.ToHexString(hash).ToLowerInvariant();
            long size = new FileInfo(setup).Length;

            using var ec = ECDsa.Create();
            ec.ImportFromPem(File.ReadAllText(keyPath));
            byte[] sig = ec.SignData(Encoding.UTF8.GetBytes(SignedText(version, sha, size)), HashAlgorithmName.SHA256);

            var manifest = new
            {
                version,
                url,
                size,
                sha256 = sha,
                signature = Convert.ToBase64String(sig),
                notes,
                pub_date = DateTime.UtcNow.ToString("o")
            };
            File.WriteAllText(output, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Console.WriteLine($"{output}: {version}, {size} bytes, sha256 {sha}");
            return 0;
        }
        default:
            Console.Error.WriteLine("Usage:\n  keygen <private-key.pem>\n  manifest <setup.exe> <version> <url> <private-key.pem> <latest.json> [notes.md]");
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
