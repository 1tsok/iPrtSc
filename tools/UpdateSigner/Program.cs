// Release helper for iPrtSc's in-app updates.
//
//   keygen <private-key.pem>
//       Makes a new ECDSA P-256 key pair: writes the private key (keep it secret and backed
//       up; never commit it) and prints the public key to paste into UpdateService.PublicKey.
//
//   manifest <setup.exe> <version> <download-url> <private-key.pem> <latest.json>
//            [--notes notes.md] [--patch <patch.exe> <from-version> <patch-url>]
//       Writes latest.json for a release: version, url, size, SHA-256 of the setup and a
//       signature over them. With --patch it also lists a patch (only the files changed since
//       <from-version>), signed on its own; a copy on <from-version> downloads that instead.
//       The app installs only a file whose hash matches a manifest signed with the key whose
//       public half it carries.
//
// The signed texts must match UpdateService.SignedText / PatchSignedText in the app.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static string SignedText(string version, string sha256, long size) =>
    $"iPrtSc update\n{version}\n{sha256}\n{size}";

static string PatchSignedText(string from, string version, string sha256, long size) =>
    $"iPrtSc patch\n{from}\n{version}\n{sha256}\n{size}";

static (string Sha, long Size) Measure(string path)
{
    using var fs = File.OpenRead(path);
    return (Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant(), fs.Length);
}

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
        case "manifest" when args.Length >= 6:
        {
            string setup = args[1], version = args[2], url = args[3], keyPath = args[4], output = args[5];
            string notes = "";
            (string Exe, string From, string Url)? patch = null;
            for (int i = 6; i < args.Length; i++)
            {
                if (args[i] == "--notes" && i + 1 < args.Length) notes = File.ReadAllText(args[++i]).Trim();
                else if (args[i] == "--patch" && i + 3 < args.Length) { patch = (args[i + 1], args[i + 2], args[i + 3]); i += 3; }
                else throw new ArgumentException($"Unknown argument: {args[i]}");
            }

            using var ec = ECDsa.Create();
            ec.ImportFromPem(File.ReadAllText(keyPath));
            string Sign(string text) =>
                Convert.ToBase64String(ec.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256));

            var (sha, size) = Measure(setup);
            var patches = new List<object>();
            if (patch is { } p)
            {
                var (pSha, pSize) = Measure(p.Exe);
                patches.Add(new { from = p.From, url = p.Url, size = pSize, sha256 = pSha, signature = Sign(PatchSignedText(p.From, version, pSha, pSize)) });
                Console.WriteLine($"  patch from {p.From}: {pSize} bytes, sha256 {pSha}");
            }

            var manifest = new
            {
                version,
                url,
                size,
                sha256 = sha,
                signature = Sign(SignedText(version, sha, size)),
                patches,
                notes,
                pub_date = DateTime.UtcNow.ToString("o")
            };
            File.WriteAllText(output, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }) + "\n");
            Console.WriteLine($"{output}: {version}, {size} bytes, sha256 {sha}");
            return 0;
        }
        default:
            Console.Error.WriteLine("Usage:\n  keygen <private-key.pem>\n  manifest <setup.exe> <version> <url> <private-key.pem> <latest.json> [--notes notes.md] [--patch <patch.exe> <from> <url>]");
            return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
