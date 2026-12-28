namespace AbtSim;

// Tutti gli accessi allo stato avvengono sotto il gate dell'Helper.
// Il token identifica una singola esecuzione QEMU, anche a parità di AS e disco.
internal sealed class ProjectControl
{
    internal sealed record Vm(Station Station, string? Session, string State, bool Busy,
        bool CanStart=false, string? Revision=null);
    sealed class Group
    {
        internal readonly Dictionary<string,Vm> Paused = new();
        // Una VM fermata non ha più una sessione. Conserviamo solo l'ID di progetto della AS.
        internal readonly HashSet<string> Stopped = new();
        internal string? Operation, JobId;
        internal int Completed, Total, Failed, Skipped;
        internal string Message = "";
    }

    readonly Dictionary<string,Group> groups = new();
    readonly CancellationTokenSource closing = new();
    internal bool Busy => groups.Values.Any(g => g.Operation != null);
    internal void Close() => closing.Cancel();
    internal static bool Handles(string command) =>
        command is "pauseProject" or "resumeProject" or "restartProject" or "stopProject" or "startProject" or "startAllProject";

    // Il primo campo identifica il comando collettivo, il secondo lo stato delle AS.
    static string Revision(string id, Group? group, Vm[] rows, bool start=false) =>
        group?.JobId + ":" + Local.Hash(id + "|" + string.Join("|", rows.Select(r =>
            $"{r.Station.Id}/{r.Session}/{r.State}/{r.Busy}" + (start && r.CanStart ? $"/start/{r.Revision}" : ""))));

    static bool Eligible(Vm vm, string action) =>
        !vm.Busy && action switch {
            "start" => vm.Session==null && vm.State=="stopped" && vm.CanStart,
            "pause" or "restart" => vm.Session!=null && vm.State=="running",
            "stop" => vm.Session!=null && vm.State is "running" or "paused",
            _ => false
        };

    internal object? Status(SimulationProject? project, Func<Station, Vm> read)
    {
        if(project == null || project.Id == SimulationProject.Sessions) return null;
        var rows=project.Stations.Select(read).ToArray();
        var group=groups.GetValueOrDefault(project.Id);
        bool idle=group?.Operation == null;
        int remembered=group?.Paused.Count ?? 0;
        bool running=idle && rows.Any(vm=>Eligible(vm,"pause"));
        var startableIds=rows.Where(v=>Eligible(v,"start")).Select(v=>v.Station.Id).ToArray();
        string[] rememberedIds=group==null ? [] : startableIds.Where(group.Stopped.Contains).ToArray();
        return new {
            canPause=running && remembered==0, canResume=idle && remembered>0,
            canStop=idle && rows.Any(vm=>Eligible(vm,"stop")), canRestart=running,
            canStart=idle && rememberedIds.Length>0, canStartAll=idle && startableIds.Length>0,
            stopped=rows.Count(v=>v.Session==null && group?.Stopped.Contains(v.Station.Id)==true),
            startableIds, rememberedIds, startRevision=Revision(project.Id,group,rows,true),
            remembered, revision=Revision(project.Id,group,rows),
            operation=group?.Operation, completed=group?.Completed ?? 0, total=group?.Total ?? 0,
            failed=group?.Failed ?? 0, skipped=group?.Skipped ?? 0,
            message=group?.Message ?? "", jobId=group?.JobId
        };
    }

