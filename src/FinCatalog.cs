using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace AbtSim;

// PXG3.W100-2 v2 only. The optional module is the same size as the original and
// occupies its one existing, contiguous ext4 extent. No partition metadata changes.
internal static class FinCatalog
{
    internal const string FileName = "finbuilder.bin";
    internal const int ModuleLength = 2745930;
    internal const string ModuleDigest = "3A2C2127820A897CBD70AB63AF63AFD55295A816FA610BB51CEB45FAF6CBB149";
    const string Original = "D5A65E9E9B5E7320F90738DCDFDACC8C10EEAFFE3C46164B3EAFF25BF3D3E556";
    const int Offset = 104267776, SpanLength = 671 * 4096;
    const string Unavailable = "Cache componenti FIN non disponibile. Importa il pack PXG3 1.1.";
    const string Unexpected = "Modulo Graphics Builder non riconosciuto. Il disco della stazione è invariato.";

    internal static bool Available {
        get {
            try {
                var f = new FileInfo(Path.Combine(UnofficialPack.Root, FileName));
                return f.Exists && f.Length == ModuleLength && (f.Attributes & FileAttributes.ReparsePoint) == 0;
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    static void Run(string dir, string binary, params string[] args)
    {
#if ABT_LINUX
        string tool = "/usr/bin/" + binary;
#else
        string tool = Local.Binary(binary);
#endif
        Local.Require(File.Exists(tool), "Per il profilo PXG3 occorre " + binary + ".");
        var start = new ProcessStartInfo(tool) {
            WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new OperatorError("Avvio di " + binary + " non riuscito.");
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        if (!process.WaitForExit(60000)) {
            process.Kill();
            process.WaitForExit();
            throw new OperatorError("Tempo scaduto nella verifica di Graphics Builder.");
        }
        Local.Require(process.ExitCode == 0, "Verifica Graphics Builder non riuscita. Controlla disco, spazio libero e " + binary + ".");
    }

    // Always override backing paths, including on an imported station.
    static object Disk(string image, string basis) => new {
        driver = "qcow2", file = new { driver = "file", filename = image },
        backing = new { driver = "raw", file = new { driver = "file", filename = basis } }
    };

    static string ReadModule(string dir, string image, string basis, string temp)
    {
        var slice = new { driver = "raw", offset = Offset, size = SpanLength, file = Disk(image, basis) };
        Run(dir, "qemu-img", "convert", "-O", "raw", "json:" + JsonSerializer.Serialize(slice), temp);
        var bytes = File.ReadAllBytes(temp);
        Local.Require(bytes.Length == SpanLength, Unexpected);
        return Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, ModuleLength)));
    }

    internal static void Prepare(ExtraProfile profile, string disk, bool enabled)
    {
        Local.Require(profile.Model == UnofficialPack.Model && Path.IsPathFullyQualified(disk) &&
            Path.IsPathFullyQualified(profile.BaseDisk) && !File.GetAttributes(disk).HasFlag(FileAttributes.ReparsePoint), Unexpected);
        var dir = Path.GetDirectoryName(disk)!;
        var id = ".fin-" + Guid.NewGuid().ToString("N");
        string readback = Path.Combine(dir, id + ".slice"), module = Path.Combine(dir, id + ".bin"),
            candidate = Path.Combine(dir, id + ".qcow2");
        var expected = enabled ? ModuleDigest : Original;
        try {
            var current = ReadModule(dir, disk, profile.BaseDisk, readback);
            if (current == expected) return;
            Local.Require(current == (enabled ? Original : ModuleDigest), Unexpected);
            var contents = new byte[ModuleLength];
            if (enabled) {
                var path = Path.Combine(Path.GetDirectoryName(profile.BaseDisk)!, FileName);
                Local.Require(File.Exists(path) && new FileInfo(path).Length == ModuleLength &&
                    !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), Unavailable);
                using var input = File.OpenRead(path);
                input.ReadExactly(contents);
            } else {
                using var input = File.OpenRead(profile.BaseDisk);
                input.Position = Offset;
                input.ReadExactly(contents);
            }
            Local.Require(Convert.ToHexString(SHA256.HashData(contents)) == expected, Unexpected);
            using (var output = new FileStream(module, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                var initial = File.ReadAllBytes(readback);
                contents.CopyTo(initial, 0);
                output.Write(initial);
            }
            // A station may have already copied up this extent. Stage writes only
            // when changing mode. A failed conversion/check never modifies the AS.
            var stamp = File.GetLastWriteTimeUtc(disk);
            File.Copy(disk, candidate);
            string spec = "json:" + JsonSerializer.Serialize(Disk(candidate, profile.BaseDisk));
            // Use binary I/O also on Windows. The qemu-io 7.2 -s command
            // reads its pattern as text and can truncate it at byte 0x1a.
            var slice = new { driver = "raw", offset = Offset, size = SpanLength, file = Disk(candidate, profile.BaseDisk) };
            Run(dir, "qemu-img", "convert", "-n", "-f", "raw", "-S", "0", module, "json:" + JsonSerializer.Serialize(slice));
            Run(dir, "qemu-img", "check", "-q", spec);
            Local.Require(ReadModule(dir, candidate, profile.BaseDisk, readback) == expected &&
                File.GetLastWriteTimeUtc(disk) == stamp, Unexpected);
            File.Move(candidate, disk, overwrite: true);
        } finally {
            File.Delete(readback);
            File.Delete(module);
            File.Delete(candidate);
        }
    }
}
