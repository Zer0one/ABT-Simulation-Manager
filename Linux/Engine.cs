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
    sealed record Slot(string Code, string Project, string Model, int? Pin, string? Firmware, VmLease? Lease=null,
        string? DiskRoot=null, AutoStation? Restore=null, string? ProfileMode=null,
        bool? CacheOverride=null, bool? AffinityOverride=null, bool? FinCacheOverride=null)
    {
        internal bool Empty => Pin==null && Firmware==null && ProfileMode==null &&
            CacheOverride==null && AffinityOverride==null && FinCacheOverride==null;
    }
    sealed record Tap(int Number, string Name, string Status, string? Reason,
        string? Owner, string? Project, bool Fixed, string Revision);

    readonly object gate = new();
    readonly ProjectControl projectControl = new();
    readonly Dictionary<string, Slot> slots;
    readonly Dictionary<string, VmControl> active = new();
    readonly Dictionary<string, string> changes = new();
    // Indicizzato come il registro, anche per la vista Sessioni e riserve e
    // per i progetti provenienti dalla GUI remota. Non segue la connessione HTTP.
    readonly Dictionary<string,string> operations = new();
    readonly HashSet<string> refreshing = new();
    bool bridgeBusy;
    string? packWrite;
    string? priorPxcProfile;
    bool changingDefault;
    bool packBusy;
    // Include la finestra prima dell'assegnazione della TAP e prima che il
    // registro conosca un nuovo disco. Anche l'avvio automatico passa da qui.
    readonly Dictionary<string,string> pendingDisks = new();
    string packRevision=NewRevision(), pxcRevision=NewRevision();
    sealed class OperationBusy : Exception { }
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
        LoadQemu();
        LoadTuning();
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
                slot.ProfileMode is null or "pxc" or "siemens" &&
                slot.Lease?.Profile is null or "pxc" or "siemens" or "pxg3" &&
                (slot.Pin == null || slot.Pin is >= 1 and <= TapPool.Maximum && pins.Add(slot.Pin.Value)) &&
                (slot.Lease==null || slot.Lease.Tap is >= 1 and <= TapPool.Maximum &&
                    (slot.Pin==slot.Lease.Tap || slot.Pin==null && pins.Add(slot.Lease.Tap)) &&
                    slot.Firmware!=null && slot.Lease.Station!=null && Guid.TryParseExact(slot.Lease.Token,"N",out _)),
                "Registro AS non valido o associazione TAP duplicata.");
            if(slot!.Lease is { } lease)active.Add(id,new VmControl(id,lease));
        }
        ReloadRuntime();
        LoadAutoStart();
        Reap();
        QueueAutoStart();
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

    void Save(string id, Slot slot, string? moveFrom=null)
    {
        if(!autoEnabled || slot.Firmware==null)slot=slot with {Restore=null};
        var next = new Dictionary<string,Slot>(slots);
        if(moveFrom!=null)next.Remove(moveFrom);
        if (slot.Empty) next.Remove(id);
        else next[id] = slot;
        PrivateSettings.Save(registry,next);
        if(moveFrom!=null){
            slots.Remove(moveFrom);
            changes[moveFrom]=NewRevision();
        }
        if (next.ContainsKey(id)) slots[id] = slot;
        else slots.Remove(id);
        if(slot.Restore==null)autoIssues.Remove(id);
        changes[id] = NewRevision();
    }

    // Dispatch possiede gate una sola volta. Le attese esterne lavorano su
    // copie private. Modifiche al registro e pubblicazione restano atomiche.
    T Outside<T>(Func<T> work)
    {
        Monitor.Exit(gate);
        try { return work(); }
        finally { Monitor.Enter(gate); }
    }

    void Outside(Action work) => Outside(()=>{work();return true;});

    // Il servizio del bridge accetta una sola richiesta alla volta. Solo chi
    // deve allocare/modificare una TAP aspetta. Le letture usano nel frattempo
    // l'ultimo inventario, e i comandi QMP delle altre VM restano indipendenti.
    void WithBridge(Action work)
    {
        while(bridgeBusy && !closed)Monitor.Wait(gate);
        Local.Require(!closed,"Helper in chiusura.");
        bridgeBusy=true;
        try { work(); }
        finally { bridgeBusy=false; Monitor.PulseAll(gate); }
    }

    void RefreshBridge() => network=Outside(()=>BridgeControl.Query());

    // Il rilascio avviene soltanto dopo l'uscita di QEMU, anche per arresti
    // imprevisti. La prenotazione permanente rimane in slots.
    void Reap(bool concurrent=false)
    {
        if(active.Count==0)return;
        var probes=active.Where(x=>!operations.ContainsKey(x.Key) && !refreshing.Contains(x.Key))
            .Select(x=>(id:x.Key,prior:x.Value,next:new VmControl(x.Key,slots[x.Key].Lease!))).ToArray();
        if(probes.Length==0)return;
        foreach(var p in probes)refreshing.Add(p.id);
        try {
            void Poll(){
                if(probes.Length==1)probes[0].next.Refresh();
                else Parallel.ForEach(probes, p=>p.next.Refresh());
            }
            if(concurrent)Outside(Poll); else Poll();
            foreach(var (id,prior,next) in probes){
                // Una lettura già partita non può sovrascrivere l'esito di
                // un comando successivo, neppure dopo il riuso della TAP.
                if(operations.ContainsKey(id)||active.GetValueOrDefault(id)!=prior)continue;
                if(next.State=="stopped")Release(id,next);
                else active[id]=next;
            }
        } finally {
            foreach(var p in probes)refreshing.Remove(p.id);
            if(concurrent)Monitor.PulseAll(gate);
        }
    }

    void Release(string id,VmControl vm,bool voluntary=false)
    {
        bacnet.Forget(id);
        var slot=slots[id];
        Save(id,slot with {Lease=null,Restore=voluntary?null:slot.Restore,
            Firmware=vm.Creating&&!File.Exists(Disk(id))?null:slot.Firmware});
        active.Remove(id);
    }

    internal object Health()
    {
        lock(gate){
            Reap(concurrent:true);
            return new {version=typeof(Engine).Assembly.GetName().Version!.ToString(3),
                running=active.Values.Count(vm=>vm.State=="running"),paused=active.Values.Count(vm=>vm.State=="paused"),
                unreachable=active.Count(x=>x.Value.Issue!=null && !operations.ContainsKey(x.Key))};
        }
    }

    internal void PrepareUpdate(int? protocol)
    {
        lock(gate){
            RequireIdleOperations();
            Reap();
            Local.Require(active.Count==0 || protocol==VmControl.Protocol && active.Values.All(vm=>vm.Issue==null),
                "Aggiornamento sospeso. Verificare la raggiungibilità e la compatibilità dei controllori delle AS.");
        }
    }

    internal void ClearRemote()
    {
        lock (gate) shared.Clear();
    }

    void RequireIdleOperations()
    {
        Local.Require(operations.Count==0 && !bridgeBusy && refreshing.Count==0 && !qemuBusy && !autoBusy && !packBusy,
            "Attendere il completamento delle operazioni in corso.");
    }

    internal void CheckIdle()
    {
        lock (gate) {
            Local.Require(!closed, "Helper in chiusura.");
            RequireIdleOperations();
            Reap();
            Local.Require(active.Count == 0, "Fermare prima tutte le VM.");
        }
    }

    internal object ImportRuntime(string path)
    {
        lock (gate) {
            CheckIdle();
            var extraDisks=slots.Where(x=>x.Value.Firmware!=null && UnofficialPack.IsCustom(x.Value.Model))
                .Select(x=>Disk(x.Key)).ToHashSet(StringComparer.Ordinal);
            RuntimeStore.Import(path,slots.Values.Any(s=>s.Firmware!=null && !UnofficialPack.IsCustom(s.Model)),extraDisks);
            ReloadRuntime();
            return new {qemu=QemuInfo()};
        }
    }

    // Durante la sostituzione del pack il file con la scelta generale può
    // mancare per un istante. Una VM attiva conserva il profilo di avvio.
    string PxcDefault => priorPxcProfile ?? UnofficialPack.PxcProfile;
    string Profile(string model,Slot? slot) =>
        UnofficialPack.IsCustom(model) ? "pxg3" : !UnofficialPack.Affects("PXC",model) ? "siemens" :
        slot?.Lease?.Profile ?? slot?.ProfileMode ?? PxcDefault;

    bool PackInUse(string family,bool all=false)
    {
        bool Uses(string id,string model) => UnofficialPack.Affects(family,model) &&
            (all || family!="PXC" || Profile(model,slots.GetValueOrDefault(id))=="pxc");
        return active.Any(x=>Uses(x.Key,x.Value.Station.Model)) ||
            pendingDisks.Any(x=>Uses(x.Key,x.Value)) ||
            autoBusy && autoEnabled && slots.Any(x=>x.Value.Restore!=null && Uses(x.Key,x.Value.Model));
    }

    bool ChangingPack(string id,string model) => packWrite!=null && UnofficialPack.Affects(packWrite,model) &&
        (changingDefault || packWrite!="PXC" || Profile(model,slots.GetValueOrDefault(id))=="pxc");

    // Rimuovere anche le preferenze che riattiverebbero il profilo a una
    // futura importazione. Conservare dischi, associazioni e scelte Siemens.
    void RemovePxcPack()
    {
        var overrides=slots.Where(x=>x.Value.ProfileMode=="pxc").Select(x=>x.Key).ToArray();
        if(overrides.Length==0){UnofficialPack.Remove("PXC");return;}
        var next=new Dictionary<string,Slot>(slots);
        foreach(string id in overrides){
            var slot=slots[id] with {ProfileMode=null};
            if(slot.Empty)next.Remove(id);
            else next[id]=slot;
        }
        // Sotto gate, così nessun salvataggio concorrente può perdere una
        // modifica. Se il registro non è scrivibile il pack resta intatto.
        PrivateSettings.Save(registry,next);
        try { UnofficialPack.Remove("PXC"); }
        catch when(Directory.Exists(PxcPack.Root)){
            PrivateSettings.Save(registry,slots);
            throw;
        }
        finally {
            if(!Directory.Exists(PxcPack.Root)){
                foreach(string id in overrides){
                    if(next.TryGetValue(id,out var slot))slots[id]=slot;
                    else slots.Remove(id);
                    changes[id]=NewRevision();
                }
            }
        }
    }

    internal object ManageUnofficial(string op,string? path,string? mode)
    {
        lock(gate){
            Local.Require(!closed && !packBusy,"Operazione sull’Unofficial Pack in corso.");
            string family=op switch {
                "deployUnofficial"=>UnofficialPack.Detect(path!),
                "setPxcProfile" when mode is "siemens" or "pxc"=>"PXC",
                "removeUnofficial" or "exportUnofficial" when mode is "PXC" or "PXG3"=>mode,
                _=>throw new OperatorError("Indicare la tipologia di pack o il profilo di simulazione.")
            };
            bool writing=op!="exportUnofficial";
            bool global=op=="setPxcProfile";
            if(writing)Local.Require(!PackInUse(family,global),
                $"Sono in corso simulazioni o operazioni su {family}. Fermare le VM interessate e attendere la fine delle operazioni.");
            if(writing && family=="PXC")priorPxcProfile=UnofficialPack.PxcProfile;
            packBusy=true;
            packWrite=writing?family:null;
            changingDefault=global;
            try{
                switch(op){
                    case "deployUnofficial": Outside(()=>UnofficialPack.Import(path!,family)); break;
                    case "exportUnofficial": Outside(()=>UnofficialPack.Export(path!,family)); break;
                    case "removeUnofficial" when family=="PXC": RemovePxcPack(); break;
                    case "removeUnofficial": Outside(()=>UnofficialPack.Remove(family)); break;
                    case "setPxcProfile": Outside(()=>UnofficialPack.SetProfile(mode!)); break;
                    default: throw new OperatorError("Comando non disponibile.");
                }
                if(writing){
                    if(family=="PXC")pxcRevision=NewRevision();
                    else packRevision=NewRevision();
                }
                return new {message=op switch {
                    "deployUnofficial"=>$"Unofficial Pack {family} importato.",
                    "removeUnofficial"=>$"Unofficial Pack {family} rimosso. I dischi delle stazioni sono stati conservati.",
                    "setPxcProfile"=>"Profilo di simulazione PXC aggiornato.",
                    _=>$"Unofficial Pack {family} esportato."
                }};
            }finally{packWrite=null;priorPxcProfile=null;changingDefault=false;packBusy=false;Monitor.PulseAll(gate);}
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
            bool starting = pair.Value!=null && operations.GetValueOrDefault(pair.Key)=="start";
            var reason = (starting ? null : pair.Value?.Issue) ?? VmHost.CheckTap(network,name, pair.Value != null);
            if(reason==null && !numbers.Contains(n))reason="TAP non gestita dal Manager.";
            string status = reason != null ? (reason == "TAP mancante" ? "missing" : "blocked")
                : starting ? "reserved"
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
        var action=new BridgeAction(op,network.DeviceId,Revision:network.Revision,Number:number);
        network=Outside(()=>BridgeControl.Query(action));
    }

    int ReserveTap(SimulationProject? project,Station station,string id,string? revision,int? pin)
    {
        for(int attempt=0;;attempt++){
            RefreshBridge();
            Local.Require(revision==Revision(id,station,"stopped"),"Stato della AS cambiato. Aggiornare la vista.");
            var taps=Inventory();
            // StartStation ha già convalidato il profilo PXC prima della prenotazione.
            if(Reason(project,station,id,taps,pxcAvailable:true) is string why)throw new OperatorError(why);
            string mac=SimulationProject.VmMac(id);
            Local.Require(!active.Keys.Any(x=>SimulationProject.VmMac(x)==mac),"MAC già in uso.");
            try { return AcquireTap(taps,pin); }
            // Il carrier di un'altra AS può cambiare tra status e createTap.
            // Solo il rifiuto esplicito prima della modifica è ripetibile.
            catch(OperatorError e) when(attempt<2 && e.Message==BridgeService.RevisionChanged) { }
        }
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

    // Carrier e composizione del pool cambiano anche per l'avvio di un'altra
    // AS. La disponibilità della TAP si ricontrolla alla prenotazione.
    string Revision(string id, Station s, string state)
    {
        string version=Profile(s.Model,slots.GetValueOrDefault(id)) switch {
            "pxg3"=>$"{packRevision}|{tuning.Pxg3FinCacheMinutes}","pxc"=>keyRevision+pxcRevision,_=>keyRevision
        };
        var defaults=FamilyTuning(UnofficialPack.IsCustom(s.Model));
        return Local.Hash($"{id}|{s.Model}|{s.Ip}|{s.Instance}|{s.UdpPort}|{state}|{changes.GetValueOrDefault(id)}|{version}|{network.DeviceId}|{(state=="stopped"?qemuRevision:null)}|{defaults.Cache}|{defaults.Affinity}|{defaults.FinCache}");
    }

    bool CanSetProfile(SimulationProject project,Station station,Slot? slot) =>
        project.Id!=SimulationProject.Sessions && !project.Version.StartsWith("5.") &&
        slot?.Lease==null && !(autoBusy && autoEnabled && slot?.Restore!=null) &&
        packWrite!="PXC" && UnofficialPack.Affects("PXC",station.Model) &&
        (slot?.Firmware==null || string.Equals(slot.Model,station.Model,StringComparison.OrdinalIgnoreCase));

    string? Reason(SimulationProject? project, Station station, string id, Tap[] taps, bool pxcAvailable)
    {
        if (active.TryGetValue(id, out var vm)) return taps.Single(t=>t.Number==vm.Tap).Reason;
        if (project?.Id == SimulationProject.Sessions) return "Solo rimozione della riserva";
        if (project?.Version.StartsWith("5.")==true) return "Convertire il progetto in ABT Site.";
        bool extra=UnofficialPack.IsCustom(station.Model);
        string identity=firmware;
        if(ChangingPack(id,station.Model))return "Operazione sull’Unofficial Pack in corso.";
        if(extra){
            if(!UnofficialPack.Installed)return "Importare l’Unofficial Pack.";
            identity=Vm.Fingerprint(UnofficialPack.Get(station.Model.ToUpperInvariant()));
            if(!File.Exists(Vm.Arm64))return "QEMU ARM64 assente. Installare qemu-system-arm.";
        }else{
            if (models.Length == 0) return "Importare il simulatore Siemens.";
            if (!models.Contains(station.Model, StringComparer.OrdinalIgnoreCase)) return "Modello non disponibile.";
        }
        var slot = slots.GetValueOrDefault(id);
        if(!pxcAvailable && Profile(station.Model,slot)=="pxc")
            return "Profilo PXC non disponibile. Verificare l’Unofficial Pack.";
        if (extra && slot?.Firmware == null && !File.Exists("/usr/bin/qemu-io"))
            return "Per creare il disco PXG3 occorre qemu-io. Installare qemu-utils.";
        if (slot?.Firmware != null && (slot.Firmware != identity ||
            !string.Equals(slot.Model, station.Model, StringComparison.OrdinalIgnoreCase)))
            return "Base, kernel o modello incompatibili con il disco della AS.";
        bool exists = File.Exists(Disk(id));
        if (slot?.Firmware == null && exists) return "Disco privo di associazione verificabile.";
        if (slot?.Firmware != null && !exists) return "Disco AS assente. Recuperarlo o usare Ripristina.";
        if (!extra && key.Length == 0) return keyIssue ?? "Chiave della base mancante.";
        if (QemuIssue() is string qemuIssue) return qemuIssue;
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
        bool qemuReady=QemuIssue()==null;
        bool recovery = project?.Id == SimulationProject.Sessions;
        List<Station> stations = project?.Stations ?? [];
        var unofficialModels=UnofficialPack.Models();
        bool hasFinModule=unofficialModels.Length!=0 && FinCatalog.Available;
        bool pxcBusy=PackInUse("PXC",all:true), pxgBusy=PackInUse("PXG3");
        string pxcProfile=PxcDefault;
        var unofficialPacks=UnofficialPack.Inventory(PackInUse("PXC"),pxgBusy);
        bool pxcAvailable=unofficialPacks.Any(p=>p.Family=="PXC" && p.Valid);
        var rows = stations.Where(s=>recovery || !UnofficialPack.IsCustom(s.Model) ||
            unofficialModels.Contains(s.Model,StringComparer.OrdinalIgnoreCase)).Select(s => {
            string id = project!.StationKey(s,slots.ContainsKey);
            var vm = active.GetValueOrDefault(id);
            var slot = slots.GetValueOrDefault(id);
            var operation=operations.GetValueOrDefault(id);
            string state = operation=="start" ? "stopped" : vm?.State ?? "stopped";
            string? reason = operation==null ? Reason(project,s,id,taps,pxcAvailable) : null;
            bool editable=operation==null && !recovery && vm==null && slot?.Lease==null && !project.Version.StartsWith("5.") && !ChangingPack(id,s.Model);
            bool hasDisk=File.Exists(Disk(id));
            bool unofficial=UnofficialPack.IsCustom(s.Model);
            string profile=Profile(s.Model,slot);
            if(profile=="pxc" && !pxcAvailable && vm==null && packWrite!="PXC")profile="siemens";
            bool supported=!unofficial && models.Contains(s.Model,StringComparer.OrdinalIgnoreCase);
            var lamp=bacnet.Read(id,state,slot?.Lease?.Token,
                vm!=null && taps.Single(t=>t.Number==vm.Tap).Reason==null ? Name(vm.Tap) : null,
                network.DeviceId,vm?.Station??s);
            return new {
                s.Id, s.Code, s.Description, s.Model, s.Instance, s.Ip, state, reason, operation, unofficial,
                profile,profileMode=unofficial?"pxg3":slot?.ProfileMode??"default",
                canChangeProfile=editable && pxcAvailable && CanSetProfile(project,s,slot),
                tuning=StationTuning(slot,unofficial,hasFinModule),
                canChangeTuning=operation==null && CanTuneStation(project,s,slot),
                pin=slot?.Pin, tap=vm?.Tap, link=vm == null ? null : Name(vm.Tap), pid=vm?.Pid,
                mac=SimulationProject.VmMac(id).ToUpperInvariant(), currentIp=lamp.CurrentIp, serialNumber=lamp.SerialNumber,
                bacnet=lamp.State, bacnetDetail=lamp.Detail,
                revision=Revision(id, s, state), forceStop=vm?.ForceStop==true, recovery, npcap=false, mode="tap",
                canStart=operation==null && vm == null && reason == null,
                canReset=operation==null && !recovery && vm == null && slot?.Firmware != null && !ChangingPack(id,s.Model),
                hasDisk,
                canExport=editable && hasDisk && slot?.Firmware==firmware && supported &&
                    string.Equals(slot?.Model,s.Model,StringComparison.OrdinalIgnoreCase),
                canImport=editable && configured && supported && qemuReady && (!hasDisk || slot?.Firmware!=null)
            };
        }).ToArray();
        var startRevisions=rows.Where(r=>r.canStart).ToDictionary(r=>r.Id,r=>r.revision);
        var image = new {id=imageId, name=Path.GetFileName(RuntimeStore.BaseDisk), available, configured, revision=keyRevision, issue=keyIssue};
        var installed = models.Select(model => new {model, required=true, configured, bootTested=false}).ToArray();
        var storage = new {path=Local.Root, defaultPath=Local.Profile, revision=storageRevision, busy=active.Count != 0 || operations.Count!=0 || packBusy};
        var snapshot=network with{Busy=network.Busy || storage.busy || bridgeBusy};
        if (remote) shared.Publish(project);
        return new {platform="linux",stationTransfer=true,tapManagement=network.TapNumbers!=null,projectId=viewId ?? project?.Id, hasSessions=recovery || active.Count != 0 || slots.Values.Any(s=>s.Pin != null),
            stations=rows, taps, models=installed, image, storage, network=snapshot, qemu=remote?null:QemuInfo(),
            unofficialModels, unofficialInstalled=UnofficialPack.Installed, unofficialBusy=packBusy || pxgBusy,
            unofficialPacks, pxcProfile,
            pxcBusy, unofficialTransfer=packBusy,
            projectControl=projectControl.Status(project,s=>ReadProjectVm(project!,s,startRevisions.GetValueOrDefault(s.Id))),
            autoStart=AutoStartInfo(), remoteProject=remote ? null : shared.Description()};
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
        if (req.Op=="autoStartSet" && req.Protocol!=(remote?Protocol:0))
            return new(false,null,"Canale di configurazione non valido.",403);
        if ((remote || req.Protocol != 0) && IsQemuCommand(req.Op))
            return new(false,null,"Gestire QEMU dalla GUI locale dell’Helper.",403);
        if ((remote || req.Protocol != 0) && req.Op is "keySet" or "keyClear")
            return new(false,null,"Chiave configurabile solo dalla GUI locale.",403);
        // Attendere la fine della contesa senza reinviare il comando della VM.
        int waitMs=req.Op is "start" or "stop" or "restart" or "pause" or "resume"?10000:500;
        if (!Monitor.TryEnter(gate,waitMs)) return new(false,req.Op=="status"?new {helperBusy=true}:null,
            "Helper occupato. Riprovare.",409);
        try {
            Local.Require(!closed, "Helper in chiusura.");
            if(req.Op=="status" || (ProjectControl.Handles(req.Op) && req.Op!="resumeProject")){
                RefreshQemu();
                Reap(concurrent:true);
            }
            Local.Require(!closed, "Helper in chiusura.");
            return new(true, Dispatch(req, remote, transferPath));
        }
        catch (OperationBusy) { return new(false,null,"Operazione già in corso su questa AS.",409); }
        catch (OperatorError e) { return new(false,null,e.Message,400); }
        catch (Exception e) { return new(false,null,Local.Error(e),500); }
        finally { Monitor.Exit(gate); }
    }

    object? Dispatch(Request req, bool remote,string? transferPath)
    {
        if(req.Op=="autoStartSet")return SetAutoStart(req.Mode,req.Number);
        if(req.Op=="qemuTune")return TuneQemu(req);
        if(IsQemuCommand(req.Op))return ChangeQemu(req);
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
            Local.Require(!bridgeBusy && !operations.ContainsValue("start"),"Attendere la prenotazione delle TAP.");
            WithBridge(()=>network=Outside(()=>BridgeControl.Query(new(req.Mode!,req.DeviceId,req.Value,req.Revision))));
            foreach(var session in active.Keys)bacnet.Suspend(session);
            return new {network.Revision};
        }
        if(req.Op is "createTap" or "removeTap"){
            WithBridge(()=>{
                RefreshBridge();
                var pool=Inventory();
                if(req.Op=="createTap")ChangeTap(req.Op,NextTap(pool));
                else {
                    var tap=pool.SingleOrDefault(t=>t.Number==req.Number);
                    Local.Require(tap?.Status=="free","TAP in uso, riservata o non gestita.");
                    Local.Require(tap!.Revision==req.Revision,"La TAP è cambiata. Aggiornare l’elenco.");
                    ChangeTap(req.Op,tap.Number);
                }
            });
            return null;
        }
        if(req.Op is "status" or "startProject" or "startAllProject" && (!bridgeBusy || network.Revision.Length==0))
            WithBridge(RefreshBridge);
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
            Local.Require(!operations.ContainsValue("start") && !operations.ContainsValue("import"),
                "La chiave è in uso per l’avvio o l’importazione di una AS.");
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
        if (ProjectControl.Handles(req.Op)) return BeginProject(req,project);
        var station = project.Stations.SingleOrDefault(s => s.Id == req.StationId) ?? throw new OperatorError("AS non identificata.");
        return DispatchStation(req,transferPath,project,station);
    }

    ProjectControl.Vm ReadProjectVm(SimulationProject project,Station station,string? startRevision=null)
    {
        string id=project.StationKey(station,slots.ContainsKey);
        bool busy=operations.ContainsKey(id)||operations.ContainsKey(project.StationKey(station));
        return new(station,slots.GetValueOrDefault(id)?.Lease?.Token,active.GetValueOrDefault(id)?.State??"stopped",
            busy,!busy && startRevision!=null,startRevision);
    }

    object BeginProject(Request req,SimulationProject project)
    {
        bool starting=req.Op is "startProject" or "startAllProject";
        var taps=starting ? Inventory() : null;
        var extra=starting ? UnofficialPack.Models() : [];
        bool pxcAvailable=starting && PxcPack.Valid();
        ProjectControl.Vm Read(Station station)
        {
            var vm=ReadProjectVm(project,station);
            if(!starting || vm.Busy || vm.Session!=null || vm.State!="stopped")return vm;
            if(UnofficialPack.IsCustom(station.Model) && !extra.Contains(station.Model,StringComparer.OrdinalIgnoreCase))
                return vm;
            string id=project.StationKey(station,slots.ContainsKey);
            if(Reason(project,station,id,taps??Inventory(),pxcAvailable)!=null)return vm;
            return vm with {CanStart=true,Revision=Revision(id,station,vm.State)};
        }
        var result=projectControl.Begin(gate,req,project,autoDelaySeconds,Read,
            (target,action)=>DispatchStation(new(action,project.Id,target.Station.Id,Revision:target.Revision),
                null,project,target.Station,target.Session) is not false);
        // Inventario condiviso solo per la selezione iniziale. Ogni avvio
        // rivede le prenotazioni e ReserveTap verifica il bridge in esclusiva.
        taps=null;
        return result;
    }

    object? DispatchStation(Request req,string? transferPath,SimulationProject project,Station station,string? session=null)
    {
        string id = project.StationKey(station,slots.ContainsKey);
        // Per un archivio Windows precedente, Importa può concludersi con la
        // chiave storica. Prenotarla insieme alla chiave corrente prima dell'I/O.
        var ids = project.LegacyArchiveId==null ? new[]{id} :
            new[]{project.StationKey(station),Local.Hash(project.LegacyArchiveId+"/"+station.Id)}.Distinct().ToArray();
        bool busy=ids.Any(operations.ContainsKey);
        if(session!=null && (session!=slots.GetValueOrDefault(id)?.Lease?.Token || busy))return false;
        if(busy)throw new OperationBusy();
        var vm=active.GetValueOrDefault(id);
        if(req.Op=="resume" && (vm==null || vm.State=="running"))return false;
        Local.Require(session!=null || req.Revision==Revision(id,station,vm?.State??"stopped"),
            "Stato della AS cambiato. Aggiornare la vista.");
        foreach(var item in ids)operations.Add(item,req.Op);
        try { return StationCommand(req,transferPath,project,station,id); }
        finally {
            foreach(var item in ids)operations.Remove(item);
            Monitor.PulseAll(gate);
        }
    }

    object? StationCommand(Request req,string? transferPath,SimulationProject project,Station station,string id)
    {
        var slot = slots.GetValueOrDefault(id) ?? new Slot(station.Code, project.Name, station.Model, null, null);
        if(req.Op=="setStationTuning"){
            SetStationTuning(req,project,station,id,slot);
            return null;
        }
        if(req.Op is "start" or "import" && QemuIssue() is string error)
            throw new OperatorError(error);
        var vm = active.GetValueOrDefault(id);
        string state = vm?.State ?? "stopped";
        if (vm != null) {
            Local.Require(req.Op switch {
                "pause"=>state=="running", "resume"=>state=="paused",
                "restart"=>state is "running" or "paused", "stop"=>true, _=>false
            },"Comando non disponibile con la AS attiva.");
            bool force=req.Op=="stop" && req.Force;
            if(force)Local.Require(vm.ForceStop,"La chiusura forzata richiede un precedente tentativo di arresto.");
            RunController(id,force?"forceStop":req.Op);
            return null;
        }

        if(UnofficialPack.IsCustom(station.Model)){
            Local.Require(req.Op is not ("export" or "import"),"Archivio AS non disponibile per questo profilo sperimentale.");
            if(project.Id!=SimulationProject.Sessions)Local.Require(UnofficialPack.Installed,"Unofficial Pack non disponibile.");
        }
        switch (req.Op) {
            case "setStationProfile":
                Local.Require(req.Mode is "default" or "siemens" or "pxc","Profilo di simulazione non valido.");
                Local.Require(CanSetProfile(project,station,slot) && PxcPack.Valid(),
                    "Per cambiare profilo selezionare una PXC ferma con un pack valido.");
                if(req.Mode=="pxc" || req.Mode=="default" && PxcDefault=="pxc")UnofficialPack.RequirePxcProfile();
                Save(id,slot with {Model=slot.Firmware==null?station.Model:slot.Model,ProfileMode=req.Mode=="default"?null:req.Mode});
                break;
            case "import" or "export" when transferPath!=null:
                ReserveDisk(id,station.Model,()=>TransferDisk(req,transferPath,id,slot,station,project));
                break;
            case "pin":
                Local.Require(req.Mode is null or "tap", "Associazione non valida.");
                ReserveDisk(id,station.Model,()=>WithBridge(()=>{
                    RefreshBridge();
                    if (req.Number is int n && slot.Pin != n)
                        Local.Require(Inventory().Any(t=>t.Number==n && t.Status=="free"), "TAP non disponibile.");
                    Save(id, slot with {Pin=req.Number});
                }));
                break;
            case "reset":
                Local.Require(slot.Firmware != null, "Nessun disco da ripristinare.");
                var path=Disk(id);
                ReserveDisk(id,station.Model,()=>Outside(()=>File.Delete(path)));
                Save(id, slot with {Firmware=null,DiskRoot=null});
                break;
            case "start":
                StartStation(project,station,id,req.Revision,slot);
                break;
            default: throw new OperatorError("Comando non disponibile.");
        }
        return null;
    }

    void ReserveDisk(string id,string model,Action work)
    {
        Local.Require(!ChangingPack(id,model),"Operazione sull’Unofficial Pack in corso.");
        pendingDisks.Add(id,model);
        try { work(); }
        finally { pendingDisks.Remove(id); }
    }

    void StartStation(SimulationProject? project,Station station,string id,string? revision,Slot slot)
    {
        string model=station.Model.ToUpperInvariant();
        bool extra=UnofficialPack.IsCustom(model);
        string profile=Profile(model,slot);
        if(profile=="pxc")UnofficialPack.RequirePxcProfile();
        ReserveDisk(id,model,()=>WithBridge(()=>{
            int tap=ReserveTap(project,station,id,revision,slot.Pin);
            if(project==null){
                Local.Require(autoEnabled && !closed,"Avvio automatico disattivato.");
                Local.Require(slot.Restore?.Bridge==network.DeviceId,"Bridge cambiato. Avviare la AS manualmente.");
            }
            var defaults=FamilyTuning(extra);
            var cpus=NextCpuSlots(extra,slot.AffinityOverride??defaults.Affinity);
            var lease=new VmLease(tap,NewRevision(),station,slot.Firmware==null,network.DeviceId,profile,
                slot.CacheOverride??defaults.Cache,cpus.First,cpus.Second,
                extra && (slot.FinCacheOverride??defaults.FinCache) && FinCatalog.Available,tuning.Pxg3FinCacheMinutes);
            string identity=extra?Vm.Fingerprint(UnofficialPack.Get(model)):firmware;
            Save(id,slot with {Code=station.Code,Project=project?.Name??slot.Project,Model=model,Firmware=identity,Lease=lease});
            active.Add(id,new VmControl(id,lease));
        }));
        RunController(id,"start",model,extra?"":key);
    }

    void RunController(string id,string action,string? model=null,string? secret=null)
    {
        var result=new VmControl(id,slots[id].Lease!);
        try {
            Outside(()=>{
                try { result.Act(action,model,secret); }
                catch { result.Refresh(); throw; }
            });
        } finally {
            active[id]=result;
            changes[id]=NewRevision();
            if(result.State=="stopped")Release(id,result,action is "stop" or "forceStop");
            else {
                if(action is "restart" or "start")bacnet.Forget(id);
                else bacnet.Suspend(id);
                if(autoEnabled && result.State is "running" or "paused")
                    RememberRunning(id,result);
            }
        }
    }

    public void Dispose()
    {
        lock (gate) {
            closed = true;
            projectControl.Close();
            Monitor.PulseAll(gate);
            while(operations.Count!=0 || refreshing.Count!=0 || bridgeBusy || qemuBusy || autoBusy || packBusy || projectControl.Busy)Monitor.Wait(gate);
            bacnet.Dispose();
            key = "";
            // Il solo comando Ferma termina una AS. I controllori mantengono
            // le socket QMP quando questo processo viene sostituito.
            active.Clear();
        }
    }
}