    internal object Begin(object gate, Request request, SimulationProject project, int delaySeconds,
        Func<Station,Vm> read, Func<Vm,string,bool> execute)
    {
        bool selection=request.Op=="startAllProject";
        bool start=selection || request.Op=="startProject";
        Local.Require(Handles(request.Op) && request.StationId == null && (!request.Force || start) &&
            (selection || request.StationIds==null) &&
            project.Id != SimulationProject.Sessions && request.ProjectId==project.Id,
            "Selezionare un progetto per il comando collettivo.");
        var group=groups.GetValueOrDefault(project.Id) ?? new Group();
        Local.Require(group.Operation==null, "Operazione sul progetto già in corso.");
        string action=start ? "start" : request.Op[..^"Project".Length];
        bool resume=action=="resume";
        // Riprendi si riferisce alla pausa di progetto. I comandi manuali sulle
        // singole AS non invalidano la lista e non richiedono un nuovo inventario.
        var rows=resume ? [] : project.Stations.Select(read).ToArray();
        Local.Require(resume
            ? group.JobId!=null && request.Revision?.StartsWith(group.JobId+":",StringComparison.Ordinal)==true
            : request.Revision==Revision(project.Id,group,rows,start),
            "Stato del progetto cambiato. Aggiornare la vista e riprovare.");
        Local.Require(action!="pause" || group.Paused.Count==0, "Riprendere prima la pausa di progetto.");
        var ids=group.Stopped;
        if(selection){
            // Una lista mancante, vuota o non più valida non deve mai significare "tutte".
            ids=request.StationIds?.ToHashSet() ?? [];
            Local.Require(ids.Count>0 && ids.Count==request.StationIds?.Length &&
                ids.IsSubsetOf(rows.Where(v=>Eligible(v,"start")).Select(v=>v.Station.Id)),
                "Selezione delle AS non valida. Aggiornare la vista e riprovare.");
        }
        // Per Riprendi si considera soltanto la lista originale, incluse le
        // sessioni nel frattempo fermate o riprese a mano. Nessun avvio implicito.
        var targets=resume
            ? project.Stations.Where(s=>group.Paused.ContainsKey(s.Id))
                .Select(s=>group.Paused[s.Id] with {Station=s}).ToArray()
            : rows.Where(v=>Eligible(v,action) && (!start || ids.Contains(v.Station.Id))).ToArray();
        Local.Require(resume ? group.Paused.Count>0 : targets.Length>0, "Nessuna AS disponibile per il comando.");
        groups[project.Id]=group;
        group.JobId=Guid.NewGuid().ToString("N");
        group.Operation=request.Op;
        group.Completed=group.Failed=group.Skipped=0;
        group.Total=resume ? group.Paused.Count : targets.Length;
        group.Message="";
        if(start)group.Stopped.ExceptWith(rows.Where(v=>v.Session!=null).Select(v=>v.Station.Id));
        if(action=="stop")group.Stopped.Clear();
        if(resume){
            // Le AS uscite dal progetto non sono più comandabili da questa vista.
            group.Skipped=group.Completed=group.Total-targets.Length;
            group.Paused.Clear();
        }
        _=Task.Run(async ()=>{
            var failures=new List<string>();
            try {
                for(int i=0;i<targets.Length;i++){
                    var target=targets[i];
                    bool delay=false;
                    lock(gate){
                        if(closing.IsCancellationRequested)break;
                        string id=target.Station.Id;
                        try{
                            // Il comando individuale è idempotente e protegge l'identità della sessione.
                            var current=resume ? target : read(target.Station);
                            if((!resume && !Eligible(current,action)) || (start && current.Revision!=target.Revision) ||
                                !execute(start ? current : target,action))
                                group.Skipped++;
                            else{
                                if(action=="pause")group.Paused[id]=target;
                                if(action=="stop"){
                                    group.Paused.Remove(id);
                                    group.Stopped.Add(id);
                                }
                                if(start)group.Stopped.Remove(id);
                                delay=(start || action=="restart") && delaySeconds>0 && i+1<targets.Length;
                            }
                        }catch(Exception){
                            group.Failed++;
                            if(failures.Count<4)failures.Add(target.Station.Code);
                        }
                        group.Completed++;
                    }
                    if(delay)await Task.Delay(TimeSpan.FromSeconds(delaySeconds),closing.Token);
                }
            }catch(OperationCanceledException) when(closing.IsCancellationRequested){}
            finally{
                lock(gate){
                    string label=action switch {"pause"=>"Pausa", "resume"=>"Ripresa", "restart"=>"Riavvio", "start"=>"Avvio", _=>"Arresto"};
                    group.Message=$"{label} progetto · {group.Completed-group.Skipped-group.Failed} di {group.Total} AS";
                    if(group.Skipped!=0)group.Message+=$" · {group.Skipped} ignorate";
                    if(group.Failed!=0)group.Message+=$" · {group.Failed} errori ({string.Join(", ",failures)})";
                    if(action=="stop" && group.Failed==0 && group.Skipped==0)group.Paused.Clear();
                    group.Operation=null;
                    Monitor.PulseAll(gate);
                }
            }
        });
        return new {jobId=group.JobId,group.Total};
    }
}
