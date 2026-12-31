using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace AbtSim;

// PXG3 v1 keeps the original manifest and installation directory. The PXC
// extension only supplies a read-only layer for the matching official runtime.
internal static partial class UnofficialPack
{
    internal static string PxcProfile => PxcPack.Selected ? "pxc" : "siemens";

    internal static bool Affects(string family, string? model) => family switch {
        "PXG3" => string.Equals(model, Model, StringComparison.OrdinalIgnoreCase),
        "PXC" => PxcPack.Models.Contains(model, StringComparer.OrdinalIgnoreCase),
        _ => throw new OperatorError(Invalid)
    };

    internal sealed record PackInfo(string Family, string Version, string[] Models, bool Busy, bool Valid);
    internal static PackInfo[] Inventory(bool pxcBusy, bool pxgBusy)
    {
        List<PackInfo> result = [];
        if (Directory.Exists(PxcPack.Root))
            result.Add(new("PXC", "1.0", PxcPack.Models, pxcBusy, PxcPack.Valid()));
        if (Installed) {
            var profile = InstalledProfile();
            var version = profile == null ? "—" : profile.Signed?.Release ?? PxgFormat(profile).Version;
            result.Add(new("PXG3", version, [Model], pxgBusy, profile != null));
        }
        return result.ToArray();
    }

    // Only inspect a small, bounded manifest while deciding which family to
    // reserve. Import revalidates the family and the entire payload afterwards.
    internal static string Detect(string path)
    {
        var file = ArchivePath(path);
        Regular(file);
        try {
            using var input = File.OpenRead(file);
            int count = CheckContainer(input);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            if (count != 2) CheckPxgEntries(zip, PxgFormat(count).PackageFiles);
            var entry = zip.GetEntry(Index) ?? throw new OperatorError(Invalid);
            using var s = entry.Open();
            if (count == 2) {
                PxcPack.ValidateIndex(s, entry.Length);
                return "PXC";
            }
            ReadIndex(s, entry.Length, PxgFormat(count));
            return "PXG3";
        } catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or JsonException) {
            throw new OperatorError(Invalid);
        }
    }

    internal static void Import(string path, string family)
    {
        if (family == "PXG3") { ImportPxg(path); return; }
        Check(family == "PXC");
        string file = ArchivePath(path);
        Regular(file);
        try {
            using var input = File.OpenRead(file);
            CheckContainer(input, 2);
            PxcPack.Import(input);
        } catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or JsonException) {
            throw new OperatorError(Invalid);
        }
    }

    internal static void Export(string path, string family)
    {
        if (family == "PXG3") { ExportPxg(path); return; }
        Check(family == "PXC");
        PxcPack.Export(ArchivePath(path));
    }

    internal static void Remove(string family)
    {
        if (family == "PXG3") { RemovePxg(); return; }
        Check(family == "PXC");
        PxcPack.Remove();
    }

    internal static void SetProfile(string mode) => PxcPack.Select(mode);
    internal static void RequirePxcProfile() => PxcPack.RequireCompatible();
    internal static string? PxcLayer(string model, string baseHash, string kernelHash, string stationDisk, string? profile = null) =>
        Affects("PXC", model) && (profile == null ? PxcPack.Selected : profile == "pxc")
            ? PxcPack.VerifiedLayer(baseHash, kernelHash, stationDisk) : null;

    internal static void PackFolder(string path) => Folder(path);
    internal static void PackFile(string path) => Regular(path);

    static void CheckContents(string dir, string[] files)
    {
        Folder(dir);
        foreach (var path in Directory.EnumerateFileSystemEntries(dir)) {
            Check(files.Contains(Path.GetFileName(path), StringComparer.Ordinal));
            Regular(path);
        }
    }

    internal static void DeleteKnown(string dir, string[] files)
    {
        CheckContents(dir, files);
        foreach (string file in files) File.Delete(Path.Combine(dir, file));
        Directory.Delete(dir);
    }

    // Staging stays on the same volume. Never delete the previous installation
    // until the validated replacement is in place, or follow unknown entries.
    internal static void Publish(string stage, string dest, bool replace, string[] files)
    {
        if (!Directory.Exists(dest)) { Directory.Move(stage, dest); return; }
        Check(replace);
        CheckContents(dest, files);
        var previous = dest + ".old-" + Guid.NewGuid().ToString("N");
        Directory.Move(dest, previous);
        try { Directory.Move(stage, dest); }
        catch {
            Directory.Move(previous, dest);
            throw;
        }
        try { DeleteKnown(previous, files); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            throw new OperatorError("Pack aggiornato. La copia precedente è ancora nella cartella Runtime.");
        }
    }
}

