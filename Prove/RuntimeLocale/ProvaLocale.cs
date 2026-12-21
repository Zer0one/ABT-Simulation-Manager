using System.Diagnostics;
using System.Security.Cryptography;

namespace AbtSim;

// Questa prova usa in sola lettura il runtime Siemens del PC. Non è collegata
// agli archivi del Manager, al gestore credenziali o all'avvio delle AS.
internal sealed class OperatorError(string message) : Exception(message);
internal static class Local
{
    internal static string Root { get; set; } = "";
    internal static string Siemens => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Siemens","Desigo","ABT","VirtualDevice");
    internal static string BaseDisk => Path.Combine(Siemens,"virtualdevice-image.qcow2");
    internal static string LayerReference => BaseDisk;
    internal static void Require(bool ok,string message) { if (!ok) throw new OperatorError(message); }
}

internal static class ProvaLocale
{
    static int Main(string[] args)
    {
        if (args is not ["--prova-locale"]) {
            Console.Error.WriteLine("Per verificare il runtime Siemens locale usare --prova-locale.");
            return 2;
        }
        try {
            string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            string volume = Path.GetPathRoot(temp)!;
            Local.Require(volume.Length == 3 && new DriveInfo(volume).DriveType == DriveType.Fixed &&
                !temp.StartsWith(Local.Siemens,StringComparison.OrdinalIgnoreCase), "È necessario un TEMP locale.");
            for (var dir = new DirectoryInfo(temp); dir != null; dir = dir.Parent)
                Local.Require(dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) == 0,
                    "Percorso temporaneo non idoneo.");
            var area = Directory.CreateTempSubdirectory("AbtRuntimeLocale-");
            string path = area.FullName;
            try {
                Local.Require(area.Parent!.FullName.Equals(temp,StringComparison.OrdinalIgnoreCase) &&
                    area.Name.StartsWith("AbtRuntimeLocale-",StringComparison.Ordinal) &&
                    (area.Attributes & FileAttributes.ReparsePoint) == 0, "Area temporanea non riconosciuta.");
                Local.Root = Path.Combine(path,"Profilo");
                Prova(Path.Combine(path,"prova.abtruntime"));
            } finally {
                area.Refresh();
                Local.Require(area.Exists && area.Parent!.FullName.Equals(temp,StringComparison.OrdinalIgnoreCase) &&
                    area.Name.StartsWith("AbtRuntimeLocale-",StringComparison.Ordinal) &&
                    (area.Attributes & FileAttributes.ReparsePoint) == 0, "Pulizia interrotta per percorso non sicuro.");
                area.Delete(recursive:true);
                Local.Require(!Directory.Exists(path),"La cartella di prova esiste ancora.");
                Console.WriteLine("OK  Archivio e installazione temporanea rimossi");
            }
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static string Hash(string file)
    {
        using var data = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(data));
    }

    static void Prova(string archivio)
    {
        var originali = ModelCatalog.Discover(Local.Siemens,Local.BaseDisk);
        Local.Require(originali.Length == 11,"Attesi gli 11 modelli del banco.");
        RuntimePackage.Export(archivio);
        Console.WriteLine($"OK  Archivio locale di {new FileInfo(archivio).Length} byte");
        RuntimePackage.Deploy(archivio);
        var privato = RuntimePackage.Destination;
        var modelli = ModelCatalog.Discover(privato,Path.Combine(privato,Path.GetFileName(Local.BaseDisk)));
        Local.Require(originali.SequenceEqual(modelli),"Il catalogo dei modelli non coincide.");
        Console.WriteLine($"OK  Catalogo di {modelli.Length} modelli coincidente senza dischi individuali");

        var attesi = Directory.EnumerateFiles(Path.Combine(Local.Siemens,"qemu"),"*",SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Local.Siemens,f))
            .Append("virtualdevice-image.qcow2").Append("zImage-virtualarm32.bin").Order(StringComparer.Ordinal).ToArray();
        var ricevuti = Directory.EnumerateFiles(privato,"*",SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(privato,f)).Order(StringComparer.Ordinal);
        Local.Require(attesi.Append("manifest.json").Order(StringComparer.Ordinal).SequenceEqual(ricevuti),
            "Contenuto del runtime diverso dalla selezione prevista.");
        long bytes = 0;
        foreach (var nome in attesi) {
            string prodotto = Path.Combine(privato,nome);
            Local.Require(Hash(Path.Combine(Local.Siemens,nome)) == Hash(prodotto),
                "Impronta del file diversa per " + nome);
            bytes += new FileInfo(prodotto).Length;
        }
        Console.WriteLine($"OK  SHA-256 identiche su {attesi.Length} file ({attesi.Length-2} QEMU, kernel e base), {bytes} byte");

        var qemu = Path.Combine(privato,"qemu");
        var info = new ProcessStartInfo(Path.Combine(qemu,"qemu-img.exe")) {
            WorkingDirectory=qemu, UseShellExecute=false, CreateNoWindow=true,
            WindowStyle=ProcessWindowStyle.Hidden, RedirectStandardOutput=true, RedirectStandardError=true,
            ArgumentList={"--version"}
        };
        using var p = Process.Start(info) ?? throw new InvalidOperationException("qemu-img non avviato.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10000)) {
            p.Kill();
            p.WaitForExit();
            throw new TimeoutException("qemu-img --version scaduto.");
        }
        string prima = stdout.GetAwaiter().GetResult().Split('\n')[0].Trim();
        Local.Require(p.ExitCode == 0 && prima.StartsWith("qemu-img version ",StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(stderr.GetAwaiter().GetResult()), "Versione qemu-img non confermata.");
        Console.WriteLine("OK  " + prima);
    }
}
