// Da PowerShell nella cartella del Manager, con SDK .NET 8 e chiave già configurata
// dotnet run --project .\Prove\ArchivioAS\ArchivioAS.csproj -c Release
// Il progetto di test esclude TapDevices.cs. Il sostituto qui sotto ferma Avvia
// prima della rete. QEMU può solo verificare l'apertura del disco in prelaunch.
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace AbtSim;

// L'assenza del driver reale è anche un controllo di compilazione. Includere
// TapDevices.cs per errore produrrebbe due definizioni degli stessi tipi.
internal sealed record TapDevice(int Number, string Name, string Guid, string Status, string? Reason);
internal static class TapDevices
{
    internal const string InUse = "Occupata";
    internal static int Tentativi { get; private set; }
    internal static List<TapDevice> Scan() => [];
    internal static TapDevice Create(int number) {
        Tentativi++;
        throw new OperatorError("Interruzione prima della TAP " + number);
    }
    internal static void Remove(int number, string guid) => throw new NotSupportedException();
    internal static int RunElevated(string[] args) => throw new NotSupportedException();
}

internal static class ProvaArchivio
{
    const string Nome = "Progetto temporaneo";
    const string A = "Dev_ProvaA", B = "Dev_ProvaB";
    const int Riserva = 9999;

    sealed class Dialoghi : IArchiveDialogs
    {
        public string? FileScelto;
        public bool Accetta;
        public readonly List<bool> Conferme = new();

        public string? Choose(bool export, string code) => FileScelto;
        public bool Confirm(string project, string code, DateTimeOffset saved, bool replace)
        {
            Verifica(project == Nome && code == "AS_A" && saved != default, "Conferma con dati errati");
            Conferme.Add(replace);
            return Accetta;
        }
    }

    static void Verifica(bool condizione, string errore)
    {
        if (!condizione) throw new InvalidOperationException(errore);
    }

    static string NuovoId() => Guid.NewGuid().ToString("N");

    [STAThread]
    public static int Main()
    {
        try {
            Prova();
            Console.WriteLine("OK  Rimossi database, archivi e differenziali di prova");
            return 0;
        }
        catch (Exception e) {
            Console.Error.WriteLine(e is InvalidOperationException ? e.Message : Local.Error(e));
            return 1;
        }
    }

    static void Prova()
    {
        string modello = Firmware.Models().OrderByDescending(m => m == "PXC7.E400L").FirstOrDefault()
            ?? throw new InvalidOperationException("Occorre almeno un modello Siemens compatibile");
        Verifica(Vault.Present, "Configurare la chiave della base prima della prova");
        string test = NuovoId();
        var dati = new DirectoryDrop("Prova-" + test, [
            new DroppedProject("Test", test, "6.1", Nome, [
                new Station(A, "AS_A", modello, 101, "192.0.2.1"),
                new Station(B, "AS_B", modello, 102, "192.0.2.2")
            ])
        ], 0);
        var catalogo = ProjectCatalog.FromDrop(JsonSerializer.Serialize(dati, Local.Json));
        var voce = catalogo.Items.Single();
        var progetto = new SimulationProject(voce.Id, voce.Name, voce.Version, catalogo.Snapshots[voce.Id]);
        string atteso = Local.Hash(JsonSerializer.Serialize(new[] { "drop", dati.Name, "Test", test, "6.1" }, Local.Json));
        Verifica(progetto.Id == atteso, "Identità del progetto sintetico inattesa");
        string id = Local.Hash(progetto.Id + "/" + A), altroId = Local.Hash(progetto.Id + "/" + B);
        string cartella = Path.Combine(Path.GetTempPath(), "ABTSimTest-" + test);
        string dischi = Path.Combine(Local.Root, "Disks");
        string prima = NuovoId();
        string iniziale = Firmware.Layer(id, prima);
        string dirA = Path.Combine(dischi, id), dirB = Path.Combine(dischi, altroId);
        Verifica(iniziale == Path.Combine(dirA, prima + ".qcow2") && id != altroId,
            "Percorso del disco di prova inatteso");
        foreach (string dir in new[] { Local.Root, dischi })
            if (Directory.Exists(dir)) ControllaCartella(dir);
        foreach (string dir in new[] { cartella, dirA, dirB })
            Verifica(!Path.Exists(dir), "Percorso di prova già esistente");

        string? precedente = Environment.GetEnvironmentVariable("ABTSIM_TEST_ID");
        try {
            Environment.SetEnvironmentVariable("ABTSIM_TEST_ID", test);
            using (var db = new RegistryStore(cartella)) {
                Firmware.CreateLayer(id, prima, modello);
                db.Save(new ManagerState {
                    Slots = { [id] = new Slot {
                        Project = Nome, Code = "AS_A", Model = modello, Pin = Riserva,
                        Generation = prima, FirmwareId = Firmware.Fingerprint(modello)
                    } }
                });
            }
            Esegui(cartella, progetto, id, dirB, iniziale);
        }
        finally {
            Environment.SetEnvironmentVariable("ABTSIM_TEST_ID", precedente);
            Pulisci(dirA, true);
            Pulisci(dirB, true);
            Pulisci(cartella, false);
        }
    }