internal static class PxcPack
{
    internal static readonly string[] Models = [
        "PXC4.E16", "PXC4.E16-2", "PXC4.E16S", "PXC4.E16S-2",
        "PXC5.E003", "PXC5.E24", "PXC5.E24-N",
        "PXC7.E400L", "PXC7.E400L-N", "PXC7.E400M", "PXC7.E400S"
    ];
    const string Index = "manifest.json", Layer = "profile.qcow2", Enabled = "pxc.enabled";
    const string BaseHash = "A411CE619CFBF33E14F51910A53D3DBD22E3E63D2622A125293926CE242A7CF4";
    const string KernelHash = "D172163A74ABC0C8AA8FF891A2129F53D8ADAF2784B85CEB2231E4F83326EFEB";
    const string LayerHash = "A2485E0C5748AEEF81D3E40EA860F91EF06FCFD08D50FCD60747E8CD07AB9D3E";
    const int LayerSize = 393216;
    const string Invalid = "Unofficial Pack PXC non valido o incompatibile.";
    static readonly string[] Files = [Index, Layer, Enabled];
    static readonly object Gate = new();
    internal static string Root => Path.Combine(Local.Root, "Runtime", "PxcPack");
    internal static bool Selected => File.Exists(Path.Combine(Root, Enabled));
    static void Require(bool ok) => Local.Require(ok, Invalid);

    // All supported files and models are defined by the build, never by
    // arbitrary guest paths or command lines supplied by an uploaded file.
    static readonly byte[] Manifest = JsonSerializer.SerializeToUtf8Bytes(new {
        kind = "unofficial", version = 2, family = "PXC", profile = "pxc-arm32-v1",
        release = "1.0", models = Models, baseHash = BaseHash, kernelHash = KernelHash,
        layerHash = LayerHash
    });

