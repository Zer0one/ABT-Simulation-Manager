using System.Diagnostics;

namespace AbtSim;

internal sealed record Request(string Op,string? ProjectId=null,string? StationId=null,int? Number=null,string? ImageId=null,string? Value=null,string? Revision=null,bool Force=false,bool Remember=false,string? Mode=null,string? DeviceId=null,
    string? ConnectionId=null,int Protocol=0,SimulationProject? Snapshot=null,string? User=null,string[]? StationIds=null);
internal sealed record Answer(bool Ok,object? Data=null,string? Error=null,int Status=200);
internal sealed record TapRow(int Number,string Name,string Status,string? Reason,string? Owner,string? Project,bool Fixed,string Revision);
internal sealed partial class Manager:IDisposable
{
    readonly object gate=new();
    readonly RemoteProjectCache shared;
    internal void ClearRemote(){lock(gate)shared.Clear();}

    // Il registro e le prenotazioni sono protetti da gate. Le attese di I/O
    // appartengono alla singola AS e non trattengono il lock del registro.
    sealed class Operation(string name,Station station,Slot slot)
    {
        internal readonly string Name=name;
        internal readonly Station Station=station;
        internal readonly Slot Slot=slot;
        internal int? Tap;
        internal string? Adapter;
    }
    readonly Dictionary<string,Operation> pending=new();
    readonly HashSet<int> changingTaps=new();
    readonly object pnp=new();
    string? packWrite;
    bool packTransfer;
    bool changingDefault;
    string? previousDefault;
    HashSet<Slot>? clearingProfiles;
    readonly Dictionary<string,string> packRevisions=new();
    readonly ProjectControl projectControl=new();
    bool Working=>pending.Count!=0 || changingTaps.Count!=0 || packTransfer || projectControl.Busy;
    bool Busy=>Working||recovery!=null;

