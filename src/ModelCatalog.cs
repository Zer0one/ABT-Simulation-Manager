using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AbtSim;

// Verifica della catena dichiarata negli header. Non apre la base attraverso
// il riferimento del modello e non verifica il boot del firmware.
internal static partial class ModelCatalog
{
    const string BaseName = "virtualdevice-image.qcow2";
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    static readonly Regex ModelName = new(@"\APXC[0-9]{1,3}\.[A-Z][0-9][A-Z0-9]*(?:[-.][A-Z0-9]+)*\z",
        RegexOptions.CultureInvariant);

    static bool SafeModel(string? name) => name is { Length: > 0 and <= 48 } &&
        name.All(char.IsAscii) && ModelName.IsMatch(name.ToUpperInvariant());

    internal static bool Matches(string directory, string basePath, string model) =>
        SafeModel(model) && Discover(directory, basePath).Contains(model, Names);

    internal static string[] Discover(string directory, string basePath)
    {
        try
        {
            if (!LocalFolder(directory) || !Names.Equals(Path.Combine(directory, BaseName), basePath))
                return [];

            if (Names.Equals(directory,RuntimePackage.Destination))
                return Size(new FileInfo(basePath),true)>0 ? RuntimePackage.DeployedModels(directory,basePath) : [];
            // Anche su una cartella Windows con distinzione maiuscole/minuscole
            // una coppia di omonimi deve rimanere esclusa, compresa la base.
            var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos()
                .Where(e => Names.Equals(e.Extension, ".qcow2"))
                .GroupBy(e => e.Name, Names).Where(g => g.Count() == 1)
                .Select(g => g.Single()).OfType<FileInfo>().ToArray();
            var parent = entries.SingleOrDefault(f => f.Name == BaseName);
            var size = parent == null ? 0 : Size(parent, true);
            if (size == 0) return [];
            return entries.Select(f => (File: f, Model: Path.GetFileNameWithoutExtension(f.Name)))
                .Where(x => SafeModel(x.Model) && Size(x.File, false) == size)
                .Select(x => x.Model.ToUpperInvariant()).OrderBy(x => x, Names).ToArray();
        }
        catch (Exception e) when (Unavailable(e)) { return []; }
    }

    static bool LocalFolder(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path[2] != '\\' || path.AsSpan(2).Contains(':') ||
            !Names.Equals(Path.GetFullPath(path), path) ||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable)) return false;
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;

    static long Size(FileInfo file, bool parent)
    {
        try
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) return 0;
            using var stream = File.Open(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return Header(stream, parent);
        }
        catch (Exception e) when (Unavailable(e) || e is JsonException or InvalidOperationException) { return 0; }
    }

    static uint U32(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt32BigEndian(b[offset..]);
    static long I64(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadInt64BigEndian(b[offset..]);

    // QCOW2 v3, formato standard. Si leggono solo i campi dell'header, le
    // estensioni necessarie e il riferimento JSON, mai il contenuto LUKS.
    internal static long PrivateSize(Stream stream) => Header(stream, false, privateLayer:true);

    static long Header(Stream stream, bool parent, bool privateLayer = false, string? expectedReference = null)
    {
        Span<byte> h = stackalloc byte[104];
        stream.ReadExactly(h);
        if (U32(h, 0) != 0x514649fb || U32(h, 4) != 3 || U32(h, 20) is < 9 or > 21 ||
            U32(h, 32) != (parent ? 2u : 0u) || I64(h, 72) != 0 || U32(h, 96) > 6) return 0;

        if (privateLayer && (U32(h, 60) != 0 || I64(h, 64) != 0)) return 0;
        long cluster = 1L << (int)U32(h, 20), length = stream.Length;
        long size = I64(h, 24), offset = I64(h, 8), count = U32(h, 16), header = U32(h, 100);
        bool Region(long start, long bytes) => start >= cluster && start % cluster == 0 &&
            bytes > 0 && start <= length - bytes;
        if (size <= 0 || size > 64L * 1024 * 1024 * 1024 || size % 512 != 0 ||
            header < 104 || header % 8 != 0 || header > cluster - 8 ||
            U32(h, 36) < (size - 1) / (cluster * cluster / 8) + 1 ||
            !Region(I64(h, 40), 8L * U32(h, 36)) || !Region(I64(h, 48), cluster * U32(h, 56))) return 0;
        if (parent ? offset != 0 || count != 0 :
            count is < 6 or > 1023 || offset < header + 8 || offset > cluster - count) return 0;

        stream.Position = header;
        long end = parent ? cluster : offset;
        bool format = false, luks = false;
        Span<byte> ext = stackalloc byte[16];
        while (true)
        {
            if (stream.Position > end - 8) return 0;
            stream.ReadExactly(ext[..8]);
            uint kind = U32(ext, 0), n = U32(ext, 4);
            long next = stream.Position + ((n + 7L) & ~7L);
            if (next > end) return 0;
            if (kind == 0)
            {
                if (n != 0) return 0;
                break;
            }
            switch (kind)
            {
                case 0xe2792aca: // Formato del backing file
                    if (parent || format || n != 5) return 0;
                    stream.ReadExactly(ext[..5]);
                    if (!ext[..5].SequenceEqual("qcow2"u8)) return 0;
                    format = true;
                    break;
                case 0x0537be77: // Posizione e dimensione dell'header di cifratura
                    if (!parent || luks || n != 16) return 0;
                    stream.ReadExactly(ext);
                    if (!Region(I64(ext, 0), I64(ext, 8))) return 0;
                    luks = true;
                    break;
                case 0x6803f857: // Tabella descrittiva delle funzionalità
                    if (n % 48 != 0) return 0;
                    break;
                default: return 0;
            }
            stream.Position = next;
        }
        if (parent) return luks ? size : 0;
        if (!format) return 0;
        stream.Position = offset;
        var reference = new byte[count];
        stream.ReadExactly(reference);
        // Per i dischi creati dal Manager la base è sempre quella locale. Non
        // risolvere percorsi, URL o altre opzioni provenienti da un archivio.
        if (privateLayer)
            return reference.AsSpan().SequenceEqual(System.Text.Encoding.UTF8.GetBytes(expectedReference ?? Local.LayerReference)) ? size : 0;
        return ValidReference(reference) ? size : 0;
    }

    static bool ValidReference(byte[] reference)
    {
        if (!reference.AsSpan().StartsWith("json:"u8)) return false;
        using var doc = JsonDocument.Parse(reference.AsMemory(5), new JsonDocumentOptions { MaxDepth = 2 });
        var root = doc.RootElement;
        static bool Is(JsonElement obj, string key, string value) =>
            obj.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String && item.ValueEquals(value);
        // Il conteggio esatto e le chiavi obbligatorie escludono opzioni aggiunte
        // e chiavi duplicate. Il nome relativo è letterale, non un percorso da risolvere.
        return root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 3 &&
            Is(root, "driver", "qcow2") && Is(root, "encrypt.key-secret", "sec0") &&
            root.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object &&
            file.EnumerateObject().Count() == 2 && Is(file, "driver", "file") && Is(file, "filename", BaseName);
    }
}
