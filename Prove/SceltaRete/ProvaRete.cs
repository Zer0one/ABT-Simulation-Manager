// Da PowerShell nella cartella del Manager, con SDK .NET 8 per Windows
// dotnet run --project .\Prove\SceltaRete\SceltaRete.csproj -c Release
// Le sole richieste ammesse sono status, network e pin. Nessuna AS viene avviata.
using System.Diagnostics;
using System.Text.Json;

namespace AbtSim;

// Il progetto esclude TapDevices.cs per evitare accessi al driver e richieste UAC.
internal sealed record TapDevice(int Number, string Name, string Guid, string Status, string? Reason);
internal static class TapDevices
{
    internal const string InUse = "Occupata";
    internal const string Id = "37ce5c5a-d835-4858-a243-d72c984e1e17";
    internal static List<TapDevice> Scan() => [new(1, "ABTSimTAP01", Id, "free", null)];
    internal static TapDevice Create(int number) => throw new NotSupportedException();
    internal static void Remove(int number, string guid) => throw new NotSupportedException();
    internal static int RunElevated(string[] args) => throw new NotSupportedException();
}

internal static class ProvaRete
{
    const string A = "Dev_A", B = "Dev_B", C = "Dev_C";
    const string Tap = "tap", Npcap = "npcap";
    static readonly LanDevice Uno = new("5eb56f16-8a11-48b2-a2bb-a14e15d96096",
        "Ethernet A", "192.0.2.10/24", true, "020000000011");
    static readonly LanDevice Due = new("3762816d-e718-4c48-811d-a8386b8d5871",
        "Ethernet B", "192.0.2.11/24", true, "020000000012");

    sealed class Banco
    {
        public LanDevice[] Schede = [Uno, Due];
        public bool Driver = true;
        public NetworkOptions Leggi(ManagerState stato)
        {
            var scheda = Schede.SingleOrDefault(x => x.Id == stato.NetworkDevice);
            var modo = stato.DefaultNpcap ? Npcap : Tap;
            string? errore = scheda == null ? "Scheda assente" : !scheda.Up ? "Scheda scollegata"
                : !Driver ? "Driver assente" : null;
            var rev = Local.Hash($"{modo}|{stato.NetworkDevice}|{errore}");
            return new(modo, stato.NetworkDevice, scheda?.Name ?? stato.NetworkName, Schede, rev, errore);
        }
    }

    static void Verifica(bool ok, string motivo)
    {
        if (!ok) throw new InvalidOperationException(motivo);
    }

    sealed class Vista(SimulationProject progetto, Banco banco) : IDisposable
    {
        readonly Manager manager = new(testing: true, readNetwork: banco.Leggi);
        public void Dispose() => manager.Dispose();
        public JsonElement Invia(Request richiesta, bool rifiuto = false)
        {
            Verifica(richiesta.Op is "status" or "network" or "pin", "Comando non ammesso nella prova");
            var esito = manager.Accept(richiesta);
            if (rifiuto)
                Verifica(!esito.Ok && esito.Status == 400 && !string.IsNullOrEmpty(esito.Error),
                    $"Richiesta {richiesta.Op} non rifiutata come previsto");
            else
                Verifica(esito.Ok, $"Errore {richiesta.Op} · {esito.Error}");
            return JsonSerializer.SerializeToElement(esito.Data, Local.Json);
        }
        public JsonElement Stato(string? origine = null) =>
            Invia(new("status", origine ?? progetto.Id, Snapshot: origine == "sessions" ? null : progetto));
        public JsonElement Rete => Stato().GetProperty("network");
        public JsonElement Riga(string nodo, string? origine = null) =>
            Stato(origine).GetProperty("stations").EnumerateArray().Single(r => Testo(r, "id") == nodo);
        public Request Imposta(string modo, string? id) =>
            new("network", Mode: modo, DeviceId: id, Revision: Testo(Rete, "revision"));
        public Request Associa(string nodo, int? numero = null, string? modo = null, string? origine = null) =>
            new("pin", origine ?? progetto.Id, nodo, numero, Mode: modo,
                Revision: Testo(Riga(nodo, origine), "revision"), Snapshot: origine == "sessions" ? null : progetto);
        public void Controlla(string nodo, string modo, int? pin = null, bool fisso = false)
        {
            var riga = Riga(nodo);
            Verifica(Testo(riga, "mode") == modo && riga.GetProperty("npcap").GetBoolean() == fisso &&
                riga.GetProperty("pin").Deserialize<int?>() == pin, $"Associazione errata per {nodo}");
            if (modo == Npcap && Testo(Rete, "issue") != null)
                Verifica(!riga.GetProperty("canStart").GetBoolean(), "Avvio disponibile con rete non valida");
        }
        public void Riserva(string? codice)
        {
            var tap = Stato().GetProperty("taps").EnumerateArray().Single();
            Verifica(Testo(tap, "status") == (codice == null ? "free" : "reserved") &&
                Testo(tap, "owner") == codice && tap.GetProperty("fixed").GetBoolean() == (codice != null),
                "Riserva TAP incoerente");
        }
    }