    // Solo dopo la prenotazione, senza modificare store o sessioni pubblicate.
    // Tutti i percorsi, incluso l'errore, tornano sotto gate prima del commit.
    T Outside<T>(Func<T> work){
        Monitor.Exit(gate);
        try{return work();}
        finally{Monitor.Enter(gate);}
    }
    void Outside(Action work)=>Outside(()=>{work();return true;});
    TapDevice CreateTap(int n){
        // Il driver Windows consente una sola installazione PnP per volta.
        lock(pnp)return TapDevices.Create(n);
    }
    readonly BacnetWatch bacnet=new();
    bool disposed;
    static readonly SimulationProject Recovery=new(SimulationProject.Sessions,"Sessioni e riserve · tutti i progetti","",[]);
    readonly HelperStorage storage;
    RegistryStore db;
    ManagerState store;
    readonly Dictionary<string,string> current=new();
    readonly IArchiveDialogs? archives;
    readonly Func<ManagerState,NetworkOptions> readNetwork;
    long lastPing,lastScan;
    string keyRevision=Guid.NewGuid().ToString("N");
    string tip="Inventario in corso";
    internal bool Connected=>Environment.TickCount64-Interlocked.Read(ref lastPing)<15000&&lastPing!=0;
    internal string Tooltip=>$"ABT Simulation Manager\nWebApp {(Connected?"connessa":"scollegata")}\n{Volatile.Read(ref tip)}";
    internal Manager(bool testing=false,IArchiveDialogs? archives=null,Func<ManagerState,NetworkOptions>? readNetwork=null,Func<long>? clockMs=null){
        this.archives=archives;
        this.readNetwork=readNetwork??NetworkOptions.Read;
        var testId=Guid.TryParseExact(Environment.GetEnvironmentVariable("ABTSIM_TEST_ID"),"N",out var guid)?guid:Guid.NewGuid();
        var profile=testing?Path.Combine(Path.GetTempPath(),"ABTSimTest-"+testId.ToString("N")):Local.Profile;
        storage=new HelperStorage(profile,live:!testing);
        string CopyFile()=>Path.Combine(storage.Current,"remote-project.dpapi");
        shared=new(()=>ProfileFiles.Load<RemoteProjectCopy>(CopyFile()),copy=>{
            if(copy==null)File.Delete(CopyFile());
            else ProfileFiles.Save(CopyFile(),copy);
        },clockMs);
        db=new RegistryStore(storage.Current);
        store=db.Read();
        // Le destinazioni esplicite della 0.4.1 restano nel rispettivo Slot.
        // Per i dischi futuri conta esclusivamente la nuova cartella base.
        store.DiskRoot=null;
        if(!testing&&Firmware.Models().Length!=0)Vault.Migrate();
    }
    public void Dispose(){
        lock(gate){
            disposed=true;
            projectControl.Close();
            recovery?.Cancel();
            while(Busy)Monitor.Wait(gate);
            delayChanged.Dispose();
            bacnet.Dispose();db.Dispose();
        }
    }
    internal Answer Accept(Request input)=>Accept(input,false);
    internal Answer AcceptRemote(Request input)=>Accept(input,true);
    Answer Accept(Request input,bool remote){
        Interlocked.Exchange(ref lastPing,Environment.TickCount64);
        bool entered=false;
        try{
            // Attendere la fine della contesa senza reinviare il comando della VM.
            int waitMs=input.Op is "start" or "stop" or "restart" or "pause" or "resume"?10000:500;
            Monitor.TryEnter(gate,waitMs,ref entered);
            if(!entered)return new(false,input.Op=="status"?new {helperBusy=true}:null,
                "Helper occupato. Riprovare dopo l’aggiornamento.",409);
            Local.Require(!disposed,"Helper in chiusura.");
            if(Busy && input.Op is "keySet" or "helperFolder" or "network" or "exportRuntime" or "deployRuntime")
                return new(false,null,"Attendere la fine delle operazioni sulle AS e sulle TAP.",409);
            var output=Dispatch(input,remote);
            return new(true,output);
        }catch(StationBusy){
            return new(false,null,"Operazione già in corso su questa AS. Attendere il completamento.",409);
        }catch(Exception e){
            var reason=e is InvalidOperationException or InvalidDataException?e.Message:Local.Error(e);
            return new(false,null,reason,400);
        }finally{
            if(entered)Monitor.Exit(gate);
        }
    }
    sealed class StationBusy : Exception {}
    string Key(SimulationProject p,Station a)=>p.StationKey(a,store.Slots.ContainsKey);
    string Revision(string id,Slot? slot,string state,string model,NetworkOptions? network)=>
        Local.Hash($"{id}|{model}|{slot?.Generation}|{storage.Current}|{slot?.LastRun}|{slot?.Active?.Token}|{slot?.Active?.ForceStop}|{slot?.Pin}|{state}|{slot?.Npcap==true}|{(slot?.Active==null?network?.Revision:null)}|{slot?.ProfileMode}|{ProfileRevision(model,slot)}");
    static string TapRevision(TapDevice? tap)=>Local.Hash($"{tap?.Guid}|{tap?.Name}|{tap?.Status}");
    static bool Alive(int pid,long started){
        if(pid<=0)return false;
        try{
            using var p=Process.GetProcessById(pid);
            return !p.HasExited&&p.StartTime.ToUniversalTime().Ticks==started;
        }catch(ArgumentException){return false;}catch{return true;}
    }
    void Reconcile(){
        foreach(var id in current.Keys.Where(id=>store.Slots.GetValueOrDefault(id)?.Active==null).ToArray())
            current.Remove(id);
        bool changed=false;
        foreach(var (id,slot) in store.Slots){
            if(slot.Active is not Session session||pending.ContainsKey(id))continue;
            current[id]="unknown";
            if(Alive(session.Worker,session.Created)){
                try{
                    var r=MonitorWorker.Send(session,new("status"));
                    if(r.State is "running" or "paused" or "fault"&&r.Pid>0&&r.Started>0&& (session.Pid==0 || session.Pid==r.Pid&&session.Started==r.Started)){
                        current[id]=r.State;
                        session.LinkIssue=r.LinkIssue;
                        session.CurrentIp=r.CurrentIp;
                        session.PrimaryHint=r.PrimaryHint;
                        if(session.Pid==0){session.Pid=r.Pid;session.Started=r.Started;changed=true;}
                        if(session.ForceStop!=r.ForceStop){session.ForceStop=r.ForceStop;changed=true;}
                    }
                }catch{/* An uncertain session keeps its reservation. */}
            }else if(!Alive(session.Pid,session.Started)){
                current.Remove(id);slot.Active=null;changed=true;
            }
        }
        bacnet.Reconcile(current);
        if(changed) db.Save(store);
    }
    static string Alias(int n)=>"ABTSimTAP"+n.ToString("D2");
    bool Held(int n)=>changingTaps.Contains(n)||pending.Values.Any(p=>p.Tap==n)||store.Slots.Values.Any(x=>x.Pin==n||x.Active?.Tap==n);
    List<TapRow> Inventory(bool reconcile=true){
        if(reconcile)Reconcile();
        var taps=TapDevices.Scan().ToDictionary(x=>x.Number);
        var all=taps.Keys.Concat(store.Slots.Values.SelectMany(x=>new[]{x.Pin,x.Active?.Tap}).OfType<int>())
            .Concat(changingTaps).Concat(pending.Values.Select(p=>p.Tap).OfType<int>()).Distinct().Order();
        List<TapRow> result=new();
        foreach(var n in all){
            taps.TryGetValue(n,out var device);
            var pair=store.Slots.FirstOrDefault(x=>x.Value.Pin==n||x.Value.Active?.Tap==n);
            var start=pending.Values.FirstOrDefault(p=>p.Tap==n);
            var slot=start?.Slot??pair.Value;
            string state=device?.Status??"missing";
            string? why=device?.Reason;
            if(changingTaps.Contains(n)){
                state="blocked";why="Modifica della TAP in corso.";
            }else if(start!=null){
                state="reserved";why="Avvio della AS in corso.";
            }else if(slot?.Active!=null&&state!="missing"){
                var vm=current.GetValueOrDefault(pair.Key,"unknown");
                if(slot.Active.DeviceId!=device?.Guid){
                    state="blocked";why="Identità TAP cambiata.";
                }else if(state!="blocked"||why==TapDevices.InUse){
                    state=vm=="running"?"used":vm=="paused"?"paused":"blocked";
                    why=state=="blocked"?"Sessione da verificare":null;
                }
            }else if(slot?.Pin==n&&state=="free")state="reserved";
            result.Add(new(n,device?.Name??Alias(n),state,why,slot?.Code,slot?.Project,slot?.Pin==n,TapRevision(device)));
        }
        Volatile.Write(ref tip,$"AS in esecuzione {current.Values.Count(x=>x=="running")} · In pausa {current.Values.Count(x=>x=="paused")}\nTAP disponibili {result.Count(t=>t.Status=="free")}");
        if(reconcile)Interlocked.Exchange(ref lastScan,Environment.TickCount64);
        return result;
    }
    internal void Refresh(){
        if((lastScan!=0&&Environment.TickCount64-lastScan<4800)||!Monitor.TryEnter(gate))return;
        try{if(!disposed)Inventory();}catch{Volatile.Write(ref tip,"Inventario da verificare");}finally{Monitor.Exit(gate);}
    }
    internal string[]? Running(){
        if(!Monitor.TryEnter(gate))return null;
        try{
            if(Working)return null;
            Reconcile();
            return store.Slots.Where(kv=>kv.Value.Active!=null)
                .Select(kv=>kv.Value.Code+" · "+(current.GetValueOrDefault(kv.Key) switch{"paused"=>"in pausa","running"=>"in esecuzione",_=>"da verificare"})).ToArray();
        }finally{Monitor.Exit(gate);}
    }
    int NextNumber(List<TapRow> taps){
        var next=taps.Select(t=>t.Number).DefaultIfEmpty(0).Max()+1;
        Local.Require(next<=9999,"Numerazione TAP esaurita.");return next;
    }
    string? Reason(string model,Slot? slot,List<TapRow> taps,bool supported,bool keyReady,bool? pxcValid=null){
        if(slot?.Active!=null)return null;
        if(PackChanging(model,slot))return "Aggiornamento del profilo in corso.";
        if(Profile(model,slot)=="pxc"&&!(pxcValid??PxcPack.Valid()))return "Unofficial Pack PXC assente o non valido.";
        bool extra=UnofficialPack.IsCustom(model);
        if(extra&&!Firmware.Arm64)return "QEMU ARM64 o qemu-img assente";
        if(extra&&slot?.Generation==null&&!Firmware.HasQemuIo)return "Per creare il disco PXG3 occorre qemu-io.";
        if(!extra&&!Firmware.Installed)return "Immagine o QEMU assente";
        if(!extra&&!Firmware.Current)return "Base o kernel cambiati. Riavvia l’Helper.";
        if(!supported)return "Modello assente o base diversa";
        if(!extra&&!keyReady)return "Chiave della base mancante";
        if(slot?.Generation!=null){
            if(slot.Model!=model)return "Modello cambiato. Verificare il disco della AS.";
            if(slot.FirmwareId!=Firmware.Fingerprint(model))return "Base o kernel cambiati";
        }
        if(slot?.Pin is int n && taps.FirstOrDefault(t=>t.Number==n) is {Status:"blocked"} tap)
            return tap.Reason??"TAP indisponibile";
        return null;
    }
    // La riga della GUI e l'avvio di progetto usano gli stessi controlli.
    sealed record StartOptions(HashSet<string> Installed,string[] Extra,bool Ready,bool PxcValid,NetworkOptions Network){
        internal bool Supports(string model)=>Installed.Contains(model)||Extra.Contains(model);
    }
    static bool HasDisk(string id,Slot? slot)=>slot?.Generation is string g && File.Exists(Firmware.Layer(id,g,slot.DiskRoot));
    string? StartReason(SimulationProject project,string model,Slot? slot,List<TapRow> taps,StartOptions options,bool hasDisk){
        if(slot?.Generation!=null&&!hasDisk)return "Disco locale assente";
        if(project.Version.StartsWith("5."))return "Versione precedente. Convertire in ABT Site.";
        return Reason(model,slot,taps,options.Supports(model),options.Ready,options.PxcValid)
            ??(NetworkOptions.UsesNpcap(store,slot)?options.Network.Issue:null);
    }
    // Prima di Assign l'IPv4 può essere diverso da quello di progetto. Npcap
    // lo ricava dai frame della porta QEMU, la TAP dalla cache del relativo MAC.
    internal static string? ObservedIp(string state,Session? vm,TapRow? tap,string mac,Func<string,string,string?> readTap){
        if(state!="running"||vm==null||vm.LinkIssue!=null||!Guid.TryParse(vm.DeviceId,out _))return null;
        if(vm.Npcap)return vm.CurrentIp;
        return tap is {Status:"used"}&&tap.Number==vm.Tap?readTap(vm.DeviceId,mac):null;
    }
    object Status(SimulationProject? p,List<Station> stations,List<TapRow> taps,bool remote,string? viewId=null){
        var network=readNetwork(store);
        var installed=Firmware.Models().ToHashSet(StringComparer.Ordinal);
        bool available=installed.Count!=0;
        bool ready=available&&Vault.Present;
        var image=new{id=available?Firmware.BaseHash:"",name=Path.GetFileName(Local.BaseDisk),available,configured=ready,revision=keyRevision};
        var unofficialModels=UnofficialPack.Models();
        bool finCacheAvailable=packWrite!="PXG3"&&FinCatalog.Available;
        bool pxcBusy=PackInUse("PXC"),pxgBusy=PackInUse("PXG3");
        string pxcProfile=DefaultProfile;
        var unofficialPacks=UnofficialPack.Inventory(PackInUse("PXC",onlyUsers:true),pxgBusy);
        bool pxcValid=unofficialPacks.Any(pack=>pack.Family=="PXC"&&pack.Valid);
        var startOptions=new StartOptions(installed,unofficialModels,ready,pxcValid,network);
        bool unofficialBusy=pxgBusy||packTransfer;
        var models=installed.Concat(stations.Select(a=>a.Model.ToUpperInvariant())).Where(m=>!string.IsNullOrWhiteSpace(m)&&!UnofficialPack.IsCustom(m))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(model=>new{model,required=installed.Contains(model),configured=installed.Contains(model)&&ready,
                bootTested=installed.Contains(model)&&Firmware.BootTested(model)}).ToArray();
        var rows=stations.Where(a=>p==Recovery||!UnofficialPack.IsCustom(a.Model)||unofficialModels.Contains(a.Model,StringComparer.OrdinalIgnoreCase)).Select(a=>{
            var id=Key(p!,a);
            store.Slots.TryGetValue(id,out var slot);
            var operation=pending.GetValueOrDefault(id);
            var state=current.GetValueOrDefault(id,"stopped");
            var model=a.Model.ToUpperInvariant();
            bool supported=startOptions.Supports(model);
            bool hasDisk=HasDisk(id,slot);
            string? reason=state=="unknown"?"Processo da verificare":null;
            bool npc=NetworkOptions.UsesNpcap(store,slot);
            string? link=null;
            var tap=slot?.Active?.Tap is int number?taps.FirstOrDefault(t=>t.Number==number):null;
            if(slot?.Active is Session active){
                if(npc){
                    var nic=network.Devices.FirstOrDefault(x=>x.Id==active.DeviceId);
                    link=nic?.Name??active.NetworkName;
                    reason??=active.LinkIssue??(nic?.Up==true?null:"Interfaccia Npcap non disponibile.");
                }else if(active.Tap is int n)link=tap?.Name??Alias(n);
                if(slot.Generation!=null&&!hasDisk)reason="Disco locale assente";
            }else reason=StartReason(p!,model,slot,taps,startOptions,hasDisk);
            if(tap is {Status:"blocked" or "missing"} problem)
                reason=problem.Reason??"Verificare la TAP della sessione";
            var recovery=p==Recovery;
            bool editable=!recovery&&p?.Version.StartsWith("5.")!=true&&state=="stopped"&&slot?.Active==null;
            if(recovery&&state=="stopped")reason="Solo rimozione della riserva";
            if(state=="fault")reason="Stato QEMU anomalo";
            bool forceStop=slot?.Active?.ForceStop==true;
            if(forceStop)reason="QEMU è ancora attiva. Ferma richiederà conferma per terminare il processo.";
            var mac=SimulationProject.VmMac(id).ToUpperInvariant();
            var lampState=operation==null?state:"unknown";
            var observed=ObservedIp(lampState,slot?.Active,tap,mac,TapAddress.Read);
            var lamp=bacnet.Read(id,lampState,slot?.Active,tap,a,observed,out var currentIp);
            if(operation!=null)editable=false;
            var profile=Profile(model,slot);
            var profileMode=profile=="pxg3"?"pxg3":slot?.ProfileMode??"default";
            bool canChangeProfile=editable&&!packTransfer&&pxcValid&&UnofficialPack.Affects("PXC",model)
                &&!(this.recovery!=null&&slot?.Startup!=null);
            if(profile=="pxc"&&slot?.Active==null&&!pxcValid)profile="siemens";
            if(operation?.Tap is int reserved)link=Alias(reserved);
            int? pid=(state is "running" or "paused" or "fault") && slot?.Active is { Pid: > 0 } qemu ? qemu.Pid : null;
            return new{a.Id,a.Code,a.Description,a.Model,a.Instance,a.Ip,state,operation=operation?.Name,reason,pin=slot?.Pin,tap=slot?.Active?.Tap??operation?.Tap,
                mac,currentIp,serialNumber=slot?.Active?.SerialNumber,pid,profile,profileMode,canChangeProfile,
                tuning=UnofficialPack.IsCustom(model)?new{
                    finCache=slot?.FinCacheOverride switch{true=>"on",false=>"off",null=>"default"},
                    defaultFinCache=store.Pxg3FinCache,runningFinCache=slot?.Active?.FinCache,finCacheAvailable,
                    finCacheMinutes=store.Pxg3FinCacheMinutes,
                    runningFinCacheMinutes=slot?.Active is {FinCache:true} live ? live.FinCacheMinutes : (int?)null
                }:null,
                canChangeTuning=operation==null&&CanTuneStation(p!,model,slot),
                bacnet=lamp.State,bacnetDetail=lamp.Detail,
                revision=Revision(id,slot,state,model,network),forceStop,recovery,
                npcap=slot?.Npcap==true,mode=npc?"npcap":"tap",link,
                canStart=operation==null&&!recovery&&state=="stopped"&&reason==null,
                hasDisk,canReset=editable&&slot?.Generation!=null,
                canExport=editable&&hasDisk&&slot?.FirmwareId!=null&&!UnofficialPack.IsCustom(model),
                canImport=editable&&supported&&ready&&!UnofficialPack.IsCustom(model)};
        }).ToArray();
        var startRevisions=rows.Where(r=>r.canStart).ToDictionary(r=>r.Id,r=>r.revision);
        bool hasSessions=p==Recovery||store.Slots.Values.Any(s=>s.Active!=null||s.Pin!=null||s.Npcap);
        network=network with { Users=store.Slots.Where(kv=>kv.Value.Npcap||kv.Value.Active?.Npcap==true)
            .Select(kv=>(object)new{kv.Value.Code,kv.Value.Project,name=kv.Value.Active?.NetworkName??network.DeviceName,
                state=current.GetValueOrDefault(kv.Key,"stopped"),@fixed=kv.Value.Npcap,active=kv.Value.Active!=null}).ToArray() };
        var info=storage.Info(store,Busy);
        if(remote)shared.Publish(p);
        return new{hasSessions,projectId=viewId??p?.Id,stations=rows,taps,network,models,image,storage=info,unofficialModels,unofficialBusy,unofficialInstalled=UnofficialPack.Installed,
            unofficialPacks,pxcProfile,
            qemu=remote?null:new{tuning=new{store.Pxg3FinCache,store.Pxg3FinCacheMinutes,finCacheAvailable,revision=FinRevision}},
            pxcBusy,unofficialTransfer=packTransfer,
            projectControl=projectControl.Status(p,s=>ReadProjectVm(p!,s,startRevisions.GetValueOrDefault(s.Id))),
            autoStart=AutoStartInfo(),remoteProject=remote?null:shared.Description()};
    }
    object? SetNetwork(Request req){
        var network=readNetwork(store);
        Local.Require(req.Revision==network.Revision,"Configurazione di rete cambiata. Aggiornare le impostazioni.");
        Local.Require(req.Mode is "tap" or "npcap","Modalità di collegamento non valida.");
        var selected=network.Devices.SingleOrDefault(x=>x.Id==req.DeviceId);
        Local.Require(req.DeviceId==null||selected!=null||req.DeviceId==store.NetworkDevice&&req.Mode=="tap",
            "Interfaccia Npcap non disponibile. Selezionare una scheda in elenco.");
        Local.Require(req.Mode!="npcap"||selected!=null,"Selezionare un’interfaccia per Npcap.");
        Local.Require(req.DeviceId==store.NetworkDevice||!store.Slots.Values.Any(s=>s.Active?.Npcap==true),
            "Prima di cambiare scheda fermare le AS collegate a Npcap.");
        var before=(store.DefaultNpcap,store.NetworkDevice,store.NetworkName);
        store.DefaultNpcap=req.Mode=="npcap";
        store.NetworkDevice=req.DeviceId;
        store.NetworkName=req.DeviceId==null?null:selected?.Name??store.NetworkName;
        try{db.Save(store);}
        catch{(store.DefaultNpcap,store.NetworkDevice,store.NetworkName)=before;throw;}
        return null;
    }
    // Durante la sostituzione del pack il file del profilo generale può non
    // essere visibile. Le prenotazioni usano la scelta precedente al trasferimento.
    string DefaultProfile=>previousDefault??UnofficialPack.PxcProfile;
    string Profile(string model,Slot? slot)=>slot?.Active?.Profile??
        (UnofficialPack.IsCustom(model)?"pxg3":UnofficialPack.Affects("PXC",model)?slot?.ProfileMode??DefaultProfile:"siemens");
    string ProfileRevision(string model,Slot? slot)=>Profile(model,slot) switch{
        "pxc"=>"pxc-"+packRevisions.GetValueOrDefault("PXC"),
        "pxg3"=>$"pxg3-{FinRevision}-{slot?.FinCacheOverride}",
        _=>"siemens"
    };
    bool PackInUse(string family,bool onlyUsers=false){
        bool Uses(string model,Slot slot)=>UnofficialPack.Affects(family,model)
            &&(!onlyUsers||family!="PXC"||Profile(model,slot)=="pxc");
        return store.Slots.Values.Any(s=>(s.Active!=null||recovery!=null&&s.Startup!=null)&&Uses(s.Model,s))
            ||pending.Values.Any(op=>Uses(op.Station.Model,op.Slot));
    }
    bool PackChanging(string model,Slot? slot)=>packWrite!=null&&UnofficialPack.Affects(packWrite,model)
        &&(packWrite!="PXC"||changingDefault||Profile(model,slot)=="pxc"||slot!=null&&clearingProfiles?.Contains(slot)==true);

