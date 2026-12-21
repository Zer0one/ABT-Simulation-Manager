using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace AbtSim;

// Solo il file sotto prova è collegato al Manager. Nessun accesso al profilo
// reale, a ProgramData, a QEMU o alle immagini Siemens.
internal sealed class OperatorError(string message) : Exception(message);
internal static class Local
{
    internal static string Root = "", Siemens = "";
    internal static string BaseDisk => Path.Combine(Siemens, "virtualdevice-image.qcow2");
    internal static void Require(bool ok, string error) { if (!ok) throw new OperatorError(error); }
}

internal static class ModelCatalog
{
    internal static string[] Discover(string directory, string basePath) =>
        directory == RuntimePackage.Destination ? RuntimePackage.DeployedModels(directory, basePath) :
            ["PXC4.E16-2","PXC7.E400L"];
}

internal static class ProvaPacchetto
{
    static int Main()
    {
        var temp = Directory.CreateTempSubdirectory("AbtRuntime-");
        try {
            Prova(temp.FullName);
            return 0;
        } catch (Exception e) {
            Console.Error.WriteLine(e);
            return 1;
        } finally {
            temp.Delete(recursive:true);
        }
    }

    static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    static void Rifiuta(Action azione, string caso)
    {
        try { azione(); }
        catch (OperatorError) { return; }
        throw new InvalidOperationException("Accettato per errore " + caso);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLinkW(string link, string file, IntPtr security);

    static void Migrazione(string temp, string origine, string[] inclusi)
    {
        string Percorso(string nome) => Path.Combine(temp, nome, "Runtime", "VirtualDevice");
        string copia = Percorso("Profilo B"), altra = Percorso("Profilo C");
        string nome = "zImage-virtualarm32.bin";
        string sorgente = Path.Combine(origine, nome), duplicato = Path.Combine(copia, nome);
        File.SetLastWriteTimeUtc(sorgente, new DateTime(2024, 2, 1, 15, 30, 0, DateTimeKind.Utc));
        var iniziali = inclusi.Append("manifest.json").ToDictionary(n => n, n => {
            string path = Path.Combine(origine, n);
            return (Hash(path), File.GetCreationTimeUtc(path), File.GetLastWriteTimeUtc(path));
        });
        void VerificaFile(string cartella)
        {
            foreach (var (n, prima) in iniziali) {
                string path = Path.Combine(cartella, n);
                Check((Hash(path), File.GetCreationTimeUtc(path), File.GetLastWriteTimeUtc(path)) == prima,
                    "Dati o date alterati per " + n);
            }
        }
        Check(!RuntimePackage.SameDeployment(origine, copia), "Destinazione inesistente accettata");
        RuntimePackage.CopyDeployment(origine, copia);
        Check(RuntimePackage.SameDeployment(origine, copia), "Copia privata non riconosciuta");
        VerificaFile(copia);
        Rifiuta(() => RuntimePackage.CopyDeployment(origine, copia), "sovrascrittura della copia privata");
        Rifiuta(() => RuntimePackage.CopyDeployment(origine, Path.Combine(origine, "Runtime", "VirtualDevice")),
            "destinazione interna alla sorgente");
        VerificaFile(origine);
        VerificaFile(copia);

        void RifiutaCopia(string caso)
        {
            Check(!RuntimePackage.SameDeployment(origine, copia), "Confronto errato per " + caso);
            Rifiuta(() => RuntimePackage.CopyDeployment(copia, altra), caso);
            string parent = Path.GetDirectoryName(altra)!;
            Check(!Path.Exists(altra) && (!Directory.Exists(parent) || !Directory.EnumerateFileSystemEntries(parent).Any()),
                "Installazione parziale dopo " + caso);
        }
        var dati = File.ReadAllBytes(duplicato);
        dati[0] ^= 1;
        File.WriteAllBytes(duplicato, dati);
        RifiutaCopia("file della stessa lunghezza con hash diverso");
        File.Copy(sorgente, duplicato, overwrite:true);

        string surplus = Path.Combine(copia, "qemu", "extra.ini");
        File.WriteAllText(surplus, "estraneo");
        RifiutaCopia("file non dichiarato");
        File.Delete(surplus);
        var indice = Path.Combine(copia, "manifest.json");
        File.WriteAllText(indice, "{}");
        RifiutaCopia("manifesto privato manomesso");
        File.Copy(Path.Combine(origine, "manifest.json"), indice, overwrite:true);
        if (new DriveInfo(Path.GetPathRoot(temp)!).DriveFormat == "NTFS") {
            var link = Path.Combine(temp, "altro-nome.bin");
            Check(CreateHardLinkW(link, duplicato, IntPtr.Zero), "Creazione collegamento fisico di prova non riuscita");
            RifiutaCopia("collegamento fisico");
            File.Delete(link);
        }
        Check(RuntimePackage.SameDeployment(origine, copia), "Ripristino dei dati fittizi fallito");
        File.Delete(duplicato);
        RifiutaCopia("file assente");
        VerificaFile(origine);
        Console.WriteLine("OK  Migrazione privata, date, hash, file estranei, collegamenti e rifiuto delle copie parziali");
    }

    static void Prova(string temp)
    {
        var origine = Local.Siemens = Path.Combine(temp, "Sorgente");
        Local.Root = Path.Combine(temp, "Profilo");
        string[] inclusi = [
            "virtualdevice-image.qcow2", "zImage-virtualarm32.bin", "qemu/qemu-img.exe",
            "qemu/qemu-system-arm.exe", "qemu/lib/test.dll", "qemu/share/QEMU,tcx.bin",
            "qemu/share/keymaps/it", "qemu/COPYING.LIB", "qemu/COPYING", "qemu/lib/loaders.cache"
        ];
        string[] esclusi = [
            "PXC7.E400L.qcow2", "ABTSimulation.exe", "tapinstall.exe", "AutomationStation_VD.dat",
            "qemu/credenziali.json", "qemu/tapinstall.exe", "qemu/ABTSimulation.exe", "qemu/lib/test.qcow2"
        ];
        foreach (string name in inclusi.Concat(esclusi)) {
            var path = Path.Combine(origine, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name.EndsWith(".cache") ? "" : "Dato fittizio " + name);
        }
        var archivio = Path.Combine(temp, "sorgente.abtruntime");
        RuntimePackage.Export(archivio);
        using (var zip = ZipFile.OpenRead(archivio)) {
            Check(zip.Entries.Count == inclusi.Length + 1 && zip.GetEntry("manifest.json") != null &&
                inclusi.All(f => zip.GetEntry(f) != null) && esclusi.All(f => zip.GetEntry(f) == null),
                "Contenuto dell'archivio inatteso");
        }
        Rifiuta(() => RuntimePackage.Export(archivio), "sovrascrittura dell'archivio");
        Rifiuta(() => RuntimePackage.Export(Path.Combine(origine,"prova.abtruntime")), "esportazione nella sorgente");
        Check(!Directory.Exists(RuntimePackage.Destination), "Installazione inattesa durante l'esportazione");
        Console.WriteLine("OK  Selezione, licenze e protezione della sorgente");

        void Corrompi(string caso, Action<ZipArchive> cambia)
        {
            string file = Path.Combine(temp, "prova.abtruntime");
            File.Copy(archivio, file, overwrite:true);
            using (var zip = ZipFile.Open(file, ZipArchiveMode.Update)) cambia(zip);
            Rifiuta(() => RuntimePackage.Deploy(file), caso);
            var parent = Path.GetDirectoryName(RuntimePackage.Destination)!;
            Check(!Directory.Exists(parent) || !Directory.EnumerateFileSystemEntries(parent).Any(),
                "File residui dopo " + caso);
        }

        static void CambiaIndice(ZipArchive zip, Action<JsonObject> cambia)
        {
            var entry = zip.GetEntry("manifest.json")!;
            using var stream = entry.Open();
            var node = JsonNode.Parse(stream)!.AsObject();
            cambia(node);
            stream.SetLength(0);
            stream.Position = 0;
            stream.Write(System.Text.Encoding.UTF8.GetBytes(node.ToJsonString()));
        }

        Corrompi("file mancante", z => z.GetEntry("qemu/COPYING")!.Delete());
        Corrompi("duplicato", z => z.CreateEntry("qemu/COPYING"));
        Corrompi("omonimo", z => z.CreateEntry("qemu/copying"));
        Corrompi("reparse point", z => z.GetEntry("qemu/COPYING")!.ExternalAttributes = (int)FileAttributes.ReparsePoint);
        Corrompi("link simbolico", z => z.GetEntry("qemu/COPYING")!.ExternalAttributes = unchecked((int)0xA1FF0000));
        Corrompi("versione diversa", z => CambiaIndice(z, m => m["version"] = 2));
        Corrompi("modello non valido", z => CambiaIndice(z, m => m["models"]![0] = "../PXC"));
        Corrompi("modello duplicato", z => CambiaIndice(z, m => m["models"]![0] = "PXC7.E400L"));
        Corrompi("dimensione oltre il limite", z => CambiaIndice(z, m => m["files"]![0]!["bytes"] = long.MaxValue));
        Corrompi("hash non valido", z => CambiaIndice(z, m => m["files"]![0]!["sha256"] = new string('0',64)));
        Corrompi("contenuto alterato a parità di lunghezza", z => {
            using var data = z.GetEntry("zImage-virtualarm32.bin")!.Open();
            data.WriteByte(0xff);
        });
        foreach (string path in new[]{ "qemu/../evasione.dll", "qemu\\..\\evasione.dll", "qemu/AUX.dll",
            "qemu/file:ads.dll", "/radice.dll", "qemu/. /file.dll", "qemu/dir./file.dll", "PXC7.E400L.qcow2" }) {
            Corrompi("percorso " + path, z => {
                const string old = "qemu/lib/test.dll";
                var entry = z.GetEntry(old)!;
                using var buffer = new MemoryStream();
                using (var src = entry.Open()) src.CopyTo(buffer);
                entry.Delete();
                using (var dst = z.CreateEntry(path).Open()) dst.Write(buffer.ToArray());
                CambiaIndice(z, m => m["files"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == old)!["name"] = path);
            });
        }
        Console.WriteLine("OK  Manifesto, percorsi, duplicati, dimensioni, link, hash dei singoli file e pulizia");

        // Se le prove sono avviate dalla cartella condivisa, esercitare anche
        // il trasferimento sullo stesso percorso UNC, soltanto con dati fittizi.
        if (AppContext.BaseDirectory.StartsWith(@"\\", StringComparison.Ordinal)) {
            string condiviso = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N") + ".abtruntime");
            RuntimePackage.Export(condiviso);
            try {
                RuntimePackage.Deploy(condiviso);
                Console.WriteLine("OK  Archivio fittizio su cartella condivisa UNC");
            } finally { File.Delete(condiviso); }
        } else RuntimePackage.Deploy(archivio);
        var privato = RuntimePackage.Destination;
        foreach (var name in inclusi)
            Check(Hash(Path.Combine(origine,name)) == Hash(Path.Combine(privato,name)), "File diverso " + name);
        Check(esclusi.All(f => !File.Exists(Path.Combine(privato,f))), "File estranei installati");
        Local.Siemens = privato;
        string[] Modelli() => RuntimePackage.DeployedModels(privato, Local.BaseDisk);
        Check(Modelli().SequenceEqual(new[]{"PXC4.E16-2","PXC7.E400L"}), "Catalogo privato assente");
        Check(RuntimePackage.DeployedModels(origine, Local.BaseDisk).Length == 0, "Catalogo su altra directory");
        Check(RuntimePackage.DeployedModels(privato, "altra-base").Length == 0, "Catalogo su altra base");
        Rifiuta(() => RuntimePackage.Deploy(archivio), "sovrascrittura runtime");
        var nuovo = Path.Combine(temp, "secondo.abtruntime");
        RuntimePackage.Export(nuovo);
        var primoProfilo = Local.Root;
        Local.Root = Path.Combine(temp, "SecondoProfilo");
        RuntimePackage.Deploy(nuovo);
        Check(RuntimePackage.SameDeployment(privato, RuntimePackage.Destination),
            "La riesportazione senza impronta esterna ha alterato il runtime");
        Local.Root = primoProfilo;
        Console.WriteLine("OK  Trasferimento tra profili senza impronta esterna");
        Migrazione(temp, privato, inclusi);
        File.Delete(Path.Combine(privato, "qemu/qemu-img.exe"));
        Check(Modelli().Length == 0, "Catalogo attivo con eseguibile mancante");
        Console.WriteLine("OK  Installazione privata, catalogo, blocco sovrascrittura e riesportazione");
    }
}
