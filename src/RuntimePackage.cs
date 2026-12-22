using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace AbtSim;

// Un solo runtime privato per profilo. Il manifesto serve a rilevare file
// danneggiati nel pacchetto. La provenienza è valutata dall'operatore.
internal static partial class RuntimePackage
{
    const string Base = "virtualdevice-image.qcow2", Kernel = "zImage-virtualarm32.bin";
    const string Index = "manifest.json", Invalid = "Pacchetto runtime non valido, incompleto o danneggiato.";
    const int Version = 1, MaxFiles = 4096, MaxIndex = 2 * 1024 * 1024;
    const long MaxTotal = 2L * 1024 * 1024 * 1024;
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly string[] Required = [Base, Kernel, "qemu/qemu-img.exe", "qemu/qemu-system-arm.exe"];
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, MaxDepth = 6 };
    sealed record Part(string Name, long Bytes, string Sha256);
    sealed record Manifest(int Version, string[] Models, Part[] Files);

    internal static string Destination => Path.Combine(Local.Root, "Runtime", "VirtualDevice");

    static void Check(bool ok) => Local.Require(ok, Invalid);

    static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    static string ArchivePath(string path)
    {
        Check(Path.IsPathFullyQualified(path));
        var full = Path.GetFullPath(path);
        Check(!full.StartsWith(@"\\?\") && !full.StartsWith(@"\\.\") && !full.AsSpan(2).Contains(':'));
        Local.Require(Names.Equals(Path.GetExtension(full), ".abtruntime"), "Scegli un file .abtruntime.");
        // Solo il contenitore può attraversare una cartella condivisa VMware.
        CheckFolders(Path.GetDirectoryName(full)!, local:false);
        return full;
    }

    static void CheckFolders(string directory, bool local = true)
    {
        var info = new DirectoryInfo(directory);
        if (local) {
            var root = info.Root.FullName;
            Check(root.Length == 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' &&
                new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable);
        }
        for (DirectoryInfo? p = info; p != null; p = p.Parent)
            Check(p.Exists && (p.Attributes & FileAttributes.ReparsePoint) == 0);
    }

    static void CheckFile(string file)
    {
        Check((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0);
    }

    static bool Inside(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    static bool SafeComponent(string name)
    {
        if (name.Length is < 1 or > 100 || name[0] == '.' || name[^1] is '.' or ' ' ||
            !name.All(c => char.IsAsciiLetterOrDigit(c) || "._-+, ".Contains(c))) return false;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "AUX" or "PRN" or "NUL") &&
            !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsAsciiDigit(stem[3]));
    }

    // Nessun percorso generico sotto VirtualDevice. In qemu si conservano le
    // librerie, i dati distribuiti e le licenze, escludendo setup, configurazioni e dischi.
    static bool Allowed(string path)
    {
        if (path is Base or Kernel) return true;
        if (path.Length > 224 || !path.StartsWith("qemu/", StringComparison.Ordinal)) return false;
        var parts = path.Split('/');
        if (parts.Length > 12 || !parts.All(SafeComponent)) return false;
        string file = parts[^1].ToLowerInvariant();
        if (file is "version" or "readme.rst" or "loaders.cache" or "palcode-clipper" or "trace-events-all") return true;
        if (Regex.IsMatch(file, @"\A(?:copying|licen[cs]e|notice|copyright)(?:[._-][a-z0-9._-]+)?\z") &&
            Path.GetExtension(file) is "" or ".lib" or ".txt" or ".md" or ".rst") return true;
        if (parts.Length == 4 && parts[1] == "share" && parts[2] == "keymaps" &&
            Regex.IsMatch(file, @"\A[a-z0-9_-]{1,32}\z")) return true;
        return Path.GetExtension(file) switch {
            ".exe" => parts.Length == 2 && file.StartsWith("qemu-", StringComparison.Ordinal),
            ".dll" or ".bin" or ".mo" or ".png" or ".bmp" or ".svg" or ".rom" or ".lid" or ".ndrv" or ".fd" => true,
            _ => false
        };
    }

    static IEnumerable<string> RuntimeFiles(string directory, string relative = "qemu")
    {
        string here = Path.Combine(directory, relative);
        CheckFolders(here);
        foreach (var item in new DirectoryInfo(here).EnumerateFileSystemInfos()) {
            Check((item.Attributes & FileAttributes.ReparsePoint) == 0);
            string name = relative + "/" + item.Name;
            if (item is DirectoryInfo) {
                Check(SafeComponent(item.Name) && name.Length <= 224 && name.Count(c => c == '/') < 11);
                foreach (string child in RuntimeFiles(directory, name)) yield return child;
            } else if (Allowed(name)) yield return name;
        }
    }

    static void Validate(Manifest manifest)
    {
        Check(manifest.Version == Version && manifest.Models is { Length: > 0 and <= 256 } &&
            manifest.Files is { Length: >= 4 and <= MaxFiles });
        var models = new HashSet<string>(Names);
        foreach (string model in manifest.Models)
            Check(model is { Length: > 0 and <= 48 } && models.Add(model) &&
                Regex.IsMatch(model, @"\APXC[0-9]{1,3}\.[A-Z][0-9][A-Z0-9]*(?:[-.][A-Z0-9]+)*\z"));

        var names = new HashSet<string>(Names);
        long total = 0;
        foreach (var item in manifest.Files) {
            if (item == null || item.Name == null) throw new OperatorError(Invalid);
            Check(Allowed(item.Name) && names.Add(item.Name) && Digest(item.Sha256) &&
                item.Bytes >= 0 && item.Bytes <= MaxTotal - total);
            total += item.Bytes;
        }
        foreach (var name in Required)
            Check(manifest.Files.Any(f => f.Name == name && f.Bytes > 0));
        foreach (string name in names) {
            int slash = name.LastIndexOf('/');
            while (slash >= 0) {
                Check(!names.Contains(name[..slash]));
                slash = name.LastIndexOf('/', slash - 1);
            }
        }
    }

    static byte[] Encode(Manifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, Json);

    static Manifest ReadIndex(Stream source, long length)
    {
        Check(length is > 0 and <= MaxIndex);
        byte[] bytes = new byte[(int)length];
        source.ReadExactly(bytes);
        Check(source.ReadByte() == -1);
        var manifest = JsonSerializer.Deserialize<Manifest>(bytes, Json) ?? throw new OperatorError(Invalid);
        Validate(manifest);
        // Il formato v1 usa la rappresentazione canonica, senza proprietà duplicate o inattese.
        Check(bytes.AsSpan().SequenceEqual(Encode(manifest)));
        return manifest;
    }

    static string Copy(Stream source, Stream output, long bytes, byte[] buffer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (bytes > 0) {
            int n = source.Read(buffer, 0, (int)Math.Min(bytes, buffer.Length));
            Check(n > 0);
            hash.AppendData(buffer, 0, n);
            output.Write(buffer, 0, n);
            bytes -= n;
        }
        Check(source.ReadByte() == -1);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

#if !ABT_LINUX
    internal static void Export(string outputPath)
    {
        string output = ArchivePath(outputPath), source = Local.Siemens;
        CheckFolders(source);
        Local.Require(!Inside(output, source) && !Inside(output, Destination) &&
            !Inside(output, Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)),
            "Salva il pacchetto fuori dalla cartella del runtime e da ProgramData.");
        Local.Require(!File.Exists(output) && !Directory.Exists(output), "Il file esiste già. Scegli un altro nome.");
        string[] models = ModelCatalog.Discover(source, Local.BaseDisk);
        Local.Require(models.Length > 0, "Nessun modello disponibile per questa base Siemens.");
        var files = RuntimeFiles(source).Prepend(Kernel).Prepend(Base).Take(MaxFiles + 1).ToArray();
        Check(files.Length <= MaxFiles);
        Array.Sort(files, Names);

        string temporary = Path.Combine(Path.GetDirectoryName(output)!, Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                created = true;
                var buffer = new byte[128 * 1024];
                var parts = new List<Part>();
                long total = 0;
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen:true)) {
                    foreach (string name in files) {
                        var path = Path.Combine(source, name);
                        CheckFile(path);
                        using var data = File.OpenRead(path);
                        long size = data.Length;
                        Check(size <= MaxTotal - total);
                        total += size;
                        using var entry = zip.CreateEntry(name, name == Base ?
                            CompressionLevel.NoCompression : CompressionLevel.Fastest).Open();
                        parts.Add(new(name, size, Copy(data, entry, size, buffer)));
                    }
                    var manifest = new Manifest(Version, models, parts.ToArray());
                    Validate(manifest);
                    byte[] metadata = Encode(manifest);
                    Check(metadata.Length <= MaxIndex);
                    if (Names.Equals(source, Destination)) {
                        // Non aggiungere librerie o altri file sopraggiunti dopo l'installazione.
                        Check(metadata.AsSpan().SequenceEqual(Encode(InstalledIndex(source))));
                    }
                    using var index = zip.CreateEntry(Index, CompressionLevel.NoCompression).Open();
                    index.Write(metadata);
                }
                stream.Flush(true);
            }
            File.Move(temporary, output);
            created = false;
        } finally {
            if (created) File.Delete(temporary);
        }
    }