    string FinRevision=>Local.Hash($"{storage.Current}|{packRevisions.GetValueOrDefault("PXG3")}|{store.Pxg3FinCache}|{store.Pxg3FinCacheMinutes}");
    bool CanTuneStation(SimulationProject project,string model,Slot? slot)=>
        project!=Recovery&&!project.Version.StartsWith("5.")&&UnofficialPack.IsCustom(model)&&!PackChanging(model,slot)
        &&(slot?.FirmwareId==null||string.Equals(slot.Model,model,StringComparison.OrdinalIgnoreCase));
    void RequireFinCache()=>Local.Require(packWrite!="PXG3"&&FinCatalog.Available,
        "Per attivare la cache FIN importa l’Unofficial Pack PXG3 con il modulo FIN.");

    object? SetFinDefault(Request req){
        Local.Require(req.Revision==FinRevision,"Ottimizzazioni cambiate. Aggiorna la vista.");
        var previous=(store.Pxg3FinCache,store.Pxg3FinCacheMinutes);
        if(req.Mode=="pxg3FinCacheMinutes"){
            Local.Require(req.Number is >=1 and <=FinCatalog.MaxMinutes,
                $"Inserire una durata FIN da 1 a {FinCatalog.MaxMinutes} minuti.");
            store.Pxg3FinCacheMinutes=req.Number!.Value;
        }else{
            Local.Require(req.Mode=="pxg3FinCache"&&req.Number is 0 or 1,"Ottimizzazione non valida.");
            if(req.Number==1)RequireFinCache();
            store.Pxg3FinCache=req.Number==1;
        }
        if(previous==(store.Pxg3FinCache,store.Pxg3FinCacheMinutes))return null;
        try{db.Save(store);}
        catch{(store.Pxg3FinCache,store.Pxg3FinCacheMinutes)=previous;throw;}
        return null;
    }

