using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AbtSim;

public sealed record ProjectInfo(string Id, string Name, string FilePath, string Kind="site", string Folder="", string Version="",string? SiteId=null)
{
    internal string? ArchiveStamp { get; init; }
}
public sealed record Station(string Id, string Code, string Model, int? Instance, string? Ip, string? Description = null, int? UdpPort = 47808);

/// <summary>Catalogo ABT. Legge soltanto metadati e non estrae file su disco.</summary>
public static class Projects
{
    private const string ConfigName = "AbtNodeConfig.xml";
    private const string MetadataName = ".meta-dmf";
    private const int MaxNodes = 2048;
    private const int MaxNodeBytes = 1024 * 1024;
    private const int MaxTotalBytes = 32 * MaxNodeBytes;
    internal const int MaxDescription = 512;
    private static readonly Regex NodeName = new(@"\ADev_[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);

    internal static string Canonical(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || !Path.IsPathFullyQualified(input))
            throw new ArgumentException("Indicare il percorso completo di una sorgente ABT.");
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        if (path[1] == ':' && new DriveInfo(path[..2]).DriveType == DriveType.Network)
        {
            var capacity = 32768;
            var remote = new StringBuilder(capacity);
            if (WNetGetConnection(path[..2], remote, ref capacity) == 0)
                path = Path.Combine(remote.ToString(), path[3..]);
        }
        return path;
    }