    static void ControllaCartella(string dir) =>
        Verifica((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0, "Collegamento inatteso nella prova");

    // Solo file previsti nelle tre nuove cartelle, senza cancellazioni ricorsive.
    static void Pulisci(string dir, bool disco)
    {
        if (!Directory.Exists(dir)) return;
        ControllaCartella(dir);
        foreach (var file in Directory.EnumerateFiles(dir)) {
            string nome = Path.GetFileName(file);
            bool valido = disco
                ? Path.GetExtension(nome) == ".qcow2" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(nome), "N", out _)
                : nome is "manager.db" or "manager.db-journal" or "manager.db-wal" or "manager.db-shm"
                    or "salvata.abtsim" or "alterata.abtsim";
            Verifica(valido && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0,
                "File inatteso, pulizia interrotta");
            File.Delete(file);
        }
        Directory.Delete(dir);
    }

    static void Esegui(string temp, SimulationProject progetto, string id, string dirB, string iniziale)
    {
        var dialoghi = new Dialoghi();
        using var manager = new Manager(testing: true, archives: dialoghi);
        string archivio = Path.Combine(temp, "salvata.abtsim");
        string alterato = Path.Combine(temp, "alterata.abtsim");
        string originale = Local.FileHash(iniziale);

        JsonElement Richiedi(Request r)
        {
            var risposta = manager.Accept(r);
            Verifica(risposta.Ok, $"Errore {r.Op} · {risposta.Error}");
            return JsonSerializer.SerializeToElement(risposta.Data, Local.Json);
        }
        JsonElement Riga(string nodo) => Richiedi(new("status", progetto.Id, Snapshot: progetto))
            .GetProperty("stations").EnumerateArray().Single(r => r.GetProperty("id").GetString() == nodo);
        Request Comando(string op, string nodo = A) =>
            new(op, progetto.Id, nodo, Revision: Riga(nodo).GetProperty("revision").GetString(), Snapshot: progetto);
        void Annulla(string op)
        {
            var risposta = Richiedi(Comando(op));
            Verifica(risposta.GetProperty("cancelled").GetBoolean(), $"Annullamento {op} non rilevato");
        }
        void Rifiuta(Request r, string? motivo = null)
        {
            var risposta = manager.Accept(r);
            Verifica(!risposta.Ok && !string.IsNullOrEmpty(risposta.Error), $"Richiesta {r.Op} accettata per errore");
            if (motivo != null)
                Verifica(risposta.Error!.Contains(motivo, StringComparison.OrdinalIgnoreCase),
                    $"Motivo del rifiuto di {r.Op} inatteso · {risposta.Error}");
        }
        string? Controlla(bool presente, bool confronta = true)
        {
            var r = Riga(A);
            Verifica(r.GetProperty("state").GetString() == "stopped" && r.GetProperty("pin").GetInt32() == Riserva,
                "Stato o riserva TAP cambiati");
            Verifica(r.GetProperty("canReset").GetBoolean() == presente &&
                r.GetProperty("canExport").GetBoolean() == presente && r.GetProperty("canImport").GetBoolean(),
                "Comandi disponibili incoerenti");
            using var db = new RegistryStore(temp);
            var slot = db.Read().Slots[id];
            Verifica(slot.Active == null && slot.Pin == Riserva && (slot.Generation != null) == presente &&
                (slot.FirmwareId != null) == presente, "Registro incoerente");
            string? file = slot.Generation is string g ? Firmware.Layer(id, g) : null;
            string cartella = Path.GetDirectoryName(iniziale)!;
            int n = Directory.Exists(cartella) ? Directory.GetFiles(cartella, "*.qcow2").Length : 0;
            Verifica(n == (presente ? 1 : 0) && (file == null || File.Exists(file) && (!confronta || Local.FileHash(file) == originale)),
                "Contenuto o numero di dischi inatteso");
            return file;
        }

        Controlla(true);
        Annulla("export");
        Annulla("import");
        dialoghi.FileScelto = archivio;
        Richiedi(Comando("export"));
        using (var zip = ZipFile.OpenRead(archivio)) {
            Verifica(zip.Entries.Count == 3, "Numero di voci inatteso");
            byte[] Leggi(string nome) {
                using var input = zip.GetEntry(nome)!.Open();
                using var bytes = new MemoryStream();
                input.CopyTo(bytes);
                return bytes.ToArray();
            }
            byte[] meta = Leggi("manifest.json"), disco = Leggi("disk.qcow2");
            using var manifest = JsonDocument.Parse(meta);
            var dati = manifest.RootElement;
            Verifica(dati.GetProperty("stationKey").GetString() == id &&
                dati.GetProperty("mac").GetString() == Firmware.Mac(id) &&
                dati.GetProperty("code").GetString() == "AS_A", "Metadati della AS errati");
            Verifica(Convert.ToHexString(SHA256.HashData(disco)) == originale, "Disco esportato alterato");
            string digest = System.Text.Encoding.ASCII.GetString(Leggi("sha256.txt"));
            Verifica(digest == Convert.ToHexString(SHA256.HashData(meta.Concat(disco).ToArray())),
                "SHA-256 del manifesto e del disco non valido");
        }
        string hashArchivio = Local.FileHash(archivio);
        Verifica(Controlla(true) == iniziale, "Esportazione distruttiva");
        Console.WriteLine("OK  Annullamento, esportazione e integrità del disco");

        Rifiuta(Comando("import", B), "altra AS");
        Verifica(!Riga(B).GetProperty("canExport").GetBoolean() && !Directory.Exists(dirB),
            "Creazione di dati per l'altra AS");
        File.Copy(archivio, alterato);
        using (var zip = ZipFile.Open(alterato, ZipArchiveMode.Update)) {
            using var disco = zip.GetEntry("disk.qcow2")!.Open();
            disco.Position = disco.Length - 1;
            int valore = disco.ReadByte();
            disco.Position--;
            disco.WriteByte((byte)(valore ^ 1));
        }
        dialoghi.FileScelto = alterato;
        dialoghi.Accetta = true;
        Rifiuta(Comando("import"), "SHA-256");
        Verifica(Controlla(true) == iniziale, "Dati sostituiti dopo il rifiuto");
        Console.WriteLine("OK  Rifiuto di altra AS e disco alterato con archivio ZIP leggibile");

        // Anche un archivio con digest coerente può essere incompatibile.
        void Incompatibile(Action<System.Text.Json.Nodes.JsonObject, byte[]> modifica, string errore)
        {
            using (var source = ZipFile.OpenRead(archivio))
            using (var output = File.Create(alterato))
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create)) {
                using var input = source.GetEntry("manifest.json")!.Open();
                var meta = System.Text.Json.Nodes.JsonNode.Parse(input)!.AsObject();
                using var disk = source.GetEntry("disk.qcow2")!.Open();
                using var memory = new MemoryStream();
                disk.CopyTo(memory);
                var bytes = memory.ToArray();
                modifica(meta, bytes);
                var json = JsonSerializer.SerializeToUtf8Bytes(meta, Local.Json);
                void Scrivi(string nome, byte[] dati) {
                    using var target = zip.CreateEntry(nome).Open();
                    target.Write(dati);
                }
                Scrivi("manifest.json", json);
                Scrivi("disk.qcow2", bytes);
                var hash = Convert.ToHexString(SHA256.HashData(json.Concat(bytes).ToArray()));
                Scrivi("sha256.txt", System.Text.Encoding.ASCII.GetBytes(hash));
            }
            Rifiuta(Comando("import"), errore);
            Verifica(Controlla(true) == iniziale && dialoghi.Conferme.Count == 0,
                "Sostituzione proposta per un archivio incompatibile");
        }
        Incompatibile((m, _) => m["model"] = "DIVERSO", "modello");
        Incompatibile((m, _) => m["firmwareId"] = new string('0', 64), "kernel");
        Incompatibile((_, disco) => {
            var offset = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(disco.AsSpan(8));
            disco[checked((int)offset)] ^= 1;
        }, "differenziale compatibile");
        Console.WriteLine("OK  Rifiuto di modello, firmware e riferimento alla base incompatibili anche con SHA-256 valido");

        dialoghi.FileScelto = archivio;
        using (File.Open(iniziale, FileMode.Open, FileAccess.Read, FileShare.Read))
            Rifiuta(Comando("reset"));
        Verifica(Controlla(true) == iniziale, "Registro cambiato dopo un errore di cancellazione");
        Console.WriteLine("OK  Ripristino su file bloccato, registro e disco conservati");

        var ripristina = Comando("reset");
        Richiedi(ripristina);
        Controlla(false);
        Rifiuta(Comando("export"));
        Rifiuta(Comando("reset"));
        Verifica(!File.Exists(iniziale), "Disco originale ancora presente");
        Console.WriteLine("OK  Ripristino senza ricreazione del disco, riserva TAP conservata");

        Richiedi(Comando("import"));
        string importato = Controlla(true)!;
        Verifica(importato != iniziale, "Identificatore del disco riutilizzato");
        Rifiuta(ripristina, "Stato della AS cambiato");
        dialoghi.Accetta = false;
        dialoghi.Conferme.Clear();
        Annulla("import");
        Verifica(dialoghi.Conferme.SequenceEqual([true]) && Controlla(true) == importato,
            "Annullamento della sostituzione ignorato");
        Console.WriteLine("OK  Importazione a disco assente, revisione obsoleta e annullamento della sostituzione");

        dialoghi.Accetta = true;
        Richiedi(Comando("import"));
        Verifica(dialoghi.Conferme.SequenceEqual([true, true]) && Controlla(true) != importato &&
            !File.Exists(importato) && Local.FileHash(archivio) == hashArchivio, "Sostituzione non verificata");
        Console.WriteLine("OK  Sostituzione confermata, archivio di origine invariato");

        string daEliminare = Controlla(true)!;
        Richiedi(Comando("reset"));
        Controlla(false);
        Verifica(TapDevices.Tentativi == 0 && Riga(A).GetProperty("canStart").GetBoolean(),
            "Tentativo di creazione TAP prematuro o Avvia indisponibile");
        Rifiuta(Comando("start"), "Interruzione prima della TAP " + Riserva);
        string nuovo = Controlla(true, confronta: false)!;
        Verifica(TapDevices.Tentativi == 1 && nuovo != daEliminare && !File.Exists(daEliminare),
            "Avvia non ha preparato un nuovo disco prima di richiedere la TAP");
        Rifiuta(Comando("start"), "Interruzione prima della TAP " + Riserva);
        Verifica(TapDevices.Tentativi == 2 && Controlla(true, confronta: false) == nuovo,
            "Disco ricreato durante un secondo avvio");
        Console.WriteLine("OK  Primo Avvia dopo Ripristina crea il disco e il successivo lo riusa, rete simulata");
    }
}