    void RemovePack(string family){
        if(family!="PXC"){Outside(()=>UnofficialPack.Remove(family));return;}
        // Salvare prima la scelta neutra. Una nuova importazione non deve
        // ripristinare implicitamente eccezioni rimosse insieme al pack.
        clearingProfiles=store.Slots.Values.Where(s=>s.ProfileMode=="pxc").ToHashSet();
        foreach(var slot in clearingProfiles)slot.ProfileMode=null;
        bool saved=false;
        try{
            if(clearingProfiles.Count>0){db.Save(store);saved=true;}
            Outside(()=>UnofficialPack.Remove(family));
        }catch{
            // Se è fallita solo la pulizia dopo lo spostamento, il pack
            // è già assente e la sua scelta non va più ripristinata.
            if(!saved||UnofficialPack.Inventory(false,false).Any(p=>p.Family=="PXC")){
                foreach(var slot in clearingProfiles)slot.ProfileMode="pxc";
                if(saved)db.Save(store);
            }
            throw;
        }
    }

    object ManagePack(Request req,bool remote){
        Local.Require(!remote,"Operazione disponibile solo nella GUI locale.");
        Local.Require(!packTransfer,"Operazione su un Unofficial Pack già in corso.");
        if(req.Op is "deployUnofficial" or "exportUnofficial")
            Local.Require(!string.IsNullOrWhiteSpace(req.Value),"Selezionare un file.");
        // Durante la lettura del manifesto le AS possono ancora partire. La
        // prenotazione avviene solo dopo aver ricontrollato tutti i progetti.
        packTransfer=true;
        try{
            var family=req.Op switch{
                "deployUnofficial"=>Outside(()=>UnofficialPack.Detect(req.Value!)),
                "setPxcProfile"=>"PXC",
                _=>req.Mode
            };
            if(family is not ("PXG3" or "PXC"))throw new OperatorError("Selezionare un Unofficial Pack.");
            if(req.Op=="exportUnofficial"){
                Outside(()=>UnofficialPack.Export(req.Value!,family));
                return new{message=$"Unofficial Pack {family} esportato."};
            }
            Reconcile();
            changingDefault=req.Op=="setPxcProfile";
            Local.Require(!PackInUse(family,onlyUsers:!changingDefault),$"Fermare prima le VM {family} interessate, anche quelle in pausa, e attendere la fine delle operazioni su queste stazioni.");
            packWrite=family;
            if(family=="PXC")previousDefault=UnofficialPack.PxcProfile;
            string message;
            switch(req.Op){
                case "setPxcProfile":
                    Local.Require(req.Mode is "siemens" or "pxc","Profilo PXC non valido.");
                    Outside(()=>UnofficialPack.SetProfile(req.Mode!));
                    message="Profilo PXC aggiornato.";
                    break;
                case "removeUnofficial":
                    RemovePack(family);
                    message=$"Unofficial Pack {family} rimosso. Dischi conservati.";
                    break;
                default:
                    Outside(()=>UnofficialPack.Import(req.Value!,family));
                    message=$"Unofficial Pack {family} importato.";
                    break;
            }
            if(packWrite!=null)packRevisions[family]=Guid.NewGuid().ToString("N");
            return new{message};
        }finally{
            packWrite=null;
            previousDefault=null;
            clearingProfiles=null;
            changingDefault=false;
            packTransfer=false;
            Monitor.PulseAll(gate);
        }
    }
    object? Dispatch(Request req,bool remote){
        string? viewId=null;
        if(SimulationProject.IsRemote(req.ProjectId)){
            Local.Require(!remote&&req.Snapshot==null,"La selezione remota è disponibile solo nella GUI locale.");
            var view=shared.Current;
            if(view==null||req.ProjectId!=view.Id){
                Local.Require(req.Op=="status","Progetto remoto cambiato o non disponibile. Selezionalo di nuovo.");
                return Status(null,[],Inventory(),false,SimulationProject.Unavailable);
            }
            viewId=view.Id;
            // Risolvere l'alias prima di calcolare revisione, disco e riserva.
            req=req with{ProjectId=view.Project.Id,Snapshot=view.Project};
        }
        if(req.Op is "deployUnofficial" or "exportUnofficial" or "removeUnofficial" or "setPxcProfile")
            return ManagePack(req,remote);
        if(req.Op is "exportRuntime" or "deployRuntime"){
            Local.Require(req.Value!=null,"Operazione disponibile solo nella GUI locale.");
            Reconcile();
            Local.Require(!store.Slots.Values.Any(x=>x.Active!=null),"Fermare prima le AS gestite da questo Helper.");
            if(req.Op=="exportRuntime"){
                RuntimePackage.Export(req.Value!);
                return new{exported=true};
            }
            Local.Require(!File.Exists(Path.Combine(Local.OriginalSiemens,"virtualdevice-image.qcow2")),
                "Sul PC è già presente la base Siemens. Installazione invariata.");
            RuntimePackage.Deploy(req.Value!);
            return new{installed=true};
        }
        if(req.Op=="helperFolder"){
            Reconcile();
            storage.Change(req,ref db,ref store);
            return storage.Info(store);
        }
        if(req.Op=="qemuTune"){
            Local.Require(!remote,"Operazione disponibile solo nella GUI locale.");
            return SetFinDefault(req);
        }
        if(req.Op=="network")return SetNetwork(req);
        if(req.Op is "keyGet" or "keySet"){
            Local.Require(Firmware.Models().Length!=0&&req.ImageId==Firmware.BaseHash,
                "Immagine diversa o non disponibile. Aggiornare la vista.");
            if(req.Op=="keyGet")return new{value=Vault.Get()};
            Local.Require(req.Value!=null,"Valore assente.");
            Local.Require(req.Revision==keyRevision,"Configurazione cambiata in un’altra finestra.");
            Vault.Set(req.Value!);
            keyRevision=Guid.NewGuid().ToString("N");
            return new{revision=keyRevision};
        }
        Local.Require(HelperAccess.Permitted(req.Op),"Operazione non gestita dall’Helper.");
        if(req.Op=="autoStartSet")return SetAutoStart(req.Mode,req.Number);
        var taps=req.Op is "resume" or "resumeProject" ? [] : Inventory();
        if(req.Op=="createTap"){
            int n=NextNumber(taps);
            changingTaps.Add(n);
            try{Outside(()=>CreateTap(n));}
            finally{changingTaps.Remove(n);Monitor.PulseAll(gate);}
            return null;
        }
        if(req.Op=="removeTap"){
            var t=TapDevices.Scan().SingleOrDefault(x=>x.Number==req.Number&&x.Status=="free");
            Local.Require(t!=null&&!Held(t.Number),"TAP in uso, riservata o non gestita.");
            Local.Require(req.Revision==TapRevision(t),"La TAP è cambiata. Aggiornare l’elenco.");
            changingTaps.Add(t!.Number);
            try{Outside(()=>{lock(pnp)TapDevices.Remove(t.Number,t.Guid);});}
            finally{changingTaps.Remove(t.Number);Monitor.PulseAll(gate);}
            return null;
        }
        var project=req.ProjectId==Recovery.Id?Recovery:req.Snapshot;
        if(project==null){
            Local.Require(req.Op=="status"&&req.ProjectId==null,"Selezionare un progetto nella GUI.");
            return Status(null,[],taps,remote);
        }
        List<Station> stations;
        if(project==Recovery){
            stations=store.Slots.Where(kv=>kv.Value.Active!=null||kv.Value.Pin!=null||kv.Value.Npcap)
                .Select(kv=>new Station(kv.Key,kv.Value.Code+" · "+kv.Value.Project,kv.Value.Model,
                    kv.Value.Active?.Instance,kv.Value.Active?.Ip,null,kv.Value.Active?.UdpPort)).ToList();
            Local.Require(req.Op is "status" or "pause" or "resume" or "stop" or "restart" || req.Op=="pin"&&req.Number==null&&req.Mode==null,
                "Scegliere il progetto originale per questa operazione.");
        }else{
            project.Validate(req.ProjectId);
            stations=project.Stations;
        }
        if(req.Op=="status")return Status(project,stations,taps,remote,viewId);
        if(ProjectControl.Handles(req.Op))return BeginProject(req,project,taps);
        var station=stations.SingleOrDefault(x=>x.Id==req.StationId)??throw new OperatorError("AS non identificata.");
        return DispatchStation(req,project,station,taps);
    }