    private static readonly EnumerationOptions Shallow = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden
    };

    // ABT Site usa un profilo per versione dell'eseguibile. Leggere solo il valore
    // ProjectsRootPath, senza alterare la configurazione .NET di Siemens.
    public static string SiteRoot()
    {
        var bin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Siemens","ABT Site","Bin","Siemens.BASys.ABTSite.exe");
        var vendor = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Siemens_Switzerland_Ltd");
        if (File.Exists(bin) && Directory.Exists(vendor))
        {
            var v = FileVersionInfo.GetVersionInfo(bin);
            var version = new Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart, v.FilePrivatePart);
            var configs = Directory.EnumerateDirectories(vendor, "Siemens.BASys.ABTSite_*", Shallow)
                .Select(p => Path.Combine(p, version.ToString(), "user.config"))
                .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc);
            foreach (var file in configs)
            {
                var value = ReadXml(ReadSmall(file)).Element("userSettings")
                    ?.Element("Siemens.BASys.ABTSite.Properties.Settings")
                    ?.Elements("setting").FirstOrDefault(e => Attr(e,"name")=="ProjectsRootPath")
                    ?.Element("value")?.Value.Trim();
                if (!string.IsNullOrEmpty(value)) return value;
            }
        }
        throw new InvalidDataException("Percorso di ABT Site non trovato nel profilo Windows. Indicare la cartella dei progetti.");
    }

    public static string RootPath(string raw)
    {
        string path=raw.Trim().Trim('"');
        if (path.Length is 0 or > 4096 || path.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new InvalidDataException("Indicare il percorso completo di una cartella Windows.");
        var root=Canonical(path);
        if (!Directory.Exists(root)) throw new InvalidDataException("Cartella non trovata o non accessibile. Verificare il percorso.");
        return root;
    }

    public static List<ProjectInfo> Discover(string sitePath, out int skipped)
    {
        var root=RootPath(sitePath);
        var pending=new Stack<string>();
        var projects=new List<(ProjectInfo Project,DateTime Modified)>();
        var folders=new EnumerationOptions { RecurseSubdirectories=false,IgnoreInaccessible=false,
            AttributesToSkip=FileAttributes.ReparsePoint|FileAttributes.System|FileAttributes.Hidden };
        int visited=0;
        skipped=0;
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            if (++visited>20000) throw new InvalidDataException("Troppe sottocartelle. Indicare una cartella più specifica.");
            if (File.Exists(Path.Combine(folder,MetadataName)))
            {
                try
                {
                    var p=Describe(folder);
                    var relative=Path.GetRelativePath(root,folder);
                    projects.Add((p with {Folder=relative=="."?"":relative},
                        File.GetLastWriteTimeUtc(Path.Combine(folder,MetadataName))));
                    continue; // Le sottocartelle di un CustomerProject sono dati interni.
                }
                catch (NotCustomerProject) { }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
                {
                    skipped++;
                    continue;
                }
            }
            try
            {
                foreach (var child in Directory.EnumerateDirectories(folder,"*",folders))
                {
                    if (pending.Count+visited>=20000) throw new InvalidDataException("Troppe cartelle. Restringere la ricerca.");
                    pending.Push(child);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (IgnoreCase.Equals(folder,root)) throw new InvalidDataException("Cartella dei progetti non leggibile.");
                skipped++;
            }
        }
        return projects.OrderByDescending(x=>x.Modified).ThenBy(x=>x.Project.Name,IgnoreCase)
            .ThenBy(x=>x.Project.Folder,IgnoreCase).Select(x=>x.Project).ToList();
    }

    private sealed class NotCustomerProject : Exception { }

    // Da usare con un file o una cartella selezionati localmente dall'operatore.
    public static ProjectInfo FromPath(string path)
    {
        var source = Describe(Canonical(path));
        if (source.Kind != "archive") return source;
        // L'identità viaggia con l'archivio. Conservare il precedente ID
        // di Windows per gli slot esistenti, senza trasmettere il percorso.
        using var input = File.OpenRead(source.FilePath);
        var id = Convert.ToHexString(SHA256.HashData(input));
        return source with { Id = id, ArchiveStamp = source.Id };
    }

    // Il controllo periodico della GUI deve restare indipendente dalla
    // dimensione dell'archivio. Una modifica richiede una nuova apertura.
    internal static bool IsCurrent(ProjectInfo source) =>
        Describe(Canonical(source.FilePath)).Id == (source.ArchiveStamp ?? source.Id);

    private static ProjectInfo Describe(string path)
    {
        string name, revision, kind="site", version="";
        string? siteId=null;
        if (Directory.Exists(path))
        {
            var root = ReadXml(ReadSmall(Path.Combine(path, MetadataName)));
            if (root.Name.LocalName != "MetaInfo") throw new InvalidDataException("Cartella ABT non riconosciuta.");
            if (root.Element("DmData")?.Element("ConfigId")?.Value.Trim() != "CustomerProject") throw new NotCustomerProject();
            var fields = root.Elements().Where(x => x.Name.LocalName == "UserData");
            string? Meta(string key) => fields.FirstOrDefault(e => e.Element("Key")?.Value == key)?.Element("Value")?.Value;
            siteId=Meta("ID")?.Trim();
            if (string.IsNullOrWhiteSpace(siteId)) throw new InvalidDataException("Identità progetto ABT mancante.");
            revision = $"live|{Meta("ID")}|{Meta("VER")}";
            name = root.Element("DmData")?.Element("Name")?.Value.Trim() ?? "";
            if (name.Length==0) throw new InvalidDataException("Nome progetto ABT mancante.");
            version=Regex.Match(Meta("VER")??"", @"ABT\s+V(\d+(?:\.\d+)+)", RegexOptions.IgnoreCase).Groups[1].Value;
        }
        else
        {
            var file = new FileInfo(path);
            if (!file.Exists || !IgnoreCase.Equals(file.Extension, ".ABTArchive"))
                throw new InvalidDataException("Archivio ABT non trovato.");
            // Non aprire tutti gli archivi solo per costruire il selettore.
            revision = $"archive|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
            name = Path.GetFileNameWithoutExtension(path);
            kind = "archive";
        }
        // L'identità delle cartelle ABT resta distinta per percorso.
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant() + "|" + revision)));
        return new ProjectInfo(id, name, path, kind, Version:version, SiteId:siteId);
    }

    public static List<Station> Load(ProjectInfo project)
    {
        void CheckRevision()
        {
            if (!IsCurrent(project))
                throw new InvalidDataException("La sorgente ABT è cambiata. Aggiornare l’elenco dei progetti.");
        }
        CheckRevision();
        var result = new List<Station>();
        var seen = new HashSet<string>(IgnoreCase);
        var entries = Directory.Exists(project.FilePath) ? FolderEntries(project.FilePath) : ArchiveEntries(project.FilePath);
        foreach (var (node, bytes) in entries)
        {
            if (!seen.Add(node)) throw new InvalidDataException("Identificativo di nodo ABT duplicato.");
            var root = ReadXml(bytes);
            var cfg = root.DescendantsAndSelf().SingleOrDefault(e => e.Name.LocalName == "NodeConfig");
            if (cfg == null) continue;
            var model = Attr(cfg, "ModelNam");
            var ba = cfg.Elements().SingleOrDefault(e => e.Name.LocalName == "BaDev");
            var code = Attr(ba, "ObjNam");
            bool extra = model.Equals("PXG3.W100-2", StringComparison.OrdinalIgnoreCase);
            if (!extra && model.StartsWith("PXG", StringComparison.OrdinalIgnoreCase)) continue;
            if (!extra && !model.StartsWith("PXC", StringComparison.OrdinalIgnoreCase) &&
                !code.StartsWith("AS", StringComparison.OrdinalIgnoreCase)) continue;
            int? instance = int.TryParse(Attr(ba, "InstID"), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                && n is >= 0 and < 4194303 ? n : null;

            // Collegamenti espliciti del progetto. Mai inferire l'IP dal codice AS.
            var port = Link(cfg, "IPport", "PID", Attr(ba, "PIDRef"));
            var rawPort = Attr(port, "UdpPort");
            int? udp = rawPort.Length == 0 ? 47808 :
                ushort.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out var portNumber) && portNumber > 0 ? portNumber : null;
            var lan = Link(cfg, "Lan", "NwID", Attr(port, "NwRef"));
            var address = Attr(lan, "IpAddr");
            string? ip = IPAddress.TryParse(address, out var parsed) && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                && parsed.ToString() == address && !parsed.Equals(IPAddress.Any) ? address : null;
            result.Add(new Station(node, code.Length == 0 ? node : code, model, instance, ip, Description(ba), udp));
        }
        CheckRevision();
        return result.OrderBy(x => x.Code, IgnoreCase).ThenBy(x => x.Id, IgnoreCase).ToList();
    }

    private static string Attr(XElement? element, string name) => element?.Attribute(name)?.Value.Trim() ?? "";

    // Solo la descrizione del dispositivo ABT. Posizione e descrizione del documento sono campi distinti.
    private static string? Description(XElement? ba)
    {
        var infos = ba?.Elements().Where(e => e.Name.LocalName == "DevInfo").Take(2).ToArray();
        if (infos is not { Length: 1 }) return null;
        var value = Attr(infos[0], "Des");
        if (value.Length is 0 or > MaxDescription) return null;
        value = Regex.Replace(value, @"[\x00-\x1F\x7F-\x9F]+", " ").Trim();
        return value.Length > 0 ? value : null;
    }

    private static XElement? Link(XElement root, string element, string field, string id)
    {
        if (id.Length == 0) return null;
        var matches = root.Descendants().Where(e => e.Name.LocalName == element && Attr(e, field) == id).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static XElement ReadXml(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxNodeBytes
        });
        return XElement.Load(reader);
    }

    private static byte[] ReadSmall(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > MaxNodeBytes || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Metadati ABT mancanti o non validi.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)file.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() >= 0) throw new IOException("Metadati modificati durante la lettura.");
        return bytes;
    }

    private static IEnumerable<(string, byte[])> FolderEntries(string folder)
    {
        int count = 0, total = 0;
        foreach (var dev in Directory.EnumerateDirectories(folder, "Dev_*", Shallow))
        {
            var name = Path.GetFileName(dev);
            var path = Path.Combine(dev, ConfigName);
            if (!NodeName.IsMatch(name) || !File.Exists(path)) continue;
            var payload = ReadSmall(path);
            if (++count > MaxNodes || (total += payload.Length) > MaxTotalBytes) throw TooLarge();
            yield return (name, payload);
        }
    }

    private static InvalidDataException TooLarge() => new("Metadati del progetto ABT troppo estesi.");

    private static IEnumerable<(string, byte[])> ArchiveEntries(string path)
    {
        var listing = Encoding.UTF8.GetString(Run7z(path, true, 4 * MaxNodeBytes).GetAwaiter().GetResult());
        var entries = new List<(string Node, int Size, uint Crc)>();
        int total = 0;
        foreach (var record in listing.Replace("\r", "").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\n').Select(l => l.Split(" = ", 2))
                .Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1], StringComparer.Ordinal);
            var parts = fields.GetValueOrDefault("Path", "").Split('\\', '/');
            if (parts.Length != 2 || !NodeName.IsMatch(parts[0]) || !IgnoreCase.Equals(parts[1], ConfigName)
                || fields.GetValueOrDefault("Encrypted") != "-"
                || !int.TryParse(fields.GetValueOrDefault("Size"), out int size) || size <= 0
                || !uint.TryParse(fields.GetValueOrDefault("CRC"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var crc))
                throw new InvalidDataException("Metadati ABT protetti o non riconosciuti.");
            if (size > MaxNodeBytes || entries.Count >= MaxNodes || (total += size) > MaxTotalBytes) throw TooLarge();
            entries.Add((parts[0], size, crc));
        }
        if (entries.Count == 0) throw new InvalidDataException("Archivio privo di nodi ABT leggibili.");
        var bytes = Run7z(path, false, total).GetAwaiter().GetResult();
        if (bytes.Length != total) throw new InvalidDataException("Lettura incompleta dei nodi ABT.");
        int offset = 0;
        // Lo standard output di 7-Zip concatena gli XML senza nomi. Ogni blocco deve
        // coincidere con il proprio indice, anche su archivi con ordinamenti diversi.
        foreach (var entry in entries)
        {
            var xml = new byte[entry.Size];
            Buffer.BlockCopy(bytes, offset, xml, 0, entry.Size);
            offset += entry.Size;
            uint crc = uint.MaxValue;
            foreach (var b in xml)
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0u);
            }
            if (~crc != entry.Crc) throw new InvalidDataException("Impossibile associare con certezza i metadati al nodo ABT.");
            yield return (entry.Node, xml);
        }
    }

    private static async Task<byte[]> Run7z(string path, bool list, int limit)
    {
        var exe = OperatingSystem.IsLinux() ? "/usr/bin/7z"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
        if (!File.Exists(exe)) throw new FileNotFoundException("Per leggere ABTArchive occorre 7-Zip.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { list ? "l" : "x", "-t7z", "-p-", "-sccUTF-8", "-bd", "-bb0" })
            start.ArgumentList.Add(arg);
        if (list) { start.ArgumentList.Add("-ba"); start.ArgumentList.Add("-slt"); }
        else start.ArgumentList.Add("-so");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(path);
        start.ArgumentList.Add(OperatingSystem.IsLinux() ? "Dev_*/AbtNodeConfig.xml" : @"Dev_*\AbtNodeConfig.xml");
        using var proc = Process.Start(start) ?? throw new IOException("Impossibile avviare 7-Zip.");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            proc.StandardInput.Close();
            var token = cts.Token;
            var discard = proc.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            while (true)
            {
                int n = await proc.StandardOutput.BaseStream.ReadAsync(buffer, token).ConfigureAwait(false);
                if (n == 0) break;
                if (output.Length + n > limit) throw TooLarge();
                output.Write(buffer, 0, n);
            }
            await Task.WhenAll(proc.WaitForExitAsync(token), discard).ConfigureAwait(false);
            if (proc.ExitCode != 0) throw new InvalidDataException("7-Zip non è riuscito a leggere i metadati ABT.");
            return output.ToArray();
        }
        catch (OperationCanceledException) { throw new IOException("Tempo esaurito durante la lettura del progetto ABT."); }
        finally
        {
            if (!proc.HasExited) proc.Kill();
        }
    }
}
