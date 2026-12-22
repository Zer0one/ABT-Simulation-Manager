namespace AbtSim;

internal sealed partial class Engine
{
    // L'opzione è locale all'Helper. Le sole stazioni da riprendere sono
    // salvate con il disco, indipendentemente da progetto aperto e sessione.
    sealed record AutoStartSettings(bool Enabled);
    sealed record AutoStation(Station Station,string Bridge);
    static string AutoStartFile=>Path.Combine(Local.Root,"auto-start.json");
    bool autoEnabled,autoBusy;
    readonly Dictionary<string,string> autoIssues=new();

    object AutoStartInfo()=>new {
        enabled=autoEnabled, count=autoEnabled?slots.Values.Count(s=>s.Restore!=null):0,
        busy=autoBusy, issue=autoIssues.Count==0?null:string.Join(" · ",autoIssues.Values)
    };

    void LoadAutoStart()
    {
        try { autoEnabled=PrivateSettings.Load<AutoStartSettings>(AutoStartFile)?.Enabled==true; }
        catch(Exception) { autoIssues[""]="Impostazione di avvio automatico illeggibile. Riconfigurarla dalla GUI locale."; }
    }

    object SetAutoStart(string? mode)
    {
        Local.Require(mode is "on" or "off","Scelta di avvio automatico non valida.");
        bool enable=mode=="on";
        if(enable==autoEnabled && !autoIssues.ContainsKey(""))return AutoStartInfo();
        if(enable){
            // Le sessioni aperte con le versioni precedenti non registravano il bridge.
            if(slots.Values.Any(slot=>slot.Lease is {Bridge:null})){
                WithBridge(RefreshBridge);
                Local.Require(network.Issue==null,"Controllare il bridge prima di abilitare l’avvio automatico.");
            }
            Local.Require(!autoBusy && operations.Count==0,"Attendere la fine dei comandi sulle AS.");
            // Un'unica scrittura del registro prima dell'abilitazione. Dopo
            // un'interruzione in questa fase l'opzione rimane disattivata.
            var next=slots.ToDictionary(x=>x.Key,x=>x.Value with {
                Restore=active.GetValueOrDefault(x.Key) is {State:"running"} vm ?
                    new AutoStation(vm.Station,x.Value.Lease!.Bridge??network.DeviceId) : null
            });
            PrivateSettings.Save(registry,next);
            foreach(var pair in next)slots[pair.Key]=pair.Value;
        }
        PrivateSettings.Save(AutoStartFile,new AutoStartSettings(enable));
        autoEnabled=enable;
        autoIssues.Clear();
        if(!enable){
            Monitor.PulseAll(gate);
            var next=slots.ToDictionary(x=>x.Key,x=>x.Value with {Restore=null});
            PrivateSettings.Save(registry,next);
            foreach(var pair in next)slots[pair.Key]=pair.Value;
        }
        return AutoStartInfo();
    }

    void RememberRunning(string id,VmControl vm)
    {
        var slot=slots[id];
        AutoStation? restore=vm.State=="running" ? new(vm.Station,slot.Lease!.Bridge??network.DeviceId) : null;
        if(slot.Restore!=restore)Save(id,slot with {Restore=restore});
        autoIssues.Remove(id);
    }

    void QueueAutoStart()
    {
        if(!autoEnabled)return;
        var ids=slots.Where(x=>x.Value.Restore!=null).Select(x=>x.Key).ToArray();
        if(ids.Length==0)return;
        autoBusy=true;
        _=Task.Run(()=>RestoreStations(ids));
    }

    void RestoreStations(string[] ids)
    {
        lock(gate){
            try{
                // Al boot il bridge può stare ancora ripristinando le TAP.
                // Attesa limitata al servizio, un solo tentativo per AS.
                for(int n=0; n<10 && autoEnabled && !closed; n++){
                    WithBridge(RefreshBridge);
                    if(network.Revision.Length!=0)break;
                    Monitor.Wait(gate,500);
                }
                long next=0;
                foreach(string id in ids){
                    while(autoEnabled && !closed && next>Environment.TickCount64)
                        Monitor.Wait(gate,(int)Math.Max(1,next-Environment.TickCount64));
                    if(!autoEnabled || closed)break;
                    if(!slots.TryGetValue(id,out var slot) || slot.Restore?.Station is not Station station ||
                       operations.ContainsKey(id))continue;
                    if(active.TryGetValue(id,out var live)){
                        if(live.State=="paused")RememberRunning(id,live);
                        if(live.State=="fault")autoIssues[id]=slot.Code+" · Verificare la sessione esistente.";
                        continue;
                    }
                    operations.Add(id,"start");
                    try {
                        SimulationProject.CheckStations([station]);
                        Local.Require(slot.Firmware!=null && File.Exists(Disk(id)),
                            "Disco AS assente. Recuperarlo o usare Ripristina.");
                        Local.Require(station.Code==slot.Code && string.Equals(station.Model,slot.Model,StringComparison.OrdinalIgnoreCase),
                            "Identità della AS non coerente con il disco.");
                        Local.Require(network.DeviceId==slot.Restore.Bridge,"Bridge cambiato. Avviare la AS manualmente.");
                        // L'ID del disco include già l'identità di progetto,
                        // anche per gli archivi storici e i progetti remoti.
                        StartStation(null,station,id,Revision(id,station,"stopped"),slot);
                    }catch(Exception e){
                        if(autoEnabled && !closed)autoIssues[id]=slot.Code+" · "+Local.Error(e);
                    }finally{
                        next=Environment.TickCount64+3000;
                        operations.Remove(id);
                        Monitor.PulseAll(gate);
                    }
                }
            }catch(Exception e){
                if(autoEnabled && !closed)autoIssues[""]="Avvio automatico interrotto. "+Local.Error(e);
            }finally{
                autoBusy=false;
                Monitor.PulseAll(gate);
            }
        }
    }
}
