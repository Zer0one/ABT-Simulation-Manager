using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AbtSim;

// Condividiamo le regole del formato v1 con il Manager Windows. I binari di
// qemu/ passano per il controllo di integrità, ma non vengono scritti su disco.
internal static partial class RuntimePackage
{
    internal static string LinuxBase => Path.Combine(Destination, Base);
    internal static string LinuxKernel => Path.Combine(Destination, Kernel);
    internal static string[] LinuxFiles => [Index, Base, Kernel];
    internal const string LinuxVersionFile = "qemu-version.txt";
    internal const int VersionLimit = 64;

    // VERSION è un dato facoltativo del pacchetto v1. Accettare una sola
    // versione numerica, mai argomenti, percorsi o nomi di pacchetto.
    internal static string? ParseQemuVersion(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 5 or > VersionLimit) return null;
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        var match = Regex.Match(Encoding.ASCII.GetString(bytes),
            @"\A[ \t]*([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5})[ \t]*(?:\r?\n)?\z");
        return match.Success ? System.Version.Parse(match.Groups[1].Value).ToString(3) : null;
    }

    internal static void ExtractLinux(string archive, string staging)
    {
        CheckFolders(staging, local: false);
        CheckFile(archive);
        using var input = File.OpenRead(archive);
        Check(input.Length is >= 22 and <= MaxTotal + 16 * 1024 * 1024);
        CheckZip(input);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var manifest = Inspect(zip);
        var buffer = new byte[128 * 1024];
        byte[]? version = null;
        foreach (var item in manifest.Files)
        {
            using var source = zip.GetEntry(item.Name)!.Open();
            using Stream output = item.Name is Base or Kernel
                ? File.Open(Path.Combine(staging, item.Name), FileMode.CreateNew, FileAccess.Write, FileShare.None)
                : Names.Equals(item.Name, "qemu/VERSION") && item.Bytes is > 0 and <= VersionLimit
                ? new MemoryStream(version = new byte[(int)item.Bytes])
                : Stream.Null;
            Check(Names.Equals(Copy(source, output, item.Bytes, buffer), item.Sha256));
        }
        // Leggere gli stessi byte verificati, soltanto dopo tutte le impronte.
        if (version != null && ParseQemuVersion(version) is string number)
        {
            using var file = File.Open(Path.Combine(staging, LinuxVersionFile), FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            file.Write(Encoding.ASCII.GetBytes(number));
        }
        using var index = File.Open(Path.Combine(staging, Index), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        index.Write(Encode(manifest));
    }

    internal static (string[] Models, string BaseHash, string KernelHash) InspectLinux(string folder)
    {
        CheckFolders(folder, local: false);
        var manifest = InstalledIndex(folder);
        string Verify(string name)
        {
            var part = manifest.Files.Single(f => f.Name == name);
            var path = Path.Combine(folder, name);
            CheckFile(path);
            Check(new FileInfo(path).Length == part.Bytes);
            var hash = Local.FileHash(path);
            Check(Names.Equals(hash, part.Sha256));
            return hash;
        }
        var disk = Path.Combine(folder, Base);
        using (var stream = File.OpenRead(disk)) Check(ModelCatalog.ValidLinuxBase(stream));
        return (manifest.Models, Verify(Base), Verify(Kernel));
    }
}

internal static partial class ModelCatalog
{
    internal static bool ValidLinuxBase(Stream stream) => Header(stream, parent: true) > 0;
}

internal static class RuntimeStore
{
    internal static string Root => RuntimePackage.Destination;
    internal static string BaseDisk => RuntimePackage.LinuxBase;
    internal static string Kernel => RuntimePackage.LinuxKernel;
    internal static string BaseHash => Current()?.BaseHash ?? "";
    internal static string KernelHash => Current()?.KernelHash ?? "";
    internal static string[] Models() => Current()?.Models.ToArray() ?? [];

    // Il metadato è separato dai tre file obbligatori. Un'installazione
    // precedente o un valore illeggibile non invalidano il simulatore.
    internal static string? QemuVersion
    {
        get
        {
            lock (Gate)
            {
                if (Current() == null) return null;
                try
                {
                    var file = new FileInfo(Path.Combine(Root, RuntimePackage.LinuxVersionFile));
                    if (!file.Exists || file.LinkTarget != null || file.Length is < 5 or > RuntimePackage.VersionLimit)
                        return null;
                    using var input = file.OpenRead();
                    Span<byte> data = stackalloc byte[RuntimePackage.VersionLimit + 1];
                    int count = input.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                    return RuntimePackage.ParseQemuVersion(data[..count]);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            }
        }
    }

    static readonly object Gate = new();
    static readonly string[] Names = RuntimePackage.LinuxFiles;
    sealed record Snapshot(string[] Models, string BaseHash, string KernelHash, (long, long)[] Stamp);

    static Snapshot? cached;
    // Un solo calcolo delle impronte dopo ogni avvio o cambio dei file.
    static (long, long)[] Stamp(string dir) => Names.Select(name =>
    {
        var file = new FileInfo(Path.Combine(dir, name));
        Local.Require(file.Exists && file.LinkTarget == null, "Installazione del simulatore incompleta.");
        return (file.Length, file.LastWriteTimeUtc.Ticks);
    }).ToArray();

    static Snapshot Validate(string dir)
    {
        var stamp = Stamp(dir);
        var (models, disk, kernel) = RuntimePackage.InspectLinux(dir);
        Local.Require(stamp.SequenceEqual(Stamp(dir)), "I file del simulatore sono cambiati durante la verifica.");
        return new Snapshot(models, disk, kernel, stamp);
    }

    static Snapshot? Current()
    {
        lock (Gate)
        {
            try
            {
                if (!Directory.Exists(Root)) return cached = null;
                if (cached == null || !cached.Stamp.SequenceEqual(Stamp(Root))) cached = Validate(Root);
                return cached;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                or OperatorError or JsonException or InvalidOperationException)
            {
                return cached = null;
            }
        }
    }

    // renameat2 scambia le cartelle nello stesso filesystem in un'unica operazione.
    // In caso di errore il percorso attivo e i dischi esistenti rimangono invariati.
    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    static extern int Exchange(int oldDir, string oldPath, int newDir, string newPath, uint flags);

    internal static void Import(string path,bool registeredDisks=false,IReadOnlySet<string>? extraDisks=null)
    {
        Local.Require(Path.GetExtension(path).Equals(".abtruntime", StringComparison.OrdinalIgnoreCase),
            "Scegli un file .abtruntime.");
        lock (Gate)
        {
            string parent = Path.GetDirectoryName(Root)!;
            Directory.CreateDirectory(parent);
            Local.Require(new DirectoryInfo(parent).LinkTarget == null && new DirectoryInfo(Root).LinkTarget == null,
                "Cartella del simulatore non valida.");
            string staging = Path.Combine(parent, ".import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                RuntimePackage.ExtractLinux(path, staging);
                var next = Validate(staging);
                string disks = Path.Combine(Local.Root, "Disks");
                if (registeredDisks || Directory.Exists(disks) && Directory.EnumerateFiles(disks, "*.qcow2")
                    .Any(file=>extraDisks?.Contains(file)!=true))
                {
                    var current = Current();
                    Local.Require(current != null && current.BaseHash == next.BaseHash &&
                        current.KernelHash == next.KernelHash,
                        "Sono presenti dischi AS. Conservare la stessa immagine di base e lo stesso kernel.");
                }
                if (OperatingSystem.IsLinux())
                {
                    foreach (var name in Names)
                        File.SetUnixFileMode(Path.Combine(staging, name), UnixFileMode.UserRead);
                    string version = Path.Combine(staging, RuntimePackage.LinuxVersionFile);
                    if (File.Exists(version)) File.SetUnixFileMode(version, UnixFileMode.UserRead);
                }
                if (!Directory.Exists(Root)) Directory.Move(staging, Root);
                else
                {
                    Local.Require(Directory.EnumerateFileSystemEntries(Root).All(p =>
                        (Names.Contains(Path.GetFileName(p)) || Path.GetFileName(p) == RuntimePackage.LinuxVersionFile)
                        && File.Exists(p) && new FileInfo(p).LinkTarget == null),
                        "La cartella del simulatore contiene file inattesi. Nessun file sostituito.");
                    const int AT_FDCWD = -100;
                    const uint RENAME_EXCHANGE = 2;
                    Local.Require(OperatingSystem.IsLinux() && Exchange(AT_FDCWD, staging, AT_FDCWD, Root, RENAME_EXCHANGE) == 0,
                        "Impossibile sostituire il simulatore. L’installazione precedente è ancora disponibile.");
                }
                cached = next;
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException)
            {
                throw new OperatorError("Pacchetto del simulatore incompleto o danneggiato.");
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
        }
    }
}
