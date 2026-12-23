using System.IO.Compression;
using System.Security.Cryptography;

namespace StreamioSetup.Core;

/// <summary>A release already contains the pinned binary. It is downloaded only for recovery or packaging.</summary>
public sealed class NssmPackage
{
    internal sealed record Pins(string Exe, string Zip);

    private static readonly Pins Official = new(
        "F689EE9AF94B00E9E3F0BB072B34CAAF207F32DCB4F5782FC9CA351DF9A06C97",
        "727D1E42275C605E0F04ABA98095C38A8E1E46DEF453CDFFCE42869428AA6743");

    private const string Url = "https://nssm.cc/release/nssm-2.24.zip";

    private readonly INetwork network;
    private readonly Pins pins;

    public NssmPackage(INetwork network) : this(network, Official) { }

    internal NssmPackage(INetwork network, Pins pins)
    {
        this.network = network;
        this.pins = pins;
    }

    public const string Verified = "Verified NSSM 2.24 win64";

    /// <summary>Verifies nssm.exe in the directory, or puts a verified copy there. Never overwrites a file.</summary>
    public void Ensure(string directory, string? source = null)
    {
        var target = Path.Combine(directory, "nssm.exe");
        if (Path.Exists(target))
        {
            Verify(target);
            return;
        }
        byte[] content;
        if (string.IsNullOrEmpty(source))
        {
            // Keep the archive in memory. A temporary file could be replaced between the check and the copy.
            var zip = network.Download(Url, TimeSpan.FromSeconds(90));
            Confirm(SHA256.HashData(zip), pins.Zip, Url);
            using var archive = new ZipArchive(new MemoryStream(zip));
            var entry = archive.GetEntry("nssm-2.24/win64/nssm.exe") ?? throw new SetupException($"Missing nssm.exe in {Url}");
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            content = memory.ToArray();
            Confirm(SHA256.HashData(content), pins.Exe, $"{Url} nssm.exe");
        }
        else
        {
            content = File.ReadAllBytes(source);
            Confirm(SHA256.HashData(content), pins.Exe, source);
        }
        using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write)) file.Write(content);
        Verify(target);
    }

    public void Verify(string path)
    {
        using var stream = File.OpenRead(path);
        Confirm(SHA256.HashData(stream), pins.Exe, path);
    }

    private static void Confirm(byte[] hash, string expected, string path)
    {
        if (Convert.ToHexString(hash) != expected) throw new SetupException($"SHA-256 mismatch for {path}");
    }
}
