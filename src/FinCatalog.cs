using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;

namespace AbtSim;

// PXG3.W100-2 v2 only. Both modules exactly fill their original files.
// Their contiguous ext4 extents include some trailing bytes we must preserve.
internal static class FinCatalog
{
    internal const string FileName = "finbuilder.bin";
    internal const int ModuleLength = 2745930;
    internal const string ModuleDigest = "3A2C2127820A897CBD70AB63AF63AFD55295A816FA610BB51CEB45FAF6CBB149";
    const string Original = "D5A65E9E9B5E7320F90738DCDFDACC8C10EEAFFE3C46164B3EAFF25BF3D3E556";
    internal const string LoadFileName = "finload.bin";
    internal const int LoadModuleLength = 1047963;
    const string LoadOriginal = "B557263098BEC6314457D80C68A80EBB6D58E5B9E043D622D79D3D14FBD115AE";
    const string Unavailable = "Cache componenti FIN non disponibile. Importa il pack PXG3 1.1 o successivo.";
    const string Unexpected = "Modulo Graphics Builder non riconosciuto. Il disco della stazione è invariato.";
    const string UnexpectedLoad = "Modulo di caricamento FIN non riconosciuto. Il disco della stazione è invariato.";
    const string Changed = "Il disco della stazione è stato modificato durante la preparazione dei moduli FIN.";

