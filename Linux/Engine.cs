using System.Text;
using System.Text.Json;

namespace AbtSim;

// Il registro conserva l'identità delle AS gestite da processi indipendenti.
// Nessuna chiave di immagine viene salvata insieme alla sessione.
internal sealed partial class Engine : IDisposable
{
    const int Protocol = 3;
    readonly BacnetMonitor bacnet = new();
    BridgeInfo network = new("br-abt",[],"","In attesa del bridge.",true);
    sealed record Slot(string Code, string Project, string Model, int? Pin, string? Firmware, VmLease? Lease=null,string? DiskRoot=null);
    sealed record Tap(int Number, string Name, string Status, string? Reason,
        string? Owner, string? Project, bool Fixed, string Revision);

    readonly object gate = new();
    readonly Dictionary<string, Slot> slots;
    readonly Dictionary<string, VmControl> active = new();
    readonly Dictionary<string, string> changes = new();
    static string registry => Path.Combine(Local.Root, "stations.json");
    readonly RemoteProjectCache shared;
    static string disks => Path.Combine(Local.Root, "Disks");
    string storageRevision=NewRevision();
    string[] models = [];
    string firmware = "", imageId = "", key = "", keyRevision = NewRevision();
    string? keyIssue;
    bool closed;

    static string NewRevision() => Guid.NewGuid().ToString("N");
    static string Name(int n) => TapPool.Name(n);
    string Disk(string id) => DataPaths.Disk(id,slots.GetValueOrDefault(id)?.DiskRoot);