    ProjectControl.Vm ReadProjectVm(SimulationProject project,Station station,string? startRevision=null){
        string id=Key(project,station);
        bool busy=pending.ContainsKey(id)||pending.ContainsKey(project.StationKey(station));
        return new(station,store.Slots.GetValueOrDefault(id)?.Active?.Token,
            current.GetValueOrDefault(id,"stopped"),busy,!busy&&startRevision!=null,startRevision);
    }

    object BeginProject(Request req,SimulationProject project,List<TapRow> taps){
        StartOptions? options=null;
        if(req.Op is "startProject" or "startAllProject"){
            var installed=Firmware.Models().ToHashSet(StringComparer.Ordinal);
            options=new(installed,UnofficialPack.Models(),installed.Count!=0&&Vault.Present,PxcPack.Valid(),readNetwork(store));
        }
        bool queued=false;
        ProjectControl.Vm Read(Station station){
            var vm=ReadProjectVm(project,station);
            if(options==null||vm.Busy||vm.Session!=null||vm.State!="stopped")return vm;
            var id=Key(project,station);
            var slot=store.Slots.GetValueOrDefault(id);
            string model=station.Model.ToUpperInvariant();
            // L'avvio precedente può aver impegnato o creato una TAP. Nessuna
            // interrogazione dei processi QEMU durante la scelta successiva.
            if(queued&&!NetworkOptions.UsesNpcap(store,slot))taps=Inventory(reconcile:false);
            if(StartReason(project,model,slot,taps,options,HasDisk(id,slot))!=null)return vm;
            return vm with{CanStart=true,Revision=Revision(id,slot,vm.State,model,options.Network)};
        }
        var result=projectControl.Begin(gate,req,project,store.AutoStartDelaySeconds,Read,
            (target,action)=>DispatchStation(new(action,project.Id,target.Station.Id,Revision:target.Revision,
                Force:action=="start"&&req.Force),project,target.Station,taps,target.Session) is not false);
        queued=true;
        return result;
    }