    readonly record struct Extent(int Offset, int Size, int SpanLength, string Error) {
        internal string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, Size)));
    }
    static readonly Extent Builder = new(104267776, ModuleLength, 671 * 4096, Unexpected);
    static readonly Extent Loader = new(59224064, LoadModuleLength, 256 * 4096, UnexpectedLoad);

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
            throw new OperatorError("Tempo scaduto nella verifica dei moduli FIN.");
        }
        Local.Require(process.ExitCode == 0, "Verifica moduli FIN non riuscita. Controlla disco, spazio libero e " + binary + ".");
    }

    // Always override backing paths, including on an imported station.
    static object Disk(string image, string basis) => new {
        driver = "qcow2", file = new { driver = "file", filename = image },
        backing = new { driver = "raw", file = new { driver = "file", filename = basis } }
    };

    static string Slice(string image, string basis, Extent area) => "json:" + JsonSerializer.Serialize(new {
        driver = "raw", offset = area.Offset, size = area.SpanLength, file = Disk(image, basis)
    });

    static byte[] ReadSlice(string dir, string image, string basis, string temp, Extent area)
    {
        Run(dir, "qemu-img", "convert", "-O", "raw", Slice(image, basis, area), temp);
        var bytes = File.ReadAllBytes(temp);
        Local.Require(bytes.Length == area.SpanLength, area.Error);
        return bytes;
    }

    static void WriteSlice(string dir, string image, string basis, string temp, Extent area, byte[] bytes)
    {
        // qemu-io 7.2 -s may truncate binary files at 0x1a on Windows.
        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            output.Write(bytes);
        Run(dir, "qemu-img", "convert", "-n", "-f", "raw", "-S", "0", temp, Slice(image, basis, area));
        File.Delete(temp);
    }

    // Only the original base and the two approved pack files may supply replacement data.
    static byte[] Replacement(string basis, Extent area, string? module, string expected, string error)
    {
        var path = module == null ? basis : Path.Combine(Path.GetDirectoryName(basis)!, module);
        Local.Require(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), error);
        using var input = File.OpenRead(path);
        if (module == null) input.Position = area.Offset;
        else Local.Require(input.Length == area.Size, error);
        var data = new byte[area.Size];
        input.ReadExactly(data);
        Local.Require(area.Digest(data) == expected, area.Error);
        return data;
    }

    internal const int DefaultMinutes = 2, MaxMinutes = 1440;
    const string Script = "app/js/main.js", Index = "app/index.html";
    const string Prefix = "ABTSim-FIN-";
    // SHA-256 over the ordered pairs SHA256(entry name), SHA256(uncompressed data)
    // of the legacy 1.1 module. New releases sign their own normalized digest.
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
            // The template's release key is covered by its signed catalog hash.
            const string tag = "js/main.js?abt-fin=";
            int pos = text.IndexOf(tag, StringComparison.Ordinal);
            Local.Require(pos >= 0 && pos == text.LastIndexOf(tag, StringComparison.Ordinal) &&
                pos + tag.Length + 12 < text.Length, Unexpected);
            var releaseKey = text.Substring(pos + tag.Length, 12);
            foreach (var ch in releaseKey) Local.Require(Uri.IsHexDigit(ch), Unexpected);
            Change($"{tag}{releaseKey}\"", $"{tag}{releaseKey}-{key}\"");
        }
        return Utf8.GetBytes(text);
    }

    // Builder payload verification is shared by the private package and a station
    // using a custom lifetime. Only the two supported settings are normalized.
    static string NormalizedDigest(ZipArchive zip, int? installedMinutes)
    {
        Local.Require(zip.Entries.Count == 248, Unexpected);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long remaining = 11 * 1024 * 1024;
        int scripts = 0, indexes = 0;
        foreach (var entry in zip.Entries) {
            Local.Require(entry.Length <= remaining && entry.Length >= 0, Unexpected);
            remaining -= entry.Length;
            using var input = entry.Open();
            var data = new byte[entry.Length];
            input.ReadExactly(data);
            Local.Require(input.ReadByte() == -1, Unexpected);
            if (entry.FullName is Script or Index) {
                if (entry.FullName == Script) scripts++;
                else indexes++;
                if (installedMinutes is int minutes) data = Edit(data, entry.FullName, minutes, true);
                else _ = Edit(data, entry.FullName, DefaultMinutes, false); // Require the 1.1 template schema.
            }
            hash.AppendData(SHA256.HashData(Utf8.GetBytes(entry.FullName)));
            hash.AppendData(SHA256.HashData(data));
        }
        Local.Require(scripts == 1 && indexes == 1, Unexpected);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // The caller authenticates the release before supplying its hashes.
    internal static void ValidateTemplate(byte[] template, FinRelease release)
    {
        Local.Require(template.Length == ModuleLength && Builder.Digest(template) == release.BuilderHash, Unexpected);
        try {
            using var zip = new ZipArchive(new MemoryStream(template, false), ZipArchiveMode.Read);
            Local.Require(NormalizedDigest(zip, null) == release.CatalogHash, Unexpected);
        } catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or OverflowException) {
            throw new OperatorError(Unexpected);
        }
    }

    // Only the verified, private pack is ever used as a template. Consume part
    // of its ZIP comment as padding to preserve the exact ext4 file length.
    internal static byte[] Configure(byte[] template, int minutes, FinRelease? release = null)
    {
        Local.Require(minutes is >= 1 and <= MaxMinutes, Unexpected);
        if (release != null) ValidateTemplate(template, release);
        else Local.Require(template.Length == ModuleLength && Builder.Digest(template) == ModuleDigest, Unexpected);
        // The 120-second default is the unmodified cache template.
        if (minutes == DefaultMinutes) return template;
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
        Local.Require(result.Length == ModuleLength && ConfiguredMinutes(result, out var digest) == minutes &&
            digest == (release?.CatalogHash ?? CatalogDigest), Unexpected);
        return result;
    }

    // Also recognize imported station disks and allow returning to OFF after
    // the pack has been replaced. Never trust a duration marker on its own.
    internal static int ConfiguredMinutes(byte[] module)
    {
        int minutes = ConfiguredMinutes(module, out var digest);
        Local.Require(digest == CatalogDigest, Unexpected);
        return minutes;
    }

    // The caller must match the returned digest against the current release
    // or an authenticated release from the same profile's history.
    internal static int ConfiguredMinutes(byte[] module, out string catalogDigest)
    {
        try {
            using var zip = new ZipArchive(new MemoryStream(module, 0, ModuleLength, false), ZipArchiveMode.Read);
            var comment = zip.Comment;
            int digits = Prefix.Length + 4;
            Local.Require(comment.Length >= digits + 64 && comment.StartsWith(Prefix, StringComparison.Ordinal) &&
                comment.AsSpan(digits + 64).IndexOfAnyExcept(' ') < 0, Unexpected);
            var fingerprint = Convert.ToHexString(SHA256.HashData(module.AsSpan(0, ModuleLength - comment.Length)));
            Local.Require(comment.AsSpan(digits, 64).SequenceEqual(fingerprint), Unexpected);
            int minutes = int.Parse(comment.AsSpan(Prefix.Length, 4), NumberStyles.None, CultureInfo.InvariantCulture);
            Local.Require(minutes is >= 1 and <= MaxMinutes, Unexpected);
            catalogDigest = NormalizedDigest(zip, minutes);
            return minutes;
        } catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException or OverflowException) {
            throw new OperatorError(Unexpected);
        }
    }

    static bool BuilderNeedsUpdate(ExtraProfile profile, byte[] builder, bool enabled, int minutes)
    {
        var digest = Builder.Digest(builder);
        if (digest == Original) return enabled;
        if (digest == ModuleDigest || FinRelease.KnowsBuilder(profile, digest))
            return !enabled || minutes != DefaultMinutes || digest != (profile.Signed?.BuilderHash ?? ModuleDigest);
        int installed = ConfiguredMinutes(builder, out var catalog);
        Local.Require(catalog == CatalogDigest || FinRelease.KnowsCatalog(profile, catalog), Unexpected);
        return !enabled || minutes != installed || minutes == DefaultMinutes ||
            catalog != (profile.Signed?.CatalogHash ?? CatalogDigest);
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
        var release = profile.Signed;
        Local.Require(profile.HasFinLoadModule == (release != null), UnexpectedLoad);
        if (release != null) FinRelease.Remember(profile);
        try {
            string basis = profile.BaseDisk;
            var stamp = File.GetLastWriteTimeUtc(disk);
            var length = new FileInfo(disk).Length;
            void CheckStation() => Local.Require(File.GetLastWriteTimeUtc(disk) == stamp &&
                new FileInfo(disk).Length == length, Changed);

            // Validate both files even when their settings appear unchanged. Downgrading
            // to 1.0 or 1.1 restores the stock baExt from the approved, read-only base.
            var builder = ReadSlice(dir, disk, basis, readback, Builder);
            var loader = ReadSlice(dir, disk, basis, readback, Loader);
            bool editBuilder = BuilderNeedsUpdate(profile, builder, enabled, minutes);
            var loadDigest = Loader.Digest(loader);
            Local.Require(loadDigest == LoadOriginal || FinRelease.KnowsLoader(profile, loadDigest), UnexpectedLoad);
            bool editLoader = loadDigest != (release?.LoaderHash ?? LoadOriginal);
            CheckStation();
            if (!editBuilder && !editLoader) return;

            if (editBuilder) {
                var data = enabled
                    ? Configure(Replacement(basis, Builder, FileName, release?.BuilderHash ?? ModuleDigest, Unavailable),
                        minutes, release)
                    : Replacement(basis, Builder, null, Original, Unexpected);
                data.CopyTo(builder, 0);
            }
            if (editLoader) {
                var data = release != null
                    ? Replacement(basis, Loader, LoadFileName, release.LoaderHash, UnexpectedLoad)
                    : Replacement(basis, Loader, null, LoadOriginal, UnexpectedLoad);
                data.CopyTo(loader, 0);
            }

            // One stopped-disk transaction for cache changes and pack upgrades.
            // Read back both extents, including padding, before replacing the disk.
            File.Copy(disk, candidate);
            if (editBuilder) WriteSlice(dir, candidate, basis, module, Builder, builder);
            if (editLoader) WriteSlice(dir, candidate, basis, module, Loader, loader);
            Run(dir, "qemu-img", "check", "-q", "json:" + JsonSerializer.Serialize(Disk(candidate, basis)));
            Local.Require(ReadSlice(dir, candidate, basis, readback, Builder).AsSpan().SequenceEqual(builder), Unexpected);
            Local.Require(ReadSlice(dir, candidate, basis, readback, Loader).AsSpan().SequenceEqual(loader), UnexpectedLoad);
            CheckStation();
            File.Move(candidate, disk, overwrite: true);
        } finally {
            File.Delete(readback);
            File.Delete(module);
            File.Delete(candidate);
        }
    }
}
