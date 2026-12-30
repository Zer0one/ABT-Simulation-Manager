using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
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

    internal const int DefaultMinutes = 2, MaxMinutes = 1440;
    const string Script = "app/js/main.js", Index = "app/index.html";
    const string Prefix = "ABTSim-FIN-";
    // SHA-256 over the ordered pairs SHA256(entry name), SHA256(uncompressed data)
    // of the approved 1.1 module. Deflate can produce different bytes on other hosts.
    const string CatalogDigest = "49313C01C6FDABC976E3C813D327472EFF5D5A9F24CCA6B49907D2C19992C09A";
    static readonly UTF8Encoding Utf8 = new(false, true);

    static byte[] Edit(byte[] bytes, string name, int minutes, bool restore)
    {
        var text = Utf8.GetString(bytes);
        string key = minutes.ToString("D4", CultureInfo.InvariantCulture);
        string ms = (minutes * 60000).ToString(CultureInfo.InvariantCulture);
        void Change(string template, string configured) {
            var (from, to) = restore ? (configured, template) : (template, configured);
            int i = text.IndexOf(from, StringComparison.Ordinal);
            Local.Require(i >= 0 && i == text.LastIndexOf(from, StringComparison.Ordinal), Unexpected);
            text = text.Replace(from, to, StringComparison.Ordinal);
        }
        if (name == Script) {
            Change("const lifetime = 120000;", $"const lifetime = {ms};");
            Change("__abtFinComponents_v1\"", $"__abtFinComponents_v2_{key}\"");
        } else {
            // A new duration must not load a previously cached browser script.
            Change("js/main.js?abt-fin=68107d7a2a32\"", $"js/main.js?abt-fin=68107d7a2a32-{key}\"");
        }
        return Utf8.GetBytes(text);
    }

    // Only the verified, private pack is ever used as a template. Consume part
    // of its ZIP comment as padding to preserve the exact ext4 file length.
    internal static byte[] Configure(byte[] template, int minutes)
    {
        Local.Require(minutes is >= 1 and <= MaxMinutes && template.Length == ModuleLength &&
            Convert.ToHexString(SHA256.HashData(template)) == ModuleDigest, Unexpected);
        // The 120-second default is exactly the stock 1.1 cache module.
        if (minutes == 2) return template;
        using var buffer = new MemoryStream(ModuleLength);
        buffer.Write(template);
        buffer.Position = 0;
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, true)) {
            zip.Comment = "";
            foreach (var name in new[] { Script, Index }) {
                using var stream = zip.GetEntry(name)!.Open();
                var original = new byte[stream.Length];
                stream.ReadExactly(original);
                var edited = Edit(original, name, minutes, false);
                stream.Position = 0;
                stream.SetLength(0);
                stream.Write(edited);
            }
        }
        int padding = ModuleLength - (int)buffer.Length;
        var marker = Prefix + minutes.ToString("D4", CultureInfo.InvariantCulture);
        Local.Require(padding >= marker.Length + 64 && padding <= ushort.MaxValue, Unexpected);
        // ZIP end-of-central-directory ends in a 16-bit comment length.
        buffer.Position = buffer.Length - 2;
        using var writer = new BinaryWriter(buffer, Utf8, true);
        writer.Write((ushort)padding);
        // Include ZIP headers and compressed bytes as well as the payload check below.
        marker += Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Position)));
        writer.Write(Utf8.GetBytes(marker.PadRight(padding)));
        var result = buffer.ToArray();
        Local.Require(result.Length == ModuleLength && ConfiguredMinutes(result) == minutes, Unexpected);
        return result;
    }

    // Also recognize imported station disks and allow returning to OFF after
    // the pack has been replaced. Never trust a duration marker on its own.
    internal static int ConfiguredMinutes(byte[] module)
    {
        try {
            using var zip = new ZipArchive(new MemoryStream(module, 0, ModuleLength, false), ZipArchiveMode.Read);
            var comment = zip.Comment;
            int digits = Prefix.Length + 4;
            Local.Require(comment.Length >= digits + 64 && comment.StartsWith(Prefix, StringComparison.Ordinal) &&
                comment.AsSpan(digits + 64).IndexOfAnyExcept(' ') < 0 && zip.Entries.Count == 248, Unexpected);
            var fingerprint = Convert.ToHexString(SHA256.HashData(module.AsSpan(0, ModuleLength - comment.Length)));
            Local.Require(comment.AsSpan(digits, 64).SequenceEqual(fingerprint), Unexpected);
            int minutes = int.Parse(comment.AsSpan(Prefix.Length, 4), NumberStyles.None, CultureInfo.InvariantCulture);
            Local.Require(minutes is >= 1 and <= MaxMinutes, Unexpected);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long remaining = 11 * 1024 * 1024;
            foreach (var entry in zip.Entries) {
                Local.Require(entry.Length <= remaining && entry.Length >= 0, Unexpected);
                remaining -= entry.Length;
                using var input = entry.Open();
                var data = new byte[entry.Length];
                input.ReadExactly(data);
                Local.Require(input.ReadByte() == -1, Unexpected);
                if (entry.FullName is Script or Index) data = Edit(data, entry.FullName, minutes, true);
                hash.AppendData(SHA256.HashData(Utf8.GetBytes(entry.FullName)));
                hash.AppendData(SHA256.HashData(data));
            }
            Local.Require(Convert.ToHexString(hash.GetHashAndReset()) == CatalogDigest, Unexpected);
            return minutes;
        } catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or OverflowException) {
            throw new OperatorError(Unexpected);
        }
    }

    internal static void Prepare(ExtraProfile profile, string disk, bool enabled, int minutes = DefaultMinutes)
    {
        Local.Require(profile.Model == UnofficialPack.Model && Path.IsPathFullyQualified(disk) &&
            Path.IsPathFullyQualified(profile.BaseDisk) && !File.GetAttributes(disk).HasFlag(FileAttributes.ReparsePoint), Unexpected);
        var dir = Path.GetDirectoryName(disk)!;
        var id = ".fin-" + Guid.NewGuid().ToString("N");
        string readback = Path.Combine(dir, id + ".slice"), module = Path.Combine(dir, id + ".bin"),
            candidate = Path.Combine(dir, id + ".qcow2");
        Local.Require(!enabled || minutes is >= 1 and <= MaxMinutes, Unexpected);
        try {
            var current = ReadModule(dir, disk, profile.BaseDisk, readback);
            if (current == Original && !enabled) return;
            if (current == ModuleDigest && enabled && minutes == 2) return;
            if (current != Original && current != ModuleDigest) {
                int installed = ConfiguredMinutes(File.ReadAllBytes(readback));
                if (enabled && installed == minutes) return;
            }
            var contents = new byte[ModuleLength];
            if (enabled) {
                var path = Path.Combine(Path.GetDirectoryName(profile.BaseDisk)!, FileName);
                Local.Require(File.Exists(path) && new FileInfo(path).Length == ModuleLength &&
                    !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), Unavailable);
                using var input = File.OpenRead(path);
                input.ReadExactly(contents);
                contents = Configure(contents, minutes);
            } else {
                using var input = File.OpenRead(profile.BaseDisk);
                input.Position = Offset;
                input.ReadExactly(contents);
            }
            var expected = Convert.ToHexString(SHA256.HashData(contents));
            Local.Require(enabled || expected == Original, Unexpected);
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