    object? DispatchStation(Request req,SimulationProject project,Station station,List<TapRow> taps,string? session=null){
        Local.Require(req.ProjectId==project.Id,"Selezionare il progetto.");
        var id=Key(project,station);
        var canonical=project.StationKey(station);
        store.Slots.TryGetValue(id,out var slot);
        bool busy=pending.ContainsKey(id)||pending.ContainsKey(canonical);
        if(session!=null && (session!=slot?.Active?.Token || busy))return false;
        if(busy)throw new StationBusy();
        var state=current.GetValueOrDefault(id,"stopped");
        if(req.Op=="resume" && (slot?.Active==null || state=="running"))return false;
        string model=station.Model.ToUpperInvariant();
        Local.Require(!PackChanging(model,slot),"Aggiornamento del profilo in corso.");
        if(project!=Recovery&&UnofficialPack.IsCustom(model))
            Local.Require(UnofficialPack.Models().Contains(model),"Unofficial Pack non disponibile.");
        var network=slot?.Active==null?readNetwork(store):null;
        Local.Require(session!=null || req.Revision==Revision(id,slot,state,model,network),"Stato della AS cambiato. Aggiornare e verificare prima di riprovare.");
        if(req.Op=="setStationTuning"){
            Local.Require(CanTuneStation(project,model,slot),"Ottimizzazione non disponibile per questa AS.");
            // Stesso formato della GUI Linux. Su Windows TCG e affinità restano predefinite.
            bool? choice=req.Mode switch{
                "default,default,default"=>null,"default,default,on"=>true,"default,default,off"=>false,
                _=>throw new OperatorError("Ottimizzazione della AS non valida.")
            };
            if(slot?.FinCacheOverride==choice)return null;
            if(choice==true)RequireFinCache();
            bool added=slot==null;
            if(added)store.Slots[id]=slot=new(){Code=station.Code,Project=project.Name,Model=model};
            var previous=slot!.FinCacheOverride;
            slot.FinCacheOverride=choice;
            try{db.Save(store);}
            catch{slot.FinCacheOverride=previous;if(added)store.Slots.Remove(id);throw;}
            return null;
        }
        if(req.Op=="setStationProfile"){
            Local.Require(!project.Version.StartsWith("5.")&&state=="stopped"&&slot?.Active==null&&!(recovery!=null&&slot?.Startup!=null),
                "Fermare la AS e attendere la fine delle operazioni prima di cambiarne il profilo.");
            Local.Require(req.Mode is "default" or "siemens" or "pxc","Profilo di simulazione non valido.");
            Local.Require(!packTransfer&&UnofficialPack.Affects("PXC",model)&&PxcPack.Valid(),
                "Profilo alternativo non disponibile per questa AS.");
            if(req.Mode=="pxc"||req.Mode=="default"&&DefaultProfile=="pxc")UnofficialPack.RequirePxcProfile();
            var mode=req.Mode=="default"?null:req.Mode;
            if(slot?.ProfileMode==mode)return null;
            bool added=slot==null;
            if(added)store.Slots[id]=slot=new(){Code=station.Code,Project=project.Name,Model=model};
            var previous=slot!.ProfileMode;
            slot.ProfileMode=mode;
            try{db.Save(store);}
            catch{slot.ProfileMode=previous;if(added)store.Slots.Remove(id);throw;}
            return null;
        }
        if(slot==null){
            slot=new(){Code=station.Code,Project=project.Name,Model=model};store.Slots[id]=slot;
        }
        var op=new Operation(req.Op,station,slot);
        pending[canonical]=pending[id]=op;
        try{
            return StationCommand(req,project,id,state,model,taps,network,op);
        }finally{
            // Una stessa operazione può includere anche l'ID del vecchio archivio.
            foreach(var key in pending.Where(kv=>kv.Value==op).Select(kv=>kv.Key).ToArray())pending.Remove(key);
            Monitor.PulseAll(gate);
        }
    }

