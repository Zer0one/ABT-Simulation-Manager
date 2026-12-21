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
    static byte[] CopyDisk(Stream source, Stream destination, byte[] metadata, long bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(metadata);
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
        Local.Require(size > 0 && disk.Length <= MaxLayer(size), "Disco differenziale non valido.");
        disk.Position = 0;
        var manifest = new Manifest(Version, DateTimeOffset.UtcNow, project, code, id, slot.Model,
            Firmware.Mac(id), slot.FirmwareId!, disk.Length);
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
                        digest = CopyDisk(disk, data, metadata, disk.Length);
                    Put(zip, "sha256.txt", Encoding.ASCII.GetBytes(Convert.ToHexString(digest)));
                }
                output.Flush(true);
            }
            File.Move(temp, file, overwrite:true);
            created = false;
        } finally {
            if (created) File.Delete(temp);
        }
    }

    // Limite sul contenuto espanso, compreso lo spazio per le tabelle QCOW2.
    static long MaxLayer(long virtualSize) => virtualSize * 2 + 64L * 1024 * 1024;

    // Il chiamante usa una nuova generazione casuale, eliminata anche in caso di annullamento.
    internal static DateTimeOffset Restore(string file, string id, string generation, string model, string? diskRoot = null)
    {
        CheckName(file);
        try {
            long expectedSize = Firmware.VirtualSize();
            using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            Local.Require(input.Length <= MaxLayer(expectedSize) + 4 * 1024 * 1024, Invalid);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            Local.Require(zip.Entries.Count == 3, Invalid);
            var metadata = ReadSmall(zip, "manifest.json", MaxManifest);
            var manifest = JsonSerializer.Deserialize<Manifest>(metadata, Local.Json)
                ?? throw new OperatorError(Invalid);
            Local.Require(manifest.Version == Version && manifest.Saved != default, Invalid);
            Local.Require(manifest.StationKey == id && manifest.Mac == Firmware.Mac(id),
                "L’archivio appartiene a un altro progetto o a un’altra AS.");
            Local.Require(manifest.Model == model, "Il modello della AS non corrisponde all’archivio.");
            Local.Require(manifest.FirmwareId == Firmware.Fingerprint(model),
                "L’archivio richiede una base o un kernel Siemens diverso da quello installato.");
            var disk = zip.GetEntry("disk.qcow2") ?? throw new OperatorError(Invalid);
            Local.Require(disk.Length == manifest.Bytes && disk.Length >= 104 &&
                disk.Length <= MaxLayer(expectedSize), Invalid);
            var digest = ReadSmall(zip, "sha256.txt", 64);
            var path = Firmware.Layer(id, generation, diskRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var target = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var data = disk.Open();
            var actual = CopyDisk(data, target, metadata, disk.Length);
            Local.Require(Encoding.ASCII.GetString(digest) == Convert.ToHexString(actual),
                "Verifica SHA-256 fallita. Archivio AS danneggiato.");
            target.Flush(true);
            target.Position = 0;
            Local.Require(ModelCatalog.PrivateSize(target) == expectedSize,
                "Il disco nell’archivio non è un differenziale compatibile.");
            return manifest.Saved;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException) {
            throw new OperatorError(Invalid);
        }
    }
}
