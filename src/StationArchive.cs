using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

// Tutti i percorsi sono selezionati sul desktop o generati dal Manager.
// Né il browser né il contenuto dell'archivio indicano dove scrivere un disco.
internal interface IArchiveDialogs
{
    string? Choose(bool export, string code);
    bool Confirm(string project, string code, DateTimeOffset saved, bool replace);
}

internal static class StationArchive
{
    const int Version = 1;
    const int BufferSize = 128 * 1024;
    const int MaxManifest = 16 * 1024;
    const string Invalid = "Archivio AS danneggiato o in un formato non supportato.";
    sealed record Manifest(int Version, DateTimeOffset Saved, string Project, string Code,
        string StationKey, string Model, string Mac, string FirmwareId, long Bytes);

    static void CheckName(string file) =>
        Local.Require(Path.GetExtension(file).Equals(".abtsim", StringComparison.OrdinalIgnoreCase),
            "Scegli un file con estensione .abtsim.");

    // Il digest copre i byte esatti del manifesto e del disco non compresso.
    // Verifica l'integrità, non autentica la provenienza di un archivio.
    static byte[] CopyDisk(Stream source, Stream destination, byte[] metadata, long bytes, byte[]? prefix = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(metadata);
        // Il primo cluster può avere un riferimento di base normalizzato per il
        // trasferimento fra sistemi. Il disco originale non viene mai modificato.
        if (prefix != null) {
            Local.Require(prefix.Length <= bytes, Invalid);
            hash.AppendData(prefix);
            destination.Write(prefix);
            source.Position = prefix.Length;
            bytes -= prefix.Length;
        }
        var buffer = new byte[BufferSize];
        while (bytes > 0) {
            var n = source.Read(buffer, 0, (int)Math.Min(bytes, buffer.Length));
            Local.Require(n > 0, Invalid);
            hash.AppendData(buffer, 0, n);
            destination.Write(buffer, 0, n);
            bytes -= n;
        }
        Local.Require(source.ReadByte() == -1, Invalid);
        return hash.GetHashAndReset();
    }

    static void Put(ZipArchive zip, string name, byte[] bytes)
    {
        using var output = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        output.Write(bytes);
    }

