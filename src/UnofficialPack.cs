using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AbtSim;

internal sealed record ExtraProfile(string Model, string BaseDisk, string Kernel, string Eeprom,
    string BaseHash, string KernelHash)
{
    internal string Clock => Path.Combine(Path.GetDirectoryName(BaseDisk)!, UnofficialPack.ClockName);
    internal bool HasFinModule { get; init; }
}

// Profilo definito nel Manager. Il file non può fornire argomenti, percorsi
// dell'host, eseguibili QEMU o dati di fabbrica di un dispositivo fisico.
internal static partial class UnofficialPack
{
    internal const string Model = "PXG3.W100-2";
    const string Profile = "pxg3-arm64-v2";
    internal const string ClockName = "rtc.raw";
    const string ClockDigest = "8E88BE6EBEC8B70A7935A3552B8C33412C28B5CA0D1431741335011C6F7238AE";
    const string Index = "manifest.json", Disk = "base.raw", Image = "Image", Blank = "empty.raw";
    const string KernelDigest = "589CCCDE6C24A152A8E845B13CEBDAB156B508E53B881263716C1E011EFD2965";
    // L'interfaccia VirtIO del profilo PXG3 è la porta lan0 del bridge sys1.
    // Base di prova senza identità individuale, con il segnaposto PXGSERIAL0.
    const string RootDigest = "2631A793C5DBA7325D1D476ABDFB3D77D3E6304553A3DBB54C136AFCECC3424A";
    const int MiB = 1024 * 1024, KernelLength = 21680136, ClockLength = 2 * MiB;
    const long DiskLength = 2048L * MiB;
    const string Invalid = "Unofficial Pack non valido, incompleto o incompatibile con questa versione.";
    static readonly string[] PackageFiles = [Index, Image, ClockName, Disk];
    static readonly string[] PrivateFiles = [.. PackageFiles, Blank];
    // Il pack 1.1 estende il formato del 1.0. Base, kernel e identità dei dischi
    // restano invariati. Il modulo opzionale ha dimensione e impronta prefissate.
    static readonly string[] FinPackageFiles = [Index, FinCatalog.FileName, Image, ClockName, Disk];
    static readonly string[] FinPrivateFiles = [.. FinPackageFiles, Blank];
    static readonly object Gate = new();
    static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 2,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    sealed record Manifest(string Kind, int Version, string Model, string Profile, string BaseHash, string KernelHash);
    sealed record Snapshot(ExtraProfile Value, long[] Times);
    static Snapshot? cache;
    internal static string Root => Path.Combine(Local.Root, "Runtime", "UnofficialPack");
    internal static bool IsCustom(string model) => StringComparer.OrdinalIgnoreCase.Equals(model, Model);
    internal static bool Installed => Directory.Exists(Root);

    internal static string[] Models()
    {
        if (!Installed) return [];
        try { Get(Model); return [Model]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperatorError) { return []; }
    }

    static void Check(bool valid) => Local.Require(valid, Invalid);