    object? StationCommand(Request req,SimulationProject project,string id,string state,string model,
        List<TapRow> taps,NetworkOptions? network,Operation op){
        var slot=op.Slot;
        var station=op.Station;
        if(req.Op is "pause" or "resume" or "restart" or "stop"){
            var active=slot.Active??throw new OperatorError("VM già chiusa.");
            Local.Require(state is "running" or "paused"||state=="fault"&&req.Op=="stop","Sessione da verificare.");
            Local.Require(!req.Force||req.Op=="stop"&&active.ForceStop,"Arresto forzato non richiesto.");
            bacnet.Forget(id);
            var reply=Outside(()=>MonitorWorker.Send(active,new(req.Force?"forceStop":req.Op)));
            if(active.ForceStop!=reply.ForceStop){active.ForceStop=reply.ForceStop;db.Save(store);}
            if(reply.Error!=null)throw new OperatorError(reply.Error);
            if(req.Op=="resume")Local.Require(reply.State is "running" or "stopped","Ripresa non confermata da QEMU.");
            if(req.Op=="restart"){active.SerialNumber=null;active.CurrentIp=null;active.PrimaryHint=null;active.BootUtc=DateTime.UtcNow.Ticks;}
            if(req.Op=="stop" || req.Op=="resume" && reply.State=="stopped"){
                Local.Require(reply.State=="stopped"&&reply.Pid==active.Pid&&!Alive(active.Pid,active.Started),"Attendere la chiusura del processo.");
                slot.Active=null;
                current.Remove(id);
            }else current[id]=reply.State;
            if(req.Op=="stop"||req.Op=="restart"||store.AutoStart){
                slot.Startup=PlanFor(slot,reply.State);
                db.Save(store);
                startupErrors.Remove(id);
            }
            return null;
        }
        if(slot.Active!=null || network==null)throw new OperatorError("AS già attiva o in verifica.");
        if(req.Op=="pin"){
            Local.Require(req.Mode==null||req.Mode=="npcap"&&req.Number==null,"Associazione non valida.");
            if(req.Mode=="npcap")Local.Require(network.DeviceId!=null&&network.Devices.Any(x=>x.Id==network.DeviceId),
                "Selezionare prima l’interfaccia Npcap.");
            if(req.Number is int n&&slot.Pin!=n)
                Local.Require(taps.Any(t=>t.Number==n&&t.Status=="free")&&!Held(n),"La TAP non è libera.");
            var old=(slot.Pin,slot.Npcap);
            try{slot.Pin=req.Number;slot.Npcap=req.Mode=="npcap";db.Save(store);}
            catch{(slot.Pin,slot.Npcap)=old;throw;}
            return null;
        }
        Local.Require(req.Op is "start" or "reset" or "export" or "import","Operazione non supportata.");
        Local.Require(!project.Version.StartsWith("5."),"Convertire prima il progetto in ABT Site.");
        if(req.Op=="reset"){
            ResetDisk(slot,id);
            startupErrors.Remove(id);
            return null;
        }
        if(req.Op is "export" or "import"){
            Local.Require(!UnofficialPack.IsCustom(model),"Archivi .abtsim non disponibili per questo modello.");
            var dialogs=archives??throw new OperatorError("Selezione dei file non disponibile.");
            bool export=req.Op=="export";
            if(export)Local.Require(slot.Generation!=null&&slot.FirmwareId!=null&&File.Exists(Firmware.Layer(id,slot.Generation,slot.DiskRoot)),
                "Disco della AS non disponibile per l’esportazione.");
            var file=Outside(()=>dialogs.Choose(export,station.Code));
            if(file==null)return new{cancelled=true};
            if(export){
                Outside(()=>StationArchive.Save(file,project.Name,station.Code,id,slot));
            }else{
                Outside(()=>Firmware.CheckSource(model));
                Local.Require(Vault.Present,"Chiave della base mancante.");
                var target=slot.Generation==null && slot.Pin==null && !slot.Npcap
                    ? Outside(()=>StationArchive.ImportKey(file,project,station,id,Firmware.VirtualSize())) : id;
                if(target!=id){
                    if(pending.ContainsKey(target))throw new StationBusy();
                    Local.Require(!store.Slots.ContainsKey(target),"L’identità della AS precedente è già in uso.");
                    pending[target]=op;
                }
                if(!PrepareDisk(slot,target,model,file,saved=>dialogs.Confirm(project.Name,station.Code,saved,slot.Generation!=null),id))
                    return new{cancelled=true};
            }
            return null;
        }
        Launch(id,model,taps,network,op,req.Force);
        return null;
    }

