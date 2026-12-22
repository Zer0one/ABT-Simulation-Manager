namespace AbtSim;

internal sealed partial class Engine
{
    // Impostazioni dell'Helper, indipendenti dalla GUI che le modifica.
    // I file delle versioni precedenti contengono soltanto Enabled.
    const int DefaultDelaySeconds=3;
    sealed record AutoStartSettings(bool Enabled,int DelaySeconds=DefaultDelaySeconds);
    sealed record AutoStation(Station Station,string Bridge);
    static string AutoStartFile=>Path.Combine(Local.Root,"auto-start.json");
    bool autoEnabled,autoBusy;
    int autoDelaySeconds=DefaultDelaySeconds;
    readonly Dictionary<string,string> autoIssues=new();

    object AutoStartInfo()=>new {
        enabled=autoEnabled, count=autoEnabled?slots.Values.Count(s=>s.Restore!=null):0,
        busy=autoBusy, issue=autoIssues.Count==0?null:string.Join(" · ",autoIssues.Values),
        delaySeconds=autoDelaySeconds
    };

    void LoadAutoStart()
    {
        try {
            var settings=PrivateSettings.Load<AutoStartSettings>(AutoStartFile);
            if(settings==null)return;
            if(settings.DelaySeconds is <0 or >300)throw new InvalidDataException();
            autoEnabled=settings.Enabled;
            autoDelaySeconds=settings.DelaySeconds;
        }
        catch(Exception) { autoIssues[""]="Impostazione di avvio automatico illeggibile. Riconfigurarla dalla GUI."; }
    }

    object SetAutoStart(string? mode,int? number)
    {
        if(mode=="delay"){
            Local.Require(number is >=0 and <=300,"Indicare un intervallo da 0 a 300 secondi.");
            int seconds=number!.Value;
            PrivateSettings.Save(AutoStartFile,new AutoStartSettings(autoEnabled,seconds));
            autoDelaySeconds=seconds;
            Monitor.PulseAll(gate);
            return AutoStartInfo();
        }
        Local.Require(number==null && mode is "on" or "off","Scelta di avvio automatico non valida.");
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
        PrivateSettings.Save(AutoStartFile,new AutoStartSettings(enable,autoDelaySeconds));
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

    // Monitor.Wait rilascia gate. A ogni risveglio va ricontrollata anche
    // la AS, che nel frattempo può essere stata avviata o rimossa dalla GUI.
    bool WaitForAutoStart(string id,long? previousEnd)
    {
        while(autoEnabled && !closed && !operations.ContainsKey(id) &&
              slots.TryGetValue(id,out var slot) && slot.Restore!=null){
            if(active.TryGetValue(id,out var live)){
                if(live.State=="paused")RememberRunning(id,live);
                if(live.State=="fault")autoIssues[id]=slot.Code+" · Verificare la sessione esistente.";
                return false;
            }
            if(previousEnd==null)return true;
            long remaining=previousEnd.Value+autoDelaySeconds*1000L-Environment.TickCount64;
            if(remaining<=0)return true;
            Monitor.Wait(gate,(int)remaining);
        }
        return false;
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
                long? previousEnd=null;
                foreach(string id in ids){
                    if(!autoEnabled || closed)break;
                    if(!WaitForAutoStart(id,previousEnd))continue;
                    var slot=slots[id];
                    var station=slot.Restore!.Station;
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
                        try { StartStation(null,station,id,Revision(id,station,"stopped"),slot); }
                        finally { previousEnd=Environment.TickCount64; }
                    }catch(Exception e){
                        if(autoEnabled && !closed)autoIssues[id]=slot.Code+" · "+Local.Error(e);
                    }finally{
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
