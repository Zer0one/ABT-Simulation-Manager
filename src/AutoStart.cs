namespace AbtSim;

internal sealed partial class Manager
{
    readonly Dictionary<string,string> startupErrors=new();
    CancellationTokenSource? recovery;
    bool startupChecked;

    AutoStartPlan? PlanFor(Slot slot,string? state)=>
        store.AutoStart && state=="running" && slot.Active is {Pid:>0,Started:>0} vm && slot.Generation is string generation
            ?new(generation,vm.Ip,vm.Instance,vm.UdpPort,vm.Npcap?vm.DeviceId:null)
            :null;

    object AutoStartInfo()
    {
        string? issue=store.AutoStart?HelperLogin.Issue():null;
        if(startupErrors.Count>0){
            var problems=string.Join(" · ",startupErrors.Values.Take(3));
            if(startupErrors.Count>3)problems+=$" · Altre AS da verificare {startupErrors.Count-3}.";
            issue=issue==null?problems:issue+" "+problems;
        }
        return new{enabled=store.AutoStart,count=store.Slots.Values.Count(s=>s.Startup!=null),busy=recovery!=null,issue};
    }

    object SetAutoStart(string? mode)
    {
        Local.Require(mode is "on" or "off","Scelta di avvio automatico non valida.");
        bool enabled=mode=="on";
        if(enabled==store.AutoStart)return AutoStartInfo();
        if(enabled){
            Local.Require(!Busy,"Attendere la fine delle operazioni sulle AS.");
            Reconcile();
        }
        var old=store.Slots.Values.Select(s=>(Slot:s,s.Startup)).ToArray();
        HelperLogin.Set(enabled);
        store.AutoStart=enabled;
        foreach(var (id,slot) in store.Slots)slot.Startup=PlanFor(slot,current.GetValueOrDefault(id));
        try{db.Save(store);}
        catch{
            store.AutoStart=!enabled;
            foreach(var entry in old)entry.Slot.Startup=entry.Startup;
            HelperLogin.Set(!enabled);
            throw;
        }
        startupErrors.Clear();
        if(!enabled)recovery?.Cancel();
        return AutoStartInfo();
    }

    // Chiamato una volta dal Tray. Una perdita di connessione, un refresh o
    // l'attivazione dell'opzione durante la sessione non lanciano altre VM.
    internal Task RecoverAtStartup(Func<bool>? closing=null)
    {
        lock(gate){
            if(disposed||startupChecked)return Task.CompletedTask;
            startupChecked=true;
            if(!store.AutoStart)return Task.CompletedTask;
            var ids=store.Slots.Where(kv=>kv.Value.Startup!=null).Select(kv=>kv.Key).ToArray();
            if(ids.Length==0)return Task.CompletedTask;
            recovery=new CancellationTokenSource();
            var cancel=recovery.Token;
            return Task.Run(async()=>{
                try{
                    // Riaggancio unico anche con molte VM già accese.
                    lock(gate){
                        if(disposed||cancel.IsCancellationRequested)return;
                        Reconcile();
                    }
                    long nextLaunch=0;
                    foreach(var id in ids){
                        int delay;
                        do{
                            lock(gate){
                                if(disposed||cancel.IsCancellationRequested)return;
                                // Non cambiare l'elenco mostrato dal Tray durante la conferma di uscita.
                                try{delay=closing?.Invoke()==true?150:RestoreStation(id,ref nextLaunch);}
                                catch(Exception error){
                                    delay=0;
                                    if(store.AutoStart)startupErrors[id]=store.Slots[id].Code+" · "+Local.Error(error);
                                }
                            }
                            if(delay>0)await Task.Delay(delay,cancel);
                        }while(delay>0);
                    }
                }catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
                catch(Exception error){
                    lock(gate)if(store.AutoStart)startupErrors[""]=Local.Error(error);
                }
                finally{
                    lock(gate){
                        recovery.Dispose();
                        recovery=null;
                        Monitor.PulseAll(gate);
                    }
                }
            });
        }
    }

    // Durante l'attesa non trattenere gate né riservare la TAP. Al risveglio
    // ricontrollare disco, sessione e configurazione prima di avviare.
    int RestoreStation(string id,ref long nextLaunch)
    {
        if(pending.ContainsKey(id)||!store.Slots.TryGetValue(id,out var slot)||slot.Startup is not {} plan)return 0;
        if(slot.Active!=null){
            Local.Require(current.GetValueOrDefault(id) is "running" or "paused","Sessione esistente da verificare.");
            return 0;
        }
        Local.Require(slot.Generation!=null&&slot.Generation==plan.Generation&&
            File.Exists(Firmware.Layer(id,plan.Generation,slot.DiskRoot)),"Disco assente o diverso dall’ultimo avvio.");
        long remaining=nextLaunch-Environment.TickCount64;
        if(remaining>0)return (int)remaining;
        var taps=Inventory();
        var station=new Station(id,slot.Code,slot.Model,plan.Instance,plan.Ip,null,plan.UdpPort);
        var operation=new Operation("start",station,slot);
        pending.Add(id,operation);
        try{
            Launch(id,slot.Model,taps,readNetwork(store),operation,false,plan);
            return 0;
        }finally{
            nextLaunch=Environment.TickCount64+3000;
            pending.Remove(id);
            Monitor.PulseAll(gate);
        }
    }
}