    void Launch(string id,string model,List<TapRow> taps,NetworkOptions network,Operation op,bool confirmed,AutoStartPlan? restore=null){
        var slot=op.Slot;
        var station=op.Station;
        Local.Require(UnofficialPack.IsCustom(model)||Vault.Present,"Chiave della base mancante.");
        var why=Reason(model,slot,taps,true,true);if(why!=null)throw new OperatorError(why);
        LanDevice? lan=null;
        TapRow? desired=null;
        if(NetworkOptions.UsesNpcap(store,slot)){
            if(network.Issue!=null)throw new OperatorError(network.Issue);
            Local.Require(restore==null?confirmed:restore.NpcapDevice!=null && restore.NpcapDevice==network.DeviceId,
                "Confermare il collegamento alla rete di simulazione.");
            lan=NetworkOptions.RequireOnline(network.DeviceId!);
            bool Conflict(string? ip,int? instance)=>
                station.Ip is not (null or "" or "0.0.0.0")&&ip==station.Ip ||
                station.Instance is >=0 and <4194303&&instance==station.Instance;
            Local.Require(!store.Slots.Values.Any(x=>x.Active is {Npcap:true} vm&&vm.DeviceId==lan.Id&&Conflict(vm.Ip,vm.Instance))
                && !pending.Values.Any(p=>p.Adapter==lan.Id&&Conflict(p.Station.Ip,p.Station.Instance)),
                "IP o istanza BACnet già in uso da una simulazione sulla stessa interfaccia.");
            op.Adapter=lan.Id;
        }else{
            Local.Require(restore?.NpcapDevice==null,"Modalità di collegamento cambiata. Verificare la rete e avviare manualmente.");
            desired=slot.Pin is int pin?taps.Single(t=>t.Number==pin):taps.FirstOrDefault(t=>t.Status=="free");
            Local.Require(restore==null||desired is {Status:"free" or "reserved"},"Nessuna TAP disponibile per l’avvio automatico.");
            int n=desired?.Number??NextNumber(taps);
            Local.Require(slot.Pin==n || !Held(n),"La TAP non è disponibile.");
            op.Tap=n;
        }
        Outside(()=>Firmware.CheckSource(model));
        if(restore!=null){
            if(!store.AutoStart||disposed)return;
            Local.Require(slot.Generation!=null&&slot.Generation==restore.Generation,"Il disco memorizzato è cambiato.");
        }
        if(slot.Generation==null){
            try{PrepareDisk(slot,id,model);}
            catch(IOException e){throw new OperatorError($"{station.Code} — preparazione disco e preavvio QEMU. {Local.Error(e)}");}
        }
        Local.Require(File.Exists(Firmware.Layer(id,slot.Generation!,slot.DiskRoot)),"Disco della AS non trovato. Verificare lo stato locale.");
        if(lan!=null){Start(slot,id,null,station,lan);return;}
        int number=op.Tap!.Value;
        TapDevice? adapter;
        try{
            adapter=Outside(()=>desired==null||desired.Status=="missing"
                ?CreateTap(number)
                :TapDevices.Scan().FirstOrDefault(t=>t.Number==number&&TapRevision(t)==desired.Revision&&t.Status=="free"));
        }catch(IOException e){throw new OperatorError($"{station.Code} — verifica {Alias(number)}. {Local.Error(e)}");}
        catch(InvalidOperationException e){throw new OperatorError($"{station.Code} — {e.Message}");}
        Local.Require(adapter!=null && adapter.Status=="free" && !store.Slots.Values.Any(x=>x!=slot&&(x.Pin==number||x.Active?.Tap==number)),"La TAP non è disponibile.");
        if(restore!=null&&(!store.AutoStart||disposed))return;
        try{Start(slot,id,adapter!,station);}
        catch(IOException e){throw new OperatorError($"{station.Code} — collegamento al processo QEMU su {adapter!.Name}. {Local.Error(e)}");}
    }
    void ResetDisk(Slot slot,string id){
        var previous=slot.Generation??throw new OperatorError("La AS è già allo stato iniziale.");
        var startup=slot.Startup;
        var firmware=slot.FirmwareId;
        var folder=slot.DiskRoot;
        if(folder!=null)Outside(()=>DiskStorage.CheckFolder(folder));
        // Prima rendere persistente lo stato senza disco. Un errore SQLite non
        // deve mai far perdere il file puntato dal registro.
        slot.Generation=null;slot.FirmwareId=null;slot.DiskRoot=null;slot.Startup=null;
        try{db.Save(store);}
        catch{slot.Generation=previous;slot.FirmwareId=firmware;slot.DiskRoot=folder;slot.Startup=startup;throw;}
        try{Outside(()=>Firmware.DeleteLayer(id,previous,folder));}
        catch{
            slot.Generation=previous;slot.FirmwareId=firmware;slot.DiskRoot=folder;
            if(store.AutoStart)slot.Startup=startup;
            try{db.Save(store);}
            catch{
                slot.Generation=null;slot.FirmwareId=null;slot.DiskRoot=null;slot.Startup=null;
                throw new OperatorError("Disco non eliminato e registro non ripristinato. Verificare i dati locali prima di avviare.");
            }
            throw;
        }
        bacnet.Forget(id);
    }

    // Al primo Avvia prepara un disco vuoto. Importa prepara invece una
    // generazione separata e mantiene intatta quella precedente fino al commit.
    bool PrepareDisk(Slot slot,string id,string model,string? file=null,Func<DateTimeOffset,bool>? confirm=null,string? originalId=null){
        var oldModel=slot.Model;
        var previous=slot.Generation;
        var startup=slot.Startup;
        var oldFirmware=slot.FirmwareId;
        var oldFolder=slot.DiskRoot;
        var folder=Outside(storage.NewDiskFolder);
        if(previous!=null&&oldFolder!=null)Outside(()=>DiskStorage.CheckFolder(oldFolder));
        var gen=Guid.NewGuid().ToString("N");
        bool committed=false,moved=false;
        try{
            bool ready=Outside(()=>{
                if(file==null)Firmware.CreateLayer(id,gen,model,folder);
                else{
                    var saved=StationArchive.Restore(file,id,gen,model,folder);
                    if(confirm==null||!confirm(saved))return false;
                    Firmware.CheckLayer(id,gen,folder);
                }
                using var g=new Guest(Firmware.Layer(id,gen,folder),Firmware.Mac(id),null,model);
                Local.Require(g.State()=="prelaunch","Immagine non pronta.");
                return true;
            });
            if(!ready)return false;
            slot.Generation=gen;slot.DiskRoot=folder;slot.FirmwareId=Firmware.Fingerprint(model);slot.Model=model;slot.Startup=null;
            // Una seconda AS può salvare l'intero registro durante la prova del disco.
            // Pubblicare l'eventuale identità precedente solo al commit.
            if(originalId!=null&&originalId!=id){
                store.Slots.Add(id,slot);
                store.Slots.Remove(originalId);
                moved=true;
            }
            db.Save(store);
            committed=true;
            startupErrors.Remove(originalId??id);
        }finally{
            if(!committed){
                if(moved){store.Slots.Remove(id);store.Slots.Add(originalId!,slot);}
                slot.Generation=previous;slot.DiskRoot=oldFolder;slot.FirmwareId=oldFirmware;slot.Model=oldModel;
                if(store.AutoStart)slot.Startup=startup;
                Outside(()=>Firmware.DeleteLayer(id,gen,folder));
            }
        }
        bacnet.Forget(id);
        if(previous!=null){
            try{Outside(()=>Firmware.DeleteLayer(id,previous,oldFolder));}
            catch{throw new OperatorError("Importazione riuscita. Il vecchio disco non è stato eliminato.");}
        }
        return true;
    }
    void Start(Slot slot,string id,TapDevice? device,Station station,LanDevice? lan=null){
        var session=new Session{Profile=Profile(slot.Model,slot),Tap=device?.Number,DeviceId=lan?.Id??device!.Guid,Npcap=lan!=null,NetworkName=lan?.Name,Ip=station.Ip,Instance=station.Instance,UdpPort=station.UdpPort};
        session.FinCache=UnofficialPack.IsCustom(slot.Model)&&(slot.FinCacheOverride??store.Pxg3FinCache)&&FinCatalog.Available;
        session.FinCacheMinutes=store.Pxg3FinCacheMinutes;
        slot.LastRun=session.Token;
        using var worker=Outside(()=>VmProcess.StartMonitor(session));
        slot.Active=session;
        try{
            db.Save(store); // no launch request before this reservation is durable
            var res=Outside(()=>MonitorWorker.Send(session,new("start",id,slot.Generation,slot.FirmwareId,session.Tap,session.DeviceId,slot.Model,session.Npcap,slot.DiskRoot,session.Profile,session.FinCache,session.FinCacheMinutes)));
            if(res.Error!=null)throw new OperatorError(res.Error);
            session.Pid=res.Pid;session.Started=res.Started;
            if(res.State=="running")slot.Startup=PlanFor(slot,res.State);
            db.Save(store);
            Local.Require(res.State=="running","Attendere la verifica dello stato.");
            startupErrors.Remove(id);
        }catch{
            if(Outside(()=>worker.WaitForExit(600))&&!Alive(session.Pid,session.Started)){
                slot.Active=null;db.Save(store);
            }
            throw;
        }
    }
}