    static byte[] ReadSmall(ZipArchive zip, string name, int maximum)
    {
        var entry = zip.GetEntry(name) ?? throw new OperatorError(Invalid);
        Local.Require(entry.Length > 0 && entry.Length <= maximum, Invalid);
        var bytes = new byte[(int)entry.Length];
        using var input = entry.Open();
        input.ReadExactly(bytes);
        Local.Require(input.ReadByte() == -1, Invalid);
        return bytes;
    }

#if !ABT_LINUX
    internal static void Save(string file, string project, string code, string id, Slot slot)
    {
        CheckName(file);
        Local.Require(slot.Active == null && slot.Generation != null && slot.FirmwareId != null,
            "Disco della AS non disponibile per l’esportazione.");
        var path = Firmware.Layer(id, slot.Generation!, slot.DiskRoot);
        Local.Require((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0,
            "Il disco deve essere un file locale della AS.");
        using var disk = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = ModelCatalog.PrivateSize(disk);
        SaveLayer(file, project, code, id, slot.Model, slot.FirmwareId!, disk, size);
    }
#endif

    internal static void SaveLayer(string file, string project, string code, string id, string model,
        string firmwareId, Stream disk, long size, byte[]? prefix = null, bool overwrite = true)
    {
        Local.Require(size > 0 && disk.Length <= MaxLayer(size), "Disco differenziale non valido.");
        disk.Position = 0;
        var manifest = new Manifest(Version, DateTimeOffset.UtcNow, project, code, id, model,
            SimulationProject.VmMac(id), firmwareId, disk.Length);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(manifest, Local.Json);
        Local.Require(metadata.Length <= MaxManifest, "Descrizione della AS troppo lunga.");
        var temp = Path.Combine(Path.GetDirectoryName(file)!, Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                created = true;
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen:true)) {
                    Put(zip, "manifest.json", metadata);
                    byte[] digest;
                    using (var data = zip.CreateEntry("disk.qcow2", CompressionLevel.Fastest).Open())
                        digest = CopyDisk(disk, data, metadata, disk.Length, prefix);
                    Put(zip, "sha256.txt", Encoding.ASCII.GetBytes(Convert.ToHexString(digest)));
                }
                output.Flush(true);
            }
            File.Move(temp, file, overwrite);
            created = false;
        } finally {
            if (created) File.Delete(temp);
        }
    }

    // Limite sul contenuto espanso, compreso lo spazio per le tabelle QCOW2.
    static long MaxLayer(long virtualSize) => virtualSize * 2 + 64L * 1024 * 1024;

    static Manifest ReadManifest(ZipArchive zip,out byte[] metadata)
    {
        Local.Require(zip.Entries.Count == 3, Invalid);
        metadata = ReadSmall(zip, "manifest.json", MaxManifest);
        var manifest = JsonSerializer.Deserialize<Manifest>(metadata, Local.Json)
            ?? throw new OperatorError(Invalid);
        Local.Require(manifest.Version == Version && manifest.Saved != default, Invalid);
        return manifest;
    }

    // Solo per uno slot vuoto. L'alias deve derivare dall'archivio ABT
    // originale aperto su Windows e dal medesimo nodo, mai dal solo nome.
    // RestoreLayer verifica nuovamente tutti i campi e il digest del disco.
    internal static string ImportKey(string file,SimulationProject project,Station station,string id,long size)
    {
        if(project.LegacyArchiveId==null || id!=project.StationKey(station))return id;
        try {
            using var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read);
            Local.Require(input.Length<=MaxLayer(size)+4*1024*1024,Invalid);
            using var zip=new ZipArchive(input,ZipArchiveMode.Read);
            var manifest=ReadManifest(zip,out _);
            string previous=Local.Hash(project.LegacyArchiveId+"/"+station.Id);
            if(manifest.StationKey==previous && manifest.Mac==SimulationProject.VmMac(previous) &&
                manifest.Code==station.Code && manifest.Model==station.Model.ToUpperInvariant())return previous;
            return id;
        }
        catch(Exception e) when(e is InvalidDataException or EndOfStreamException or JsonException){
            throw new OperatorError(Invalid);
        }
    }

#if !ABT_LINUX
    internal static DateTimeOffset Restore(string file, string id, string generation, string model, string? diskRoot = null)
    {
        CheckName(file);
        return RestoreLayer(file, id, model, Firmware.Layer(id, generation, diskRoot),
            Firmware.VirtualSize(), Firmware.Fingerprint(model), ModelCatalog.PrivateSize);
    }
#endif

    // Il chiamante usa un file nuovo, eliminato anche in caso di annullamento.
    internal static DateTimeOffset RestoreLayer(string file, string id, string model, string path,
        long expectedSize, string firmwareId, Func<Stream,long> validate)
    {
        try {
            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            Local.Require(input.Length <= MaxLayer(expectedSize) + 4 * 1024 * 1024, Invalid);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var manifest = ReadManifest(zip,out var metadata);
            Local.Require(manifest.StationKey == id && manifest.Mac == SimulationProject.VmMac(id),
                "L’archivio appartiene a un altro progetto o a un’altra AS.");
            Local.Require(manifest.Model == model, "Il modello della AS non corrisponde all’archivio.");
            Local.Require(manifest.FirmwareId == firmwareId,
                "L’archivio richiede una base o un kernel Siemens diverso da quello installato.");
            var disk = zip.GetEntry("disk.qcow2") ?? throw new OperatorError(Invalid);
            Local.Require(disk.Length == manifest.Bytes && disk.Length >= 104 &&
                disk.Length <= MaxLayer(expectedSize), Invalid);
            var digest = ReadSmall(zip, "sha256.txt", 64);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var data = disk.Open();
            var actual = CopyDisk(data, target, metadata, disk.Length);
            Local.Require(Encoding.ASCII.GetString(digest) == Convert.ToHexString(actual),
                "Verifica SHA-256 fallita. Archivio AS danneggiato.");
            target.Position = 0;
            Local.Require(validate(target) == expectedSize,
                "Il disco nell’archivio non è un differenziale compatibile.");
            target.Flush(true);
            return manifest.Saved;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException) {
            throw new OperatorError(Invalid);
        }
    }
}