    static void Folder(string path)
    {
        for (DirectoryInfo? dir = new(path); dir != null; dir = dir.Parent)
            Check(dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) == 0);
    }

    static void Regular(string path) =>
        Check((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0);

    static string ArchivePath(string path)
    {
        Check(Path.IsPathFullyQualified(path));
        var full = Path.GetFullPath(path);
#if !ABT_LINUX
        Check(!full.StartsWith(@"\\?\") && !full.StartsWith(@"\\.\") && !full.AsSpan(2).Contains(':'));
        Local.Require(Path.GetExtension(full).Equals(".abtruntime", StringComparison.OrdinalIgnoreCase),
            "Scegli un file .abtruntime.");
        Check(!full.StartsWith(Path.TrimEndingDirectorySeparator(Local.Siemens) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase));
#endif
        Folder(Path.GetDirectoryName(full)!);
        Check(!full.StartsWith(Path.GetDirectoryName(Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        return full;
    }

    static Manifest ReadIndex(Stream source, long length)
    {
        Check(length is > 0 and <= 4096);
        var bytes = new byte[(int)length];
        source.ReadExactly(bytes);
        Check(source.ReadByte() == -1);
        try {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 2 });
            Check(doc.RootElement.ValueKind == JsonValueKind.Object);
            var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToArray();
            Check(keys.Length == 6 && keys.Distinct(StringComparer.Ordinal).Count() == 6);
            var m = doc.RootElement.Deserialize<Manifest>(Json) ?? throw new OperatorError(Invalid);
            Check(m is { Kind: "unofficial", Version: 1, Model: Model, Profile: Profile } &&
                m.BaseHash is { Length: 64 } && m.BaseHash.All(Uri.IsHexDigit) &&
                StringComparer.OrdinalIgnoreCase.Equals(m.KernelHash, KernelDigest));
            return m with { BaseHash = m.BaseHash.ToUpperInvariant(), KernelHash = KernelDigest };
        } catch (JsonException) { throw new OperatorError(Invalid); }
    }

    static long[] Stamp(string dir) => Stamp(dir, out _);

    static long[] Stamp(string dir, out bool withFin)
    {
        Folder(dir);
        var names = Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName)
            .ToHashSet(StringComparer.Ordinal);
        withFin = names.Contains(FinCatalog.FileName);
        var files = withFin ? FinPrivateFiles : PrivateFiles;
        Check(names.SetEquals(files));
        return files.Select(name => {
            var file = new FileInfo(Path.Combine(dir, name));
            Regular(file.FullName);
            Check(name switch {
                Disk => file.Length == DiskLength, Image => file.Length == KernelLength,
                ClockName => file.Length == ClockLength,
                FinCatalog.FileName => file.Length == FinCatalog.ModuleLength,
                Blank => file.Length == MiB, _ => file.Length is > 0 and <= 4096
            });
            return file.LastWriteTimeUtc.Ticks;
        }).ToArray();
    }

    static Snapshot Inspect(string dir, bool verify)
    {
        var times = Stamp(dir, out bool withFin);
        using var index = File.OpenRead(Path.Combine(dir, Index));
        var m = ReadIndex(index, index.Length);
        var p = new ExtraProfile(Model, Path.Combine(dir, Disk), Path.Combine(dir, Image),
            Path.Combine(dir, Blank), m.BaseHash, m.KernelHash) { HasFinModule = withFin };
        Check(File.ReadAllBytes(p.Eeprom).AsSpan().IndexOfAnyExcept((byte)0) < 0);
        if (verify) {
            if (withFin) {
                using var module = File.OpenRead(Path.Combine(dir, FinCatalog.FileName));
                Transfer(module, Stream.Null, FinCatalog.ModuleLength, FinCatalog.ModuleDigest);
            }
            using var disk = File.OpenRead(p.BaseDisk);
            using var kernel = File.OpenRead(p.Kernel);
            using var clock = File.OpenRead(p.Clock);
            Transfer(clock, Stream.Null, ClockLength, ClockDigest);
            Transfer(disk, Stream.Null, DiskLength, m.BaseHash);
            Transfer(kernel, Stream.Null, KernelLength, m.KernelHash);
        }
        Check(times.SequenceEqual(Stamp(dir)));
        return new(p, times);
    }

    internal static ExtraProfile Get(string model)
    {
        Check(model == Model);
        lock (Gate) {
            string dir = Root;
            Local.Require(Directory.Exists(dir), "Importa l’Unofficial Pack per questo dispositivo.");
            if (cache == null || cache.Value.BaseDisk != Path.Combine(dir, Disk) ||
                !cache.Times.SequenceEqual(Stamp(dir))) cache = Inspect(dir, verify: true);
            return cache.Value;
        }
    }

    internal static ExtraProfile Verify(string model)
    {
        Check(model == Model);
        var dir = Root;
        var snapshot = Inspect(dir, verify: true);
        lock (Gate) {
            Check(dir == Root && snapshot.Times.SequenceEqual(Stamp(dir)));
            cache = snapshot;
            return snapshot.Value;
        }
    }

    // Leggiamo solo le voci con nomi e dimensioni prefissati. Limitare la
    // directory centrale prima di farla allocare a ZipArchive.
    static int CheckContainer(FileStream file, int? count = null)
    {
        Check(file.Length >= 22);
        Span<byte> end = stackalloc byte[22];
        file.Position = file.Length - end.Length;
        file.ReadExactly(end);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        int entries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        Check(BinaryPrimitives.ReadUInt32LittleEndian(end) == 0x06054b50 &&
            BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) == 0 &&
            BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) == entries &&
            (entries == PackageFiles.Length || entries == FinPackageFiles.Length || entries == 2) &&
            (count == null || entries == count) &&
            file.Length <= DiskLength + KernelLength + ClockLength + 2 * MiB +
                (entries == FinPackageFiles.Length ? FinCatalog.ModuleLength : 0) &&
            size <= 4096 && offset + size == file.Length - end.Length &&
            BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) == 0);
        file.Position = 0;
        return entries;
    }

    static (long Length, string Digest) Payload(string name, Manifest m) => name switch {
        Image => (KernelLength, m.KernelHash),
        ClockName => (ClockLength, ClockDigest),
        FinCatalog.FileName => (FinCatalog.ModuleLength, FinCatalog.ModuleDigest),
        Disk => (DiskLength, m.BaseHash),
        _ => throw new OperatorError(Invalid)
    };

    static string[] PxgFiles(int count)
    {
        Check(count == PackageFiles.Length || count == FinPackageFiles.Length);
        return count == FinPackageFiles.Length ? FinPackageFiles : PackageFiles;
    }

    static void CheckPxgEntries(ZipArchive zip, string[] files)
    {
        var expected = new HashSet<string>(files, StringComparer.Ordinal);
        Check(zip.Entries.Count == expected.Count);
        foreach (var e in zip.Entries) {
            int kind = (e.ExternalAttributes >> 28) & 15;
            Check((kind is 0 or 8) &&
                (e.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                expected.Remove(e.FullName));
            if (e.FullName == FinCatalog.FileName) Check(e.Length == FinCatalog.ModuleLength);
        }
    }

    static void Extract(FileStream input, string dir, string[] files)
    {
        CheckContainer(input, files.Length);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        CheckPxgEntries(zip, files);
        var index = zip.GetEntry(Index)!;
        Manifest m;
        using (var stream = index.Open()) m = ReadIndex(stream, index.Length);
        foreach (var name in files.Skip(1)) {
            var e = zip.GetEntry(name)!;
            var (length, digest) = Payload(name, m);
            Check(e.Length == length);
            using var source = e.Open();
            using var output = File.Open(Path.Combine(dir, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Transfer(source, output, length, digest);
            output.Flush(true);
        }
        using (var blank = File.Open(Path.Combine(dir, Blank), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            blank.Write(new byte[MiB]);
        using var file = File.Open(Path.Combine(dir, Index), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(file, m, Json);
    }

    // Verifica anche il contenuto, non soltanto l'impronta dichiarata dal
    // mittente. I GUID GPT sono diversi a ogni preparazione della base.
    static void CheckGpt(ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> suffix)
    {
        const int tableBytes = 128 * 128;
        const long last = DiskLength / 512 - 1;
        static ulong U64(ReadOnlySpan<byte> field) => BinaryPrimitives.ReadUInt64LittleEndian(field);
        static uint U32(ReadOnlySpan<byte> field) => BinaryPrimitives.ReadUInt32LittleEndian(field);
        static uint Crc(ReadOnlySpan<byte> data)
        {
            uint crc = uint.MaxValue;
            foreach (byte value in data) {
                crc ^= value;
                for (int n = 0; n < 8; n++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            return ~crc;
        }

        Check(prefix[450] == 0xee && prefix[510] == 0x55 && prefix[511] == 0xaa &&
            prefix[..446].IndexOfAnyExcept((byte)0) < 0 && prefix[462..510].IndexOfAnyExcept((byte)0) < 0);
        var table = prefix.Slice(1024, tableBytes);
        Check(table.SequenceEqual(suffix.Slice(suffix.Length - 512 - tableBytes, tableBytes)) &&
            table[..16].SequenceEqual(Convert.FromHexString("AF3DC60F838472478E793D69D8477DE4")) &&
            table[..16].SequenceEqual(table[128..144]) &&
            U64(table[32..]) == 2048 && U64(table[40..]) == 1640447 &&
            U64(table[160..]) == 1640448 && U64(table[168..]) == last - 2048 &&
            Encoding.Unicode.GetString(table.Slice(56, 12)) == "rootfs" &&
            Encoding.Unicode.GetString(table.Slice(184, 12)) == "config" &&
            table[256..].IndexOfAnyExcept((byte)0) < 0 &&
            prefix[(1024 + tableBytes)..].IndexOfAnyExcept((byte)0) < 0 &&
            suffix[..(suffix.Length - 512 - tableBytes)].IndexOfAnyExcept((byte)0) < 0);
        uint tableCrc = Crc(table);
        for (int i = 0; i < 2; i++) {
            var header = i == 0 ? prefix[512..1024] : suffix[^512..];
            var copy = header[..92].ToArray();
            Array.Clear(copy, 16, 4);
            Check(header[..8].SequenceEqual("EFI PART"u8) &&
                U32(header[8..]) == 0x10000 && U32(header[12..]) == 92 &&
                U32(header[16..]) == Crc(copy) &&
                U64(header[24..]) == (i == 0 ? 1UL : (ulong)last) &&
                U64(header[32..]) == (i == 0 ? (ulong)last : 1UL) &&
                U64(header[40..]) == 34 && U64(header[48..]) == last - 33 &&
                header[56..72].SequenceEqual(prefix.Slice(512 + 56, 16)) &&
                U64(header[72..]) == (i == 0 ? 2UL : (ulong)last - 32) &&
                U32(header[80..]) == 128 && U32(header[84..]) == 128 &&
                U32(header[88..]) == tableCrc && header[92..].IndexOfAnyExcept((byte)0) < 0);
        }
    }

    static void Transfer(Stream source, Stream output, long size, string expected)
    {
        using var full = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var root = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var block = new byte[MiB];
        byte[] prefix = [];
        for (long pos = 0; pos < size; pos += block.Length) {
            var part = block.AsSpan(0, (int)Math.Min(block.Length, size - pos));
            source.ReadExactly(part);
            if (size == DiskLength) {
                if (pos == 0) prefix = part.ToArray();
                else if (pos < 801L * MiB) root.AppendData(part);
                else if (pos == DiskLength - MiB) CheckGpt(prefix, part);
                else Check(part.IndexOfAnyExcept((byte)0) < 0);
            }
            full.AppendData(part);
            output.Write(part);
        }
        Check(source.ReadByte() == -1 && Convert.ToHexString(full.GetHashAndReset()) == expected);
        if (size == DiskLength) Check(Convert.ToHexString(root.GetHashAndReset()) == RootDigest);
    }

    // Il cambio di nome è l'unico passo che pubblica il nuovo profilo.
    // Nessuna cancellazione ricorsiva, neppure per le cartelle temporanee.
    static void Discard(string dir)
    {
        Folder(dir);
        foreach (var name in FinPrivateFiles) {
            string path = Path.Combine(dir, name);
            if (File.Exists(path)) { Regular(path); File.Delete(path); }
        }
        Directory.Delete(dir);
    }

    static void Install(string dest, Action<string> write, bool withFin, bool replace = false)
    {
        Local.Require(replace || !Path.Exists(dest), "Unofficial Pack già presente.");
        var parent = Path.GetDirectoryName(dest)!;
        Directory.CreateDirectory(parent);
        Folder(parent);
        Local.Require(new DriveInfo(parent).AvailableFreeSpace >= DiskLength + KernelLength + ClockLength + 2 * MiB +
            (withFin ? FinCatalog.ModuleLength : 0),
            "Spazio insufficiente per installare l’Unofficial Pack nella cartella dati dell’Helper.");
        var stage = Path.Combine(parent, ".unofficial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try {
            Folder(stage);
            write(stage);
            Check(Inspect(stage, verify: false).Value.HasFinModule == withFin);
            lock (Gate) {
                Publish(stage, dest, replace, FinPrivateFiles);
                cache = null;
            }
        } finally {
            if (Directory.Exists(stage)) Discard(stage);
        }
    }

    static void ImportPxg(string path)
    {
        var archive = ArchivePath(path);
        Regular(archive);
        try {
            using var stream = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
            var files = PxgFiles(CheckContainer(stream));
            Install(Root, stage => Extract(stream, stage, files), files.Length == FinPackageFiles.Length, replace: true);
        } catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
            throw new OperatorError(Invalid);
        }
    }

    static void ExportPxg(string path)
    {
        var destination = ArchivePath(path);
        Local.Require(!Path.Exists(destination), "Il file esiste già. Scegli un altro nome.");
        var p = Get(Model);
        var m = new Manifest("unofficial", 1, Model, Profile, p.BaseHash, p.KernelHash);
        string tmp = Path.Combine(Path.GetDirectoryName(destination)!, Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try {
            using (var output = File.Open(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                created = true;
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true)) {
                    using (var index = zip.CreateEntry(Index).Open()) JsonSerializer.Serialize(index, m, Json);
                    var files = p.HasFinModule ? FinPackageFiles : PackageFiles;
                    foreach (var name in files.Skip(1)) {
                        var (length, digest) = Payload(name, m);
                        using var data = File.OpenRead(Path.Combine(Path.GetDirectoryName(p.BaseDisk)!, name));
                        using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                        Transfer(data, entry, length, digest);
                    }
                }
                output.Flush(true);
            }
            Check(Get(Model) == p);
            File.Move(tmp, destination);
            created = false;
        } finally {
            if (created) File.Delete(tmp);
        }
    }

    static void RemovePxg()
    {
        lock (Gate) {
            string dir = Root;
            Local.Require(Directory.Exists(dir), "Unofficial Pack assente.");
            Folder(dir);
            foreach (var file in Directory.EnumerateFileSystemEntries(dir)) {
                Check(FinPrivateFiles.Contains(Path.GetFileName(file), StringComparer.Ordinal));
                Regular(file);
            }
            string removed = dir + ".removed-" + Guid.NewGuid().ToString("N");
            Directory.Move(dir, removed);
            cache = null;
            Discard(removed);
        }
    }

    internal static void CopyDeployment(string source, string destination)
    {
        var original = Inspect(source, verify: false);
        Install(destination, dir => {
            var files = original.Value.HasFinModule ? FinPrivateFiles : PrivateFiles;
            foreach (var name in files) File.Copy(Path.Combine(source, name), Path.Combine(dir, name));
            var copy = Inspect(dir, verify: true);
            Check(copy.Value.BaseHash == original.Value.BaseHash && original.Times.SequenceEqual(Stamp(source)));
        }, original.Value.HasFinModule);
    }

    internal static bool SameDeployment(string source, string destination)
    {
        var left = Inspect(source, verify: true).Value;
        var right = Inspect(destination, verify: true).Value;
        return left.BaseHash == right.BaseHash && left.HasFinModule == right.HasFinModule;
    }
}