    internal static void ValidateIndex(Stream s, long size)
    {
        Require(size is > 0 and <= 4096);
        byte[] content = new byte[(int)size];
        s.ReadExactly(content);
        Require(s.ReadByte() == -1);
        using var doc = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 3 });
        using var expected = JsonDocument.Parse(Manifest);
        Require(doc.RootElement.ValueKind == JsonValueKind.Object);
        var names = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
        Require(names.Length == names.Distinct(StringComparer.Ordinal).Count() &&
            names.Length == expected.RootElement.EnumerateObject().Count());
        foreach (var e in expected.RootElement.EnumerateObject()) {
            Require(doc.RootElement.TryGetProperty(e.Name, out var item));
            if (e.Name == "models")
                Require(item.ValueKind == JsonValueKind.Array &&
                    item.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String) &&
                    item.EnumerateArray().Select(v => v.GetString()).SequenceEqual(Models));
            else Require(item.GetRawText() == e.Value.GetRawText());
        }
    }

    static byte[] ReadLayer(Stream s, long size)
    {
        Require(size == LayerSize);
        var bytes = new byte[LayerSize];
        s.ReadExactly(bytes);
        Require(s.ReadByte() == -1 && Convert.ToHexString(SHA256.HashData(bytes)) == LayerHash);
        return bytes;
    }

    static byte[] Inspect(string dir)
    {
        UnofficialPack.PackFolder(dir);
        foreach (var path in Directory.EnumerateFileSystemEntries(dir)) {
            Require(Files.Contains(Path.GetFileName(path), StringComparer.Ordinal));
            UnofficialPack.PackFile(path);
        }
        using var index = File.OpenRead(Path.Combine(dir, Index));
        ValidateIndex(index, index.Length);
        using var layer = File.OpenRead(Path.Combine(dir, Layer));
        return ReadLayer(layer, layer.Length);
    }

    internal static bool Valid()
    {
        try { lock (Gate) Inspect(Root); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperatorError or JsonException) { return false; }
    }

    static void Store(string path, byte[] bytes)
    {
        using var f = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        f.Write(bytes);
        f.Flush(true);
    }

    static void Install(string dest, byte[] layer, bool selected, bool replace)
    {
        string parent = Path.GetDirectoryName(dest)!;
        Directory.CreateDirectory(parent);
        UnofficialPack.PackFolder(parent);
        string stage = Path.Combine(parent, ".pxc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try {
            UnofficialPack.PackFolder(stage);
            Store(Path.Combine(stage, Index), Manifest);
            Store(Path.Combine(stage, Layer), layer);
            if (selected) Store(Path.Combine(stage, Enabled), []);
            Inspect(stage);
            UnofficialPack.Publish(stage, dest, replace, Files);
        } finally {
            if (Directory.Exists(stage)) UnofficialPack.DeleteKnown(stage, Files);
        }
    }

    internal static void Import(FileStream input)
    {
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        Require(zip.Entries.Count == 2 && input.Length < 1024 * 1024);
        foreach (var e in zip.Entries)
            Require((e.FullName is Index or Layer) && ((e.ExternalAttributes >> 28) & 15) is 0 or 8 &&
                (e.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
        var index = zip.GetEntry(Index) ?? throw new OperatorError(Invalid);
        using (var s = index.Open()) ValidateIndex(s, index.Length);
        var disk = zip.GetEntry(Layer) ?? throw new OperatorError(Invalid);
        using var file = disk.Open();
        var layer = ReadLayer(file, disk.Length);
        lock (Gate) Install(Root, layer, Selected, true);
    }

    internal static void Export(string path)
    {
        byte[] contents;
        lock (Gate) contents = Inspect(Root);
        WriteArchive(path, contents);
    }

    internal static void WriteArchive(string path, byte[] contents)
    {
        Require(contents.Length == LayerSize && Convert.ToHexString(SHA256.HashData(contents)) == LayerHash);
        Local.Require(!Path.Exists(path), "Il file esiste già. Scegli un altro nome.");
        string tmp = Path.Combine(Path.GetDirectoryName(path)!, Guid.NewGuid().ToString("N") + ".tmp");
        using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            try {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen:true)) {
                    using (var f = zip.CreateEntry(Index).Open()) f.Write(Manifest);
                    using (var f = zip.CreateEntry(Layer).Open()) f.Write(contents);
                }
                output.Flush(true);
            } catch { output.Dispose(); File.Delete(tmp); throw; }
        }
        try { File.Move(tmp, path); } finally { File.Delete(tmp); }
    }

    internal static void Remove()
    {
        lock (Gate) {
            Local.Require(Directory.Exists(Root), "Unofficial Pack PXC assente.");
            UnofficialPack.PackFolder(Root);
            foreach (var name in Directory.EnumerateFileSystemEntries(Root)) {
                Require(Files.Contains(Path.GetFileName(name), StringComparer.Ordinal));
                UnofficialPack.PackFile(name);
            }
            string trash = Root + ".removed-" + Guid.NewGuid().ToString("N");
            Directory.Move(Root, trash);
            UnofficialPack.DeleteKnown(trash, Files);
        }
    }

    internal static void Select(string mode)
    {
        lock (Gate) {
            Require(mode is "siemens" or "pxc");
            string marker = Path.Combine(Root, Enabled);
            if (mode == "siemens") {
                if (Selected) {
                    UnofficialPack.PackFolder(Root);
                    UnofficialPack.PackFile(marker);
                    File.Delete(marker);
                }
                return;
            }
            RequireCompatible();
            if (!Selected) Store(marker, []);
        }
    }

    internal static void RequireCompatible()
    {
        lock (Gate) {
            Local.Require(Valid(), "Importare prima un Unofficial Pack PXC valido.");
#if ABT_LINUX
            Compatible(RuntimeStore.BaseHash, RuntimeStore.KernelHash);
#else
            Local.Require(Firmware.Installed && Firmware.Current, "Verificare il simulatore Siemens installato.");
            Compatible(Firmware.BaseHash, Local.FileHash(Local.Kernel));
#endif
        }
    }

    static void Compatible(string basis, string kernel) => Local.Require(
        string.Equals(basis, BaseHash, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(kernel, KernelHash, StringComparison.OrdinalIgnoreCase),
        "Il profilo PXC richiede la base e il kernel Siemens compatibili. Selezionare Siemens o verificare il simulatore.");

    internal static void CopyDeployment(string source, string destination) =>
        Install(destination, Inspect(source), File.Exists(Path.Combine(source, Enabled)), false);

    internal static bool SameDeployment(string source, string destination) =>
        Inspect(source).AsSpan().SequenceEqual(Inspect(destination)) &&
        File.Exists(Path.Combine(source, Enabled)) == File.Exists(Path.Combine(destination, Enabled));

    // If a station already owns a block also supplied by the approved
    // profile, fail closed. Never alter, discard or rebase a station disk.
    static void CheckCoverage(byte[] profile, string stationDisk)
    {
        static long Pointer(ReadOnlySpan<byte> b) =>
            BinaryPrimitives.ReadInt64BigEndian(b) & 0x00fffffffffffe00L;
        const int cluster = 65536, perTable = cluster / 8;
        var station = new byte[cluster];
        using var disk = File.OpenRead(stationDisk);
        disk.ReadExactly(station);
        Require(BinaryPrimitives.ReadUInt32BigEndian(station) == 0x514649fb &&
            BinaryPrimitives.ReadInt32BigEndian(station.AsSpan(20)) == 16 &&
            station.AsSpan(24, 8).SequenceEqual(profile.AsSpan(24, 8)) &&
            BinaryPrimitives.ReadInt32BigEndian(station.AsSpan(36)) == 1);
        Span<byte> entry = stackalloc byte[8];
        disk.Position = Pointer(station.AsSpan(40));
        disk.ReadExactly(entry);
        long table = Pointer(entry);
        if (table == 0) return;
        disk.Position = table;
        disk.ReadExactly(station);
        int profileL1 = checked((int)Pointer(profile.AsSpan(40)));
        int profileL2 = checked((int)Pointer(profile.AsSpan(profileL1)));
        for (int i = 0; i < perTable; i++) {
            if (BinaryPrimitives.ReadUInt64BigEndian(profile.AsSpan(profileL2 + i * 8)) == 0) continue;
            Local.Require(BinaryPrimitives.ReadUInt64BigEndian(station.AsSpan(i * 8)) == 0,
                "Il disco AS contiene dati nell’area del profilo PXC. Usare il profilo Siemens. Disco conservato.");
        }
    }

    internal static string VerifiedLayer(string basis, string kernel, string stationDisk)
    {
        lock (Gate) {
            Compatible(basis, kernel);
            var contents = Inspect(Root);
            CheckCoverage(contents, stationDisk);
            return Path.Combine(Root, Layer);
        }
    }
}