    static string? Testo(JsonElement elemento, string campo) => elemento.GetProperty(campo).GetString();

    [STAThread]
    public static int Main()
    {
        try {
            Inventario();
            var uid = Guid.NewGuid().ToString("N");
            var temp = Path.Combine(Path.GetTempPath(), "ABTSimTest-" + uid);
            Verifica(!Path.Exists(temp), "Cartella di prova già presente");
            var prima = Environment.GetEnvironmentVariable("ABTSIM_TEST_ID");
            try {
                Environment.SetEnvironmentVariable("ABTSIM_TEST_ID", uid);
                Prova(temp, uid);
            }
            finally {
                Environment.SetEnvironmentVariable("ABTSIM_TEST_ID", prima);
                Pulisci(temp);
            }
            Console.WriteLine("OK  Database temporaneo rimosso");
            return 0;
        }
        catch (Exception e) {
            Console.Error.WriteLine(e is InvalidOperationException ? e.Message : Local.Error(e));
            return 1;
        }
    }

    // Verifica separata e passiva. Nessun dispositivo deve essere disponibile per forza.
    static void Inventario()
    {
        var rete = NetworkOptions.Read(new ManagerState());
        Verifica(rete.Mode == Tap && rete.DeviceId == null && rete.Issue != null,
            "Selezione implicita di una scheda Windows");
        Verifica(rete.Devices.Select(x => x.Id).Distinct().Count() == rete.Devices.Length &&
            rete.Devices.All(x => Guid.TryParse(x.Id, out _) && x.Mac.Length == 12 && x.Mac.All(Uri.IsHexDigit)),
            "Identità di rete mancante o duplicata");
        var assente = NetworkOptions.Read(new ManagerState { DefaultNpcap = true,
            NetworkDevice = Guid.NewGuid().ToString("D"), NetworkName = "Assente" });
        Verifica(assente.Issue != null && assente.DeviceName == "Assente", "Scheda mancante non segnalata");
        if (rete.Devices.FirstOrDefault(x => x.Up) is LanDevice nic) {
            var selezione = NetworkOptions.Read(new ManagerState { DefaultNpcap = true, NetworkDevice = nic.Id });
            var problema = WindowsPcap.Availability(nic.Id);
            Verifica(selezione.DeviceId == nic.Id && selezione.Mode == Npcap &&
                (problema == null || selezione.Issue?.Contains(problema) == true), "Diagnostica Npcap incoerente");
            Console.WriteLine("OK  Inventario Windows e stato del driver Npcap verificati in sola lettura");
        }
        else Console.WriteLine("OK  Inventario Windows senza Ethernet attiva, verifica con schede simulate");
    }

