namespace AbtSim;

// Tutti gli accessi allo stato avvengono sotto il gate dell'Helper.
// Il token identifica una singola esecuzione QEMU, anche a parità di AS e disco.
internal sealed class ProjectControl
{
    internal sealed record Vm(Station Station, string? Session, string State, bool Busy);
    sealed class Group
    {
        internal readonly Dictionary<string,string> Paused = new();
        internal string? Operation, JobId;
        internal int Completed, Total, Failed, Skipped;
        internal string Message = "";
    }

    readonly Dictionary<string,Group> groups = new();
    readonly CancellationTokenSource closing = new();
    internal bool Busy => groups.Values.Any(g => g.Operation != null);
    internal void Close() => closing.Cancel();
    internal static bool Handles(string command) =>
        command is "pauseProject" or "resumeProject" or "restartProject" or "stopProject";

    static string Revision(string id, Group? group, Vm[] rows) =>
        Local.Hash(id + "|" + group?.JobId + "|" + string.Join("|", rows.Select(r =>
            $"{r.Station.Id}/{r.Session}/{r.State}/{r.Busy}")));

    static bool Eligible(Vm vm, string action) =>
        !vm.Busy && vm.Session != null && action switch {
            "pause" or "restart" => vm.State=="running",
            "resume" => vm.State=="paused",
            "stop" => vm.State is "running" or "paused",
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
        return new {
            canPause=running && remembered==0, canResume=idle && remembered>0,
            canStop=idle && rows.Any(vm=>Eligible(vm,"stop")), canRestart=running,
            remembered, revision=Revision(project.Id,group,rows),
            operation=group?.Operation, completed=group?.Completed ?? 0, total=group?.Total ?? 0,
            failed=group?.Failed ?? 0, skipped=group?.Skipped ?? 0,
            message=group?.Message ?? "", jobId=group?.JobId
        };
    }

    internal object Begin(object gate, Request request, SimulationProject project, int delaySeconds,
        Func<Station,Vm> read, Action<Station,string> execute)
    {
        Local.Require(Handles(request.Op) && request.StationId == null && !request.Force &&
            project.Id != SimulationProject.Sessions && request.ProjectId==project.Id,
            "Selezionare un progetto per il comando collettivo.");
        var rows=project.Stations.Select(read).ToArray();
        var group=groups.GetValueOrDefault(project.Id) ?? new Group();
        Local.Require(group.Operation==null, "Operazione sul progetto già in corso.");
        Local.Require(request.Revision==Revision(project.Id,group,rows),
            "Stato del progetto cambiato. Aggiornare la vista e riprovare.");
        string action=request.Op[..^"Project".Length];
        bool resume=action=="resume";
        Local.Require(action!="pause" || group.Paused.Count==0, "Riprendere prima la pausa di progetto.");
        // Per Riprendi si considera soltanto la lista originale, incluse le
        // sessioni nel frattempo fermate o riprese a mano. Nessun avvio implicito.
        var targets=resume
            ? rows.Where(v=>group.Paused.ContainsKey(v.Station.Id))
                .Select(v=>v with {Session=group.Paused[v.Station.Id]}).ToArray()
            : rows.Where(v=>Eligible(v,action)).ToArray();
        Local.Require(resume ? group.Paused.Count>0 : targets.Length>0, "Nessuna AS disponibile per il comando.");
        groups[project.Id]=group;
        group.JobId=Guid.NewGuid().ToString("N");
        group.Operation=request.Op;
        group.Completed=group.Failed=group.Skipped=0;
        group.Total=resume ? group.Paused.Count : targets.Length;
        group.Message="";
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
                            var now=read(target.Station);
                            if(now.Session!=target.Session || !Eligible(now,action)){
                                group.Skipped++;
                                if(resume && now.Session==target.Session && (now.Busy || now.State is not ("running" or "stopped")))
                                    group.Paused[id]=target.Session!;
                            }else{
                                // Stessa prenotazione e stessi comandi QMP della singola AS.
                                // execute rilascia gate durante l'I/O, senza bloccare la GUI.
                                execute(target.Station,action);
                                if(action=="pause")group.Paused[id]=target.Session!;
                                if(action=="stop")group.Paused.Remove(id);
                                delay=action=="restart" && delaySeconds>0 && i+1<targets.Length;
                            }
                        }catch(Exception){
                            group.Failed++;
                            if(failures.Count<4)failures.Add(target.Station.Code);
                            if(resume)group.Paused[id]=target.Session!;
                        }
                        group.Completed++;
                    }
                    if(delay)await Task.Delay(TimeSpan.FromSeconds(delaySeconds),closing.Token);
                }
            }catch(OperationCanceledException) when(closing.IsCancellationRequested){}
            finally{
                lock(gate){
                    string label=action switch {"pause"=>"Pausa", "resume"=>"Ripresa", "restart"=>"Riavvio", _=>"Arresto"};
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