    internal Engine()
    {
        DataPaths.VerifyCurrent();
        Directory.CreateDirectory(disks);
        shared = new(() => {
            var path=Path.Combine(Local.Root,"remote-project.json");
            return File.Exists(path) && new FileInfo(path).LinkTarget == null
                ? JsonSerializer.Deserialize<RemoteProjectCopy>(File.ReadAllBytes(path), Local.Json) : null;
            },
            copy => {
                var path=Path.Combine(Local.Root,"remote-project.json");
                if (copy == null) { File.Delete(path); return; }
                string tmp = path + "." + NewRevision();
                try {
                    using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                        JsonSerializer.Serialize(file, copy, Local.Json);
                        file.Flush(true);
                    }
                    File.Move(tmp, path, true);
                } finally { File.Delete(tmp); }
            });
        slots = File.Exists(registry)
            ? JsonSerializer.Deserialize<Dictionary<string,Slot>>(File.ReadAllBytes(registry), Local.Json)
              ?? throw new OperatorError("Registro AS non valido.")
            : new();
        var pins = new HashSet<int>();
        foreach (var (id, slot) in slots) {
            Local.Require(id.Length == 64 && id.All(char.IsAsciiHexDigit) && slot != null &&
                (slot.Pin == null || slot.Pin is >= 1 and <= TapPool.Maximum && pins.Add(slot.Pin.Value)) &&
                (slot.Lease==null || slot.Lease.Tap is >= 1 and <= TapPool.Maximum &&
                    (slot.Pin==slot.Lease.Tap || slot.Pin==null && pins.Add(slot.Lease.Tap)) &&
                    slot.Firmware!=null && slot.Lease.Station!=null && Guid.TryParseExact(slot.Lease.Token,"N",out _)),
                "Registro AS non valido o associazione TAP duplicata.");
            if(slot!.Lease is { } lease)active.Add(id,new VmControl(id,lease));
        }
        ReloadRuntime();
        Reap();
    }

    void ReloadRuntime()
    {
        key = "";
        keyIssue = null;
        keyRevision = NewRevision();
        imageId = firmware = "";
        models = [];
        var installed = RuntimeStore.Models();
        if (installed.Length == 0) return;
        imageId = RuntimeStore.BaseHash;
        firmware = Local.Hash(imageId + "/" + Local.FileHash(RuntimeStore.Kernel));
        models = installed;
        // L'errore blocca solo i nuovi avvii. Le sessioni esistenti restano gestibili.
        try { key = SimulatorVault.Load(imageId); }
        catch (Exception) {
            keyIssue = "Chiave salvata illeggibile. Verificare la configurazione dell’Helper o reinserire la chiave.";
        }
    }

    void Save(string id, Slot slot)
    {
        var next = new Dictionary<string,Slot>(slots);
        if (slot.Pin == null && slot.Firmware == null) next.Remove(id);
        else next[id] = slot;
        PrivateSettings.Save(registry,next);
        if (next.ContainsKey(id)) slots[id] = slot;
        else slots.Remove(id);
        changes[id] = NewRevision();
    }

    // Il rilascio avviene soltanto dopo l'uscita di QEMU, anche per arresti
    // imprevisti. La prenotazione permanente rimane in slots.
    void Reap()
    {
        if(active.Count==0)return;
        // Il timeout di un controllore non si somma a quello delle altre AS.
        if(active.Count==1)active.Values.First().Refresh();
        else Parallel.ForEach(active.Values, vm=>vm.Refresh());
        foreach (var (id, vm) in active.ToArray()) {
            if(vm.State=="stopped")Release(id,vm);
        }
    }

    void Release(string id,VmControl vm)
    {
        bacnet.Forget(id);
        var slot=slots[id];
        Save(id,slot with {Lease=null,Firmware=vm.Creating&&!File.Exists(Disk(id))?null:slot.Firmware});
        active.Remove(id);
    }

    internal object Health()
    {
        lock(gate){
            Reap();
            return new {version=typeof(Engine).Assembly.GetName().Version!.ToString(3),
                running=active.Values.Count(vm=>vm.State=="running"),paused=active.Values.Count(vm=>vm.State=="paused"),
                unreachable=active.Values.Count(vm=>vm.Issue!=null)};
        }
    }

    internal void PrepareUpdate(int? protocol)
    {
        lock(gate){
            Reap();
            Local.Require(active.Count==0 || protocol==VmControl.Protocol && active.Values.All(vm=>vm.Issue==null),
                "Aggiornamento sospeso. Verificare la raggiungibilità e la compatibilità dei controllori delle AS.");
        }
    }

    internal void ClearRemote()
    {
        lock (gate) shared.Clear();
    }

    internal void CheckIdle()
    {
        lock (gate) {
            Local.Require(!closed, "Helper in chiusura.");
            Reap();
            Local.Require(active.Count == 0, "Fermare prima tutte le VM.");
        }
    }

    internal void ImportRuntime(string path)
    {
        lock (gate) {
            CheckIdle();
            RuntimeStore.Import(path,slots.Values.Any(s=>s.Firmware!=null));
            ReloadRuntime();
        }
    }

    // L'Helper non dispone di privilegi per spostare interfacce.
    string? CheckTap(string name, bool owned)
    {
        if(network.Issue!=null)return network.Issue;
        string path = "/sys/class/net/" + name;
        if (!Directory.Exists(path)) return "TAP mancante";
        try {
            string Read(string field) => File.ReadAllText(Path.Combine(path, field)).Trim();
            if (Read("ifalias")!="abt-sim" || !VmHost.IsTapOwner(Read("owner")) ||
                (Convert.ToInt32(Read("tun_flags"), 16) & 2) == 0 ||
                Read("master/ifindex") != File.ReadAllText($"/sys/class/net/{network.DeviceId}/ifindex").Trim())
                return "TAP esterna al bridge " + network.DeviceId;
            if ((Convert.ToInt32(Read("flags"), 16) & 1) == 0)
                return "TAP disabilitata";
            if (!owned && Read("carrier") != "0") return "TAP già occupata";
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException) {
            return "Impossibile verificare la TAP";
        }
    }

    Tap[] Inventory()
    {
        var running=active.ToDictionary(x=>x.Value.Tap);
        var pins=slots.Values.Where(s=>s.Pin!=null).ToDictionary(s=>s.Pin!.Value);
        var numbers=(network.TapNumbers??[]).ToHashSet();
        return numbers.Concat(running.Keys).Concat(pins.Keys).Distinct().Order().Select(n => {
            var pair = running.GetValueOrDefault(n);
            var slot = pair.Value != null ? slots[pair.Key] : pins.GetValueOrDefault(n);
            string name = Name(n);
            var reason = pair.Value?.Issue ?? CheckTap(name, pair.Value != null);
            if(reason==null && !numbers.Contains(n))reason="TAP non gestita dal Manager.";
            string status = reason != null ? (reason == "TAP mancante" ? "missing" : "blocked")
                : pair.Value == null ? (slot == null ? "free" : "reserved")
                : pair.Value.State switch { "running"=>"used", "paused"=>"paused", _=>"blocked" };
            return new Tap(n, name, status, reason, slot?.Code, slot?.Project, slot?.Pin == n,
                Local.Hash($"{name}|{status}|{slot?.Code}|{slot?.Project}|{network.Revision}"));
        }).ToArray();
    }

    static int NextTap(Tap[] taps)
    {
        int next=TapPool.Next(taps.Select(t=>t.Number),name=>Directory.Exists("/sys/class/net/"+name));
        Local.Require(next!=0,"Numerazione TAP esaurita.");
        return next;
    }

    void ChangeTap(string op,int number)
    {
        Local.Require(network.Issue==null && network.TapNumbers!=null,network.Issue??"Aggiornare il servizio del bridge.");
        network=BridgeControl.Query(new(op,network.DeviceId,Revision:network.Revision,Number:number));
    }

    int AcquireTap(Tap[] taps,int? pin)
    {
        var desired=pin is int n?taps.Single(t=>t.Number==n):taps.FirstOrDefault(t=>t.Status=="free");
        int number=desired?.Number??NextTap(taps);
        if(desired==null || desired.Status=="missing")ChangeTap("createTap",number);
        var ready=Inventory().SingleOrDefault(t=>t.Number==number);
        Local.Require(ready?.Status==(pin==null?"free":"reserved"),ready?.Reason??"TAP non disponibile.");
        // Non creare una prenotazione di avvio se systemd non è in grado di controllare la VM.
        if(!VmHost.Ready(number)){
            ChangeTap("syncTap",number);
            Local.Require(VmHost.Ready(number),"Canale di controllo assente. Verificare abt-vm-pool.path.");
        }
        return number;
    }

    string Revision(string id, Station s, string state) =>
        Local.Hash($"{id}|{s.Model}|{s.Ip}|{s.Instance}|{s.UdpPort}|{state}|{changes.GetValueOrDefault(id)}|{keyRevision}|{network.Revision}");

    string? Reason(SimulationProject project, Station station, string id, Tap[] taps)
    {
        if (active.TryGetValue(id, out var vm)) return taps.Single(t=>t.Number==vm.Tap).Reason;
        if (project.Id == SimulationProject.Sessions) return "Solo rimozione della riserva";
        if (project.Version.StartsWith("5.")) return "Convertire il progetto in ABT Site.";
        if (models.Length == 0) return "Importare il simulatore Siemens.";
        if (!models.Contains(station.Model, StringComparer.OrdinalIgnoreCase)) return "Modello non disponibile.";
        var slot = slots.GetValueOrDefault(id);
        if (slot?.Firmware != null && (slot.Firmware != firmware ||
            !string.Equals(slot.Model, station.Model, StringComparison.OrdinalIgnoreCase)))
            return "Base, kernel o modello incompatibili con il disco della AS.";
        bool exists = File.Exists(Disk(id));
        if (slot?.Firmware == null && exists) return "Disco privo di associazione verificabile.";
        if (slot?.Firmware != null && !exists) return "Disco AS assente. Recuperarlo o usare Ripristina.";
        if (key.Length == 0) return keyIssue ?? "Chiave della base mancante.";
        if (network.Issue != null) return network.Issue;
        if (network.Owns(station.Ip)) return "IP di progetto già assegnato al bridge.";
        if (active.Values.Any(x => (station.Ip != null && x.Station.Ip == station.Ip) ||
            (station.Instance != null && x.Station.Instance == station.Instance)))
            return "IP o istanza BACnet già in uso sulla rete di simulazione.";
        if (slot?.Pin is int n) {
            var bound=taps.Single(t=>t.Number==n);
            return bound.Status=="missing"?null:bound.Reason;
        }
        return taps.Any(t=>t.Status=="free") || taps.Length<TapPool.Maximum ? null : "Numerazione TAP esaurita.";
    }

    object Status(SimulationProject? project, Tap[] taps, bool remote, string? viewId = null)
    {
        bool available = models.Length != 0, configured = available && key.Length != 0;
        bool recovery = project?.Id == SimulationProject.Sessions;
        List<Station> stations = project?.Stations ?? [];
        var rows = stations.Select(s => {
            string id = project!.StationKey(s,slots.ContainsKey);
            var vm = active.GetValueOrDefault(id);
            var slot = slots.GetValueOrDefault(id);
            string state = vm?.State ?? "stopped";
            string? reason = Reason(project, s, id, taps);
            bool editable=!recovery && vm==null && slot?.Lease==null && !project.Version.StartsWith("5.");
            bool hasDisk=File.Exists(Disk(id));
            bool supported=models.Contains(s.Model,StringComparer.OrdinalIgnoreCase);
            var lamp=bacnet.Read(id,state,slot?.Lease?.Token,
                vm!=null && taps.Single(t=>t.Number==vm.Tap).Reason==null ? Name(vm.Tap) : null,
                network.DeviceId,vm?.Station??s);
            return new {
                s.Id, s.Code, s.Description, s.Model, s.Instance, s.Ip, state, reason,
                pin=slot?.Pin, tap=vm?.Tap, link=vm == null ? null : Name(vm.Tap), pid=vm?.Pid,
                mac=SimulationProject.VmMac(id).ToUpperInvariant(), currentIp=lamp.CurrentIp, serialNumber=lamp.SerialNumber,
                bacnet=lamp.State, bacnetDetail=lamp.Detail,
                revision=Revision(id, s, state), forceStop=vm?.ForceStop==true, recovery, npcap=false, mode="tap",
                canStart=vm == null && reason == null,
                canReset=!recovery && vm == null && slot?.Firmware != null,
                hasDisk,
                canExport=editable && hasDisk && slot?.Firmware==firmware && supported &&
                    string.Equals(slot?.Model,s.Model,StringComparison.OrdinalIgnoreCase),
                canImport=editable && configured && supported && (!hasDisk || slot?.Firmware!=null)
            };
        }).ToArray();
        var image = new {id=imageId, name=Path.GetFileName(RuntimeStore.BaseDisk), available, configured, revision=keyRevision, issue=keyIssue};
        var installed = models.Select(model => new {model, required=true, configured, bootTested=false}).ToArray();
        var storage = new {path=Local.Root, defaultPath=Local.Profile, revision=storageRevision, busy=active.Count != 0};
        if (remote) shared.Publish(project);
        return new {platform="linux",stationTransfer=true,tapManagement=network.TapNumbers!=null,projectId=viewId ?? project?.Id, hasSessions=recovery || active.Count != 0 || slots.Values.Any(s=>s.Pin != null),
            stations=rows, taps, models=installed, image, storage, network, remoteProject=remote ? null : shared.Description()};
    }

    internal Answer Execute(Request req, bool remote = false) => Execute(req,remote,null);

    // Il percorso temporaneo è creato dal trasporto sul PC dell'Helper.
    // Non è mai letto da Request.Value, dal manifesto o dalla GUI.
    internal Answer TransferStation(Request req,string path,bool remote=false) =>
        req.Op is "import" or "export" && Path.IsPathFullyQualified(path)
        ? Execute(req,remote,path) : new(false,null,"Trasferimento AS non valido.",400);

    Answer Execute(Request req, bool remote, string? transferPath)
    {
        if (req.Protocol != 0 && req.Protocol != Protocol)
            return new(false,null,"Versione del protocollo incompatibile.",409);
        if (req.Op == "hello") return new(true,new {protocol=Protocol});
        if ((remote || req.Protocol != 0) && req.Op is "keySet" or "keyClear")
            return new(false,null,"Chiave configurabile solo dalla GUI locale.",403);
        if (!Monitor.TryEnter(gate, 500)) return new(false,null,"Helper occupato. Riprovare.",409);
        try {
            Local.Require(!closed, "Helper in chiusura.");
            Reap();
            return new(true, Dispatch(req, remote, transferPath));
        }
        catch (OperatorError e) { return new(false,null,e.Message,400); }
        catch (Exception e) { return new(false,null,Local.Error(e),500); }
        finally { Monitor.Exit(gate); }
    }

    object? Dispatch(Request req, bool remote,string? transferPath)
    {
        if(req.Op=="helperFolder"){
            Local.Require(!remote && req.Protocol==0 && req.Revision==storageRevision,
                "Aggiorna la vista nella GUI locale prima di cambiare cartella.");
            CheckIdle();
            ChangeRoot(req);
            return new {path=Local.Root,revision=storageRevision};
        }
        if(req.Op=="network"){
            Local.Require(req.Mode is "bridge" or "addressAdd" or "addressRemove","Modalità di rete non disponibile su Linux.");
            if(req.Mode=="bridge")CheckIdle();
            if(req.Mode=="addressAdd"){
                string? address=req.Value?.Split('/')[0];
                Local.Require(!active.Values.Any(vm=>vm.Station.Ip==address),"Questo IPv4 appartiene a una AS attiva.");
            }
            network=BridgeControl.Query(new(req.Mode!,req.DeviceId,req.Value,req.Revision));
            foreach(var session in active.Keys)bacnet.Forget(session);
            return new {network.Revision};
        }
        if(req.Op is "createTap" or "removeTap"){
            network=BridgeControl.Query();
            var pool=Inventory();
            if(req.Op=="createTap")ChangeTap(req.Op,NextTap(pool));
            else {
                var tap=pool.SingleOrDefault(t=>t.Number==req.Number);
                Local.Require(tap?.Status=="free","TAP in uso, riservata o non gestita.");
                Local.Require(tap!.Revision==req.Revision,"La TAP è cambiata. Aggiornare l’elenco.");
                ChangeTap(req.Op,tap.Number);
            }
            return null;
        }
        if(req.Op is "status" or "start" or "pin" or "reset"){
            network=BridgeControl.Query();
            if(active.Count!=0)network=network with{Busy=true};
        }
        string? viewId = null;
        if (SimulationProject.IsRemote(req.ProjectId)) {
            Local.Require(!remote && req.Snapshot == null, "Questa vista è disponibile solo nella GUI locale.");
            var view = shared.Current;
            if (view == null || req.ProjectId != view.Id) {
                Local.Require(req.Op == "status", "Progetto remoto cambiato. Selezionalo di nuovo.");
                return Status(null, Inventory(), false, SimulationProject.Unavailable);
            }
            viewId = view.Id;
            req = req with {ProjectId=view.Project.Id, Snapshot=view.Project};
        }
        if (req.Op is "keySet" or "keyClear") {
            Local.Require(models.Length != 0 && req.ImageId == imageId && req.Revision == keyRevision,
                "Base o configurazione cambiata. Aggiornare la vista.");
            string value = req.Op == "keyClear" ? "" : req.Value ?? throw new OperatorError("Valore assente.");
            Local.Require(value.Length == 0 || (!string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
                && Encoding.UTF8.GetByteCount(value) <= 2560), "Valore non valido.");
            try { SimulatorVault.Save(imageId, value); }
            catch (Exception) {
                throw new OperatorError("Impossibile aggiornare la chiave salvata. Verificare il servizio e i permessi dell’Helper.");
            }
            key = value;
            keyIssue = null;
            keyRevision = NewRevision();
            return new {revision=keyRevision};
        }
        SimulationProject? project = req.Snapshot;
        if (req.ProjectId == SimulationProject.Sessions) {
            Local.Require(project == null && (req.Op is "status" or "stop" or "pause" or "resume" or "restart" ||
                (req.Op == "pin" && req.Number == null && req.Mode == null)), "Selezionare il progetto originale.");
            var rows = slots.Where(x => x.Value.Pin != null || active.ContainsKey(x.Key)).Select(x => {
                var s = active.GetValueOrDefault(x.Key)?.Station;
                return new Station(x.Key, x.Value.Code + " · " + x.Value.Project, x.Value.Model, s?.Instance, s?.Ip, null, s?.UdpPort);
            }).ToList();
            project = new(SimulationProject.Sessions, "Sessioni e riserve", "", rows);
        }
        else if (project == null) {
            Local.Require(req.Op == "status" && req.ProjectId == null, "Scegliere un progetto.");
            return Status(null, Inventory(), remote);
        }
        else project.Validate(req.ProjectId);

        if (req.Op == "status") return Status(project, Inventory(), remote, viewId);
        var station = project.Stations.SingleOrDefault(s => s.Id == req.StationId) ?? throw new OperatorError("AS non identificata.");
        string id = project.StationKey(station,slots.ContainsKey);
        var vm = active.GetValueOrDefault(id);
        string state = vm?.State ?? "stopped";
        Local.Require(req.Revision == Revision(id, station, state), "Stato della AS cambiato. Aggiornare la vista.");
        if (vm != null) {
            Local.Require(req.Op switch {
                "pause"=>state=="running", "resume"=>state=="paused",
                "restart"=>state is "running" or "paused", "stop"=>true, _=>false
            },"Comando non disponibile con la AS attiva.");
            try{
                bool force=req.Op=="stop" && req.Force;
                if(force)Local.Require(vm.ForceStop,"La chiusura forzata richiede un precedente tentativo di arresto.");
                vm.Act(force?"forceStop":req.Op);
                bacnet.Forget(id);
                if(vm.State=="stopped")Release(id,vm);
            }finally{changes[id]=NewRevision();}
            return null;
        }

        var slot = slots.GetValueOrDefault(id) ?? new Slot(station.Code, project.Name, station.Model, null, null);
        switch (req.Op) {
            case "import" or "export" when transferPath!=null:
                TransferDisk(req,transferPath,id,slot,station,project);
                break;
            case "pin":
                Local.Require(req.Mode is null or "tap", "Associazione non valida.");
                if (req.Number is int n && slot.Pin != n)
                    Local.Require(Inventory().Any(t=>t.Number==n && t.Status=="free"), "TAP non disponibile.");
                Save(id, slot with {Pin=req.Number});
                break;
            case "reset":
                Local.Require(slot.Firmware != null, "Nessun disco da ripristinare.");
                File.Delete(Disk(id));
                Save(id, slot with {Firmware=null,DiskRoot=null});
                break;
            case "start":
                var taps = Inventory();
                if (Reason(project, station, id, taps) is string why) throw new OperatorError(why);
                string model = station.Model.ToUpperInvariant();
                string mac = SimulationProject.VmMac(id);
                Local.Require(!active.Keys.Any(x => SimulationProject.VmMac(x) == mac), "MAC già in uso.");
                int tap = AcquireTap(taps,slot.Pin);
                var lease=new VmLease(tap,NewRevision(),station,slot.Firmware==null);
                Save(id,new Slot(station.Code, project.Name, model, slot.Pin, firmware,lease,slot.DiskRoot));
                var control=new VmControl(id,lease);
                active.Add(id,control);
                try {
                    control.Act("start",model,key);
                }
                catch {
                    control.Refresh();
                    if(control.State=="stopped")Release(id,control);
                    throw;
                }
                break;
            default: throw new OperatorError("Comando non disponibile.");
        }
        return null;
    }

    public void Dispose()
    {
        lock (gate) {
            closed = true;
            bacnet.Dispose();
            key = "";
            // Il solo comando Ferma termina una AS. I controllori mantengono
            // le socket QMP quando questo processo viene sostituito.
            active.Clear();
        }
    }
}