    static void Prova(string temp, string uid)
    {
        var dati = new DirectoryDrop("Prova-" + uid, [new DroppedProject("Banco", uid, "6.1", "Simulazione", [
            new Station(A, "AS_A", "PXC7.E400L", 101, "192.0.2.1"),
            new Station(B, "AS_B", "PXC7.E400L", 102, "192.0.2.2"),
            new Station(C, "AS_C", "PXC7.E400L", 103, "192.0.2.3")
        ])], 0);
        var catalogo = ProjectCatalog.FromDrop(JsonSerializer.Serialize(dati, Local.Json));
        var voce = catalogo.Items.Single();
        var progetto = new SimulationProject(voce.Id, voce.Name, voce.Version, catalogo.Snapshots[voce.Id]);
        string Chiave(string nodo) => Local.Hash(progetto.Id + "/" + nodo);
        var banco = new Banco();

        using (var v = new Vista(progetto, banco)) {
            v.Controlla(A, Tap);
            v.Riserva(null);
            v.Invia(v.Imposta(Npcap, null), true);
            v.Invia(v.Imposta(Npcap, Guid.NewGuid().ToString("D")), true);
            v.Invia(v.Imposta("inesistente", Uno.Id), true);
            v.Invia(v.Associa(B, modo: Npcap), true);
            Verifica(Testo(v.Rete, "mode") == Tap && Testo(v.Rete, "deviceId") == null, "Default errato");
            var vecchiaRete = v.Imposta(Npcap, Due.Id);
            var vecchioPin = v.Associa(C, 1);
            v.Invia(v.Imposta(Tap, Uno.Id));
            v.Invia(vecchiaRete, true);
            v.Invia(vecchioPin, true);
            v.Invia(v.Associa(B, 1, Npcap), true);
            v.Invia(v.Associa(B, modo: Npcap));
            v.Controlla(B, Npcap, fisso: true);
            v.Controlla(C, Tap);
            v.Invia(v.Associa(A, 1));
            v.Invia(v.Associa(C, 1), true);
            v.Invia(v.Imposta(Npcap, Uno.Id));
            v.Riserva("AS_A");
            v.Controlla(A, Tap, pin: 1);
            v.Controlla(C, Npcap);
            Console.WriteLine("OK  Default, scheda obbligatoria, revisioni obsolete e priorità dei vincoli espliciti");
        }

        using (var v = new Vista(progetto, banco)) {
            Verifica(Testo(v.Rete, "mode") == Npcap && Testo(v.Rete, "deviceId") == Uno.Id &&
                Testo(v.Rete, "deviceName") == Uno.Name, "Configurazione persa al riavvio");
            v.Controlla(A, Tap, pin: 1);
            v.Controlla(B, Npcap, fisso: true);
            v.Controlla(C, Npcap);
            v.Invia(v.Associa(A));
            v.Riserva(null);
            v.Controlla(A, Npcap);
            v.Invia(v.Associa(C, 1));
            v.Invia(v.Associa(C, modo: Npcap));
            v.Riserva(null);
            v.Controlla(C, Npcap, fisso: true);
            Verifica(v.Rete.GetProperty("users").GetArrayLength() == 2, "Conteggio delle AS con Npcap fisso errato");
            v.Invia(v.Associa(Chiave(B), 1, origine: "sessions"), true);
            v.Invia(v.Associa(Chiave(B), origine: "sessions"));
            v.Invia(v.Imposta(Tap, Due.Id));
            v.Controlla(B, Tap);
            v.Controlla(C, Npcap, fisso: true);
            Verifica(v.Rete.GetProperty("users").GetArrayLength() == 1, "Associazione non rimossa dal recupero");
            Console.WriteLine("OK  Persistenza, rilascio TAP e rimozione dell’associazione Npcap da Sessioni e riserve");

            banco.Driver = false;
            v.Controlla(C, Npcap, fisso: true);
            v.Invia(v.Imposta(Npcap, Due.Id));
            v.Controlla(A, Npcap);
            Verifica(Testo(v.Rete, "issue") == "Driver assente", "Manca la segnalazione del driver assente");
            banco.Driver = true;
            banco.Schede = [Uno, Due with { Up = false }];
            v.Controlla(B, Npcap);
            banco.Schede = [];
            v.Controlla(A, Npcap);
            v.Invia(v.Associa(B, modo: Npcap), true);
            v.Invia(v.Imposta(Npcap, Due.Id), true);
            Verifica(Testo(v.Rete, "deviceName") == Due.Name, "Nome dell’interfaccia mancante perso");
            v.Invia(v.Imposta(Tap, Due.Id));
            v.Controlla(B, Tap);
            v.Controlla(C, Npcap, fisso: true);
            v.Invia(v.Associa(C));
            v.Controlla(C, Tap);
            v.Invia(v.Imposta(Tap, null));
            Verifica(Testo(v.Rete, "deviceName") == null, "Interfaccia residua dopo la rimozione");
            Console.WriteLine("OK  Driver mancante, scheda scollegata o rimossa, nessun passaggio implicito alla TAP");
        }

        // Il PID del test mantiene la sessione incerta. Worker zero impedisce
        // richieste IPC. Il monitor BACnet resta spento per entrambe le sessioni.
        banco.Schede = [Uno, Due];
        using (var processo = Process.GetCurrentProcess())
        using (var db = new RegistryStore(temp)) {
            var stato = db.Read();
            stato.DefaultNpcap = true;
            stato.NetworkDevice = Uno.Id;
            stato.NetworkName = Uno.Name;
            Session Sessione(bool npc) => new() {
                Worker = 0, Pid = processo.Id, Started = processo.StartTime.ToUniversalTime().Ticks,
                Npcap = npc, Tap = npc ? null : 1, DeviceId = npc ? Uno.Id : TapDevices.Id,
                NetworkName = npc ? Uno.Name : null
            };
            stato.Slots[Chiave(A)].Active = Sessione(true);
            stato.Slots[Chiave(B)].Active = Sessione(false);
            db.Save(stato);
        }
        using (var v = new Vista(progetto, banco)) {
            v.Controlla(B, Tap);
            Verifica(Testo(v.Riga(B), "link") == "ABTSimTAP01", "TAP effettiva non conservata");
            v.Invia(v.Imposta(Tap, Uno.Id));
            v.Controlla(A, Npcap);
            Verifica(Testo(v.Riga(A), "link") == Uno.Name, "Scheda effettiva non conservata");
            v.Controlla(C, Tap);
            v.Invia(v.Imposta(Tap, Due.Id), true);
            v.Invia(v.Imposta(Tap, null), true);
            v.Invia(v.Associa(A, 1), true);
            Verifica(Testo(v.Rete, "deviceId") == Uno.Id, "Scheda cambiata con sessione Npcap attiva");
            Console.WriteLine("OK  Sessioni già presenti conservate e cambio scheda impedito durante l’uso");
        }
    }

    static void Pulisci(string temp)
    {
        if (!Directory.Exists(temp)) return;
        Verifica((File.GetAttributes(temp) & FileAttributes.ReparsePoint) == 0, "Percorso di prova inatteso");
        foreach (var file in Directory.EnumerateFiles(temp)) {
            Verifica((Path.GetFileName(file) is "manager.db" or "manager.db-journal" or "manager.db-wal" or "manager.db-shm")
                && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0, "File di prova inatteso");
            File.Delete(file);
        }
        Directory.Delete(temp);
    }
}