#endif
    // Il writer v1 non usa commenti, ZIP64 né archivi multi-volume. Limitare la
    // directory centrale prima di far materializzare l'elenco completo a ZipArchive.
    static void CheckZip(FileStream input)
    {
        Span<byte> end = stackalloc byte[22];
        input.Position = input.Length - end.Length;
        input.ReadExactly(end);
        int entries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        long bytes = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        long start = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        Check(BinaryPrimitives.ReadUInt32LittleEndian(end) == 0x06054b50 &&
            BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) == 0 &&
            entries is >= 5 and <= MaxFiles + 1 && BinaryPrimitives.ReadUInt16LittleEndian(end[8..]) == entries &&
            bytes <= MaxIndex && start + bytes == input.Length - 22 &&
            BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) == 0);
        input.Position = 0;
    }

    static Manifest Inspect(ZipArchive zip)
    {
        Check(zip.Entries.Count is >= 5 and <= MaxFiles + 1);
        var names = new HashSet<string>(Names);
        foreach (var e in zip.Entries) {
            var unixType = (e.ExternalAttributes >> 28) & 15;
            Check((unixType is 0 or 8) &&
                (e.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
                names.Add(e.FullName) && (e.FullName == Index || Allowed(e.FullName)));
        }
        var index = zip.GetEntry(Index) ?? throw new OperatorError(Invalid);
        using var data = index.Open();
        var manifest = ReadIndex(data, index.Length);
        Check(zip.Entries.Count == manifest.Files.Length + 1);
        foreach (var item in manifest.Files) Check(zip.GetEntry(item.Name)?.Length == item.Bytes);
        return manifest;
    }

#if !ABT_LINUX
    internal static void Deploy(string inputPath)
    {
        string archive = ArchivePath(inputPath);
        CheckFile(archive);
        // Un solo handle, anche sui percorsi condivisi. Il file rimane aperto in
        // sola lettura e senza condivisione in scrittura fino alla fine.
        using var input = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(input.Length is >= 22 and <= MaxTotal + 16 * 1024 * 1024);
        try {
            CheckZip(input);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen:true);
            var manifest = Inspect(zip);
            Install(Destination, manifest, name => zip.GetEntry(name)!.Open());
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException) {
            throw new OperatorError(Invalid);
        }
    }

    static void Install(string destination, Manifest manifest, Func<string,Stream> open,
        string? preserveTimesFrom = null)
    {
        var parent = Path.GetDirectoryName(destination)!;
        var root = Path.GetDirectoryName(parent)!;
        CheckFolders(Path.GetDirectoryName(root)!);
        Directory.CreateDirectory(root);
        CheckFolders(root);
        Directory.CreateDirectory(parent);
        CheckFolders(parent);
        Local.Require(!Path.Exists(destination),
            "Il runtime privato è già presente. Nessun file è stato sostituito.");
        var staging = Path.Combine(parent, ".import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        bool installed = false;
        try {
            CheckFolders(staging);
            var buffer = new byte[128 * 1024];
            foreach (var item in manifest.Files) {
                var path = Path.GetFullPath(Path.Combine(staging, item.Name));
                Check(Inside(path, staging));
                var folder = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(folder);
                CheckFolders(folder);
                using var source = open(item.Name);
                using (var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    Check(Names.Equals(Copy(source, output, item.Bytes, buffer), item.Sha256));
                if (preserveTimesFrom != null) PreserveTimes(Path.Combine(preserveTimesFrom, item.Name), path);
            }
            using (var index = File.Open(Path.Combine(staging, Index), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                index.Write(Encode(manifest));
            if (preserveTimesFrom != null)
                PreserveTimes(Path.Combine(preserveTimesFrom, Index), Path.Combine(staging, Index));
            Directory.Move(staging, destination);
            installed = true;
        } finally {
            if (!installed && Directory.Exists(staging)) Directory.Delete(staging, recursive:true);
        }
    }

    static void PreserveTimes(string source, string destination)
    {
        File.SetCreationTimeUtc(destination, File.GetCreationTimeUtc(source));
        File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
    }

    // I collegamenti fisici non hanno l'attributo ReparsePoint. Il controllo
    // riguarda lo stesso handle di sola lettura usato per la verifica e la copia.
    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Modified;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll")]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    static FileStream OpenPrivate(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        CheckFolders(Path.GetDirectoryName(path)!);
        CheckFile(path);
        var input = File.OpenRead(path);
        try {
            Check(GetFileInformationByHandle(input.SafeFileHandle, out var info) && info.Links == 1);
            return input;
        } catch { input.Dispose(); throw; }
    }

    static void CheckDeploymentPath(string directory)
    {
        Check(Path.IsPathFullyQualified(directory) && Names.Equals(Path.GetFullPath(directory), directory) &&
            Names.Equals(Path.GetFileName(directory), "VirtualDevice") &&
            Names.Equals(Path.GetFileName(Path.GetDirectoryName(directory)), "Runtime"));
    }

    // La migrazione accetta esclusivamente il contenuto installato dal Manager.
    // Anche un file estraneo non esportabile, per esempio una configurazione
    // aggiunta manualmente, deve impedire di dichiarare le due copie identiche.
    static Manifest InspectDeployment(string directory)
    {
        CheckDeploymentPath(directory);
        using var index = OpenPrivate(directory, Index);
        var manifest = ReadIndex(index, index.Length);
        var files = new HashSet<string>(manifest.Files.Select(f => f.Name), StringComparer.Ordinal) { Index };
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in files)
            for (int i = name.IndexOf('/'); i >= 0; i = name.IndexOf('/', i + 1))
                folders.Add(name[..i]);

        void Visit(DirectoryInfo current, string prefix)
        {
            foreach (var entry in current.EnumerateFileSystemInfos()) {
                Check((entry.Attributes & FileAttributes.ReparsePoint) == 0);
                var name = prefix + entry.Name;
                if (entry is DirectoryInfo sub) {
                    Check(folders.Remove(name));
                    Visit(sub, name + "/");
                } else Check(files.Remove(name));
            }
        }
        Visit(new DirectoryInfo(directory), "");
        Check(files.Count == 0 && folders.Count == 0);
        return manifest;
    }

    internal static void CopyDeployment(string source, string destination)
    {
        CheckDeploymentPath(destination);
        Check(!Names.Equals(source, destination) && !Inside(destination, source) && !Inside(source, destination));
        try {
            var manifest = InspectDeployment(source);
            Install(destination, manifest, name => OpenPrivate(source, name), source);
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or JsonException) {
            throw new OperatorError(Invalid);
        }
    }

    internal static bool SameDeployment(string source, string destination)
    {
        try {
            var manifest = InspectDeployment(source);
            var copy = InspectDeployment(destination);
            if (!Encode(manifest).AsSpan().SequenceEqual(Encode(copy))) return false;
            var buffer = new byte[128 * 1024];
            foreach (var item in manifest.Files) {
                bool Matches(string directory) {
                    using var file = OpenPrivate(directory, item.Name);
                    return Names.Equals(Copy(file, Stream.Null, item.Bytes, buffer), item.Sha256);
                }
                if (!Matches(source) || !Matches(destination)) return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or JsonException or OperatorError or System.Security.SecurityException) { return false; }
    }

#endif
    static Manifest InstalledIndex(string directory)
    {
        var index = Path.Combine(directory, Index);
        CheckFile(index);
        using var file = File.OpenRead(index);
        return ReadIndex(file, file.Length);
    }

    // La GUI interroga il catalogo spesso. L'integrità dei file viene verificata in
    // installazione. Qui si controllano la struttura e le dimensioni essenziali.
    internal static string[] DeployedModels(string directory, string basePath)
    {
        if (!Names.Equals(directory, Destination) || !Names.Equals(basePath, Path.Combine(directory, Base))) return [];
        try {
            CheckFolders(directory);
            CheckFolders(Path.Combine(directory, "qemu"));
            var manifest = InstalledIndex(directory);
            foreach (string name in Required) {
                var path = Path.Combine(directory, name);
                CheckFile(path);
                Check(new FileInfo(path).Length == manifest.Files.Single(f => f.Name == name).Bytes);
            }
            return manifest.Models;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidDataException or JsonException or OperatorError or System.Security.SecurityException) { return []; }
    }
}
