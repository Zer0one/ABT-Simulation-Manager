using System.Text.Json;
using System.Text.Json.Nodes;

namespace AbtSim;

internal sealed class ProjectSelection
{
    public string? RootOverride{get;set;}
    public string? LastProjectId{get;set;}
    public string? ArchivePath{get;set;}
    public DirectoryDrop? Dropped{get;set;}
}

// Una selezione per profilo GUI. Non cambia insieme al destinatario dei comandi VM.
internal sealed class GuiProjects
{
    readonly string? file;
    readonly Func<string?> pick;
    readonly Func<string,string?> pickFolder;
    ProjectSelection selection;
    ProjectCatalog source;
    List<Station>? archive;
    string? archiveId;

    internal GuiProjects(string root,Func<string?>? pick=null,Func<string,string?>? pickFolder=null,bool transient=false)
    {
        this.pick=pick??PickArchive;
        this.pickFolder=pickFolder??PickFolder;
        file=transient?null:Path.Combine(root,"gui-projects.json");
        if(file==null)selection=new();
        else if(File.Exists(file)){
            selection=JsonSerializer.Deserialize<ProjectSelection>(File.ReadAllBytes(file),Local.Json)
                ??throw new InvalidDataException("Impostazioni del catalogo GUI non leggibili.");
        }else{
            // Una sola importazione, dal profilo locale della GUI. Mai dal PC remoto.
            selection=RegistryStore.ReadLegacySelection(root);
            ProfileFiles.Write(file,JsonSerializer.SerializeToUtf8Bytes(selection,Local.Json));
        }
        source=ProjectCatalog.Restore(selection);
    }

    static string? PickArchive()=>GuiRuntime.ArchiveDialog(owner=>{
        using var dialog=new OpenFileDialog{
            Title="Scegli un progetto sul PC della GUI",CheckFileExists=true,Multiselect=false,
            Filter="Archivi ABT (*.ABTArchive)|*.ABTArchive",RestoreDirectory=true};
        return dialog.ShowDialog(owner)==DialogResult.OK?dialog.FileName:null;
    });

    static string? PickFolder(string current)=>GuiRuntime.ArchiveDialog(owner=>{
        using var dialog=new FolderBrowserDialog{
            Description="Cartella progetti sul PC della GUI. La ricerca include le sottocartelle.",
            UseDescriptionForTitle=true,ShowNewFolderButton=false,
            SelectedPath=Directory.Exists(current)?current:""};
        return dialog.ShowDialog(owner)==DialogResult.OK?dialog.SelectedPath:null;
    });

    void Remember(ProjectCatalog next,ProjectInfo? selected,string? missingId=null)
    {
        if(source==next&&selection.LastProjectId==selected?.Id)return;
        var entry=new ProjectSelection{
            RootOverride=next.Automatic?null:next.Drop==null?next.PathLabel:selection.RootOverride,
            LastProjectId=selected?.Id??missingId,ArchivePath=selected?.Kind=="archive"?selected.FilePath:null,
            Dropped=next.Drop
        };
        if(file!=null)ProfileFiles.Write(file,JsonSerializer.SerializeToUtf8Bytes(entry,Local.Json));
        selection=entry;
    }

    object? Change(Request req)
    {
        if(req.Op is "folder" or "pickFolder" or "dropFolder"){
            string? path=req.Op=="pickFolder"?pickFolder(source.Drop==null?source.PathLabel:selection.RootOverride??""):req.Value;
            if(path==null)return null;
            var next=req.Op=="dropFolder"?ProjectCatalog.FromDrop(path):ProjectCatalog.Open(path);
            var prior=SimulationProject.IsRemote(req.ProjectId)?selection.LastProjectId:req.ProjectId??selection.LastProjectId;
            var target=next.Items.FirstOrDefault(x=>x.Id==prior);
            var old=source.Items.Find(x=>x.Id==prior);
            bool same=(source.Drop==null)==(next.Drop==null)&&string.Equals(source.PathLabel,next.PathLabel,StringComparison.OrdinalIgnoreCase);
            // Conservare la scelta tra cartella trascinata e percorso diretto solo se
            // il progetto Siemens è univoco. I dischi delle due origini restano separati.
            if(target==null&&!same&&old?.SiteId!=null){
                var matches=next.Items.Where(x=>x.SiteId==old.SiteId&&x.Version==old.Version&&x.Name==old.Name).Take(2).ToArray();
                if(matches.Length==1)target=matches[0];
            }
            if(target==null&&same&&prior!=null&&prior!=SimulationProject.Sessions&&old?.Kind!="archive"){
                next.MissingSelection=true;
                next.Notice="Ultimo progetto non disponibile. Scegliere un altro progetto.";
            }else target??=next.Items.FirstOrDefault();
            Remember(next,target,next.MissingSelection?prior:null);
            source=next;archive=null;archiveId=null;
            return new{projectId=target?.Id};
        }
        if(req.Op=="browse"){
            var path=pick();
            if(path==null)return null;
            var info=Projects.FromPath(path);
            Local.Require(info.Kind=="archive","Selezionare un archivio ABT.");
            var data=Projects.Load(info);
            Remember(source,info);
            archive=data;archiveId=info.Id;
            if(source.MissingSelection){source.Notice=null;source.MissingSelection=false;}
            source.Items.RemoveAll(x=>x.Kind=="archive");
            source.Items.Add(info);
            return new{projectId=info.Id};
        }
        throw new OperatorError("Comando di progetto sconosciuto.");
    }

    List<Station> Load(ProjectInfo project)
    {
        if(project.Kind=="drop")return source.Snapshots[project.Id];
        if(project.Kind!="archive")return Projects.Load(project);
        Local.Require(Projects.IsCurrent(project),
            "Archivio cambiato. Riaprire l’archivio.");
        if(archiveId!=project.Id||archive==null){archive=Projects.Load(project);archiveId=project.Id;}
        return archive;
    }

    internal static bool Handles(string op)=>op is "folder" or "pickFolder" or "dropFolder" or "browse" or
        "status" or "pin" or "start" or "pause" or "resume" or "stop" or "restart" or "reset" or "import" or "export" or
        "setStationProfile" or "setStationTuning" or "pauseProject" or "resumeProject" or "stopProject" or "restartProject" or "startProject" or "startAllProject";

    internal async Task<Answer> Dispatch(Request command,Func<Request,Task<Answer>> send,bool local=true)
    {
        if(command.Op is "folder" or "pickFolder" or "dropFolder" or "browse")
            return new(true,Change(command));
        Local.Require(Handles(command.Op),"Operazione non valida per il progetto.");
        bool status=command.Op=="status";
        string? id=command.ProjectId??(status?selection.LastProjectId:null);
        bool sessions=id==SimulationProject.Sessions;
        bool mirrored=SimulationProject.IsRemote(id);
        Local.Require(!mirrored||local,"La selezione remota è disponibile solo nella GUI locale.");
        var project=id==null&&!source.MissingSelection&&status?source.Items.FirstOrDefault():source.Items.Find(p=>p.Id==id);
        string? notice=null;
        List<Station> stations=[];
        SimulationProject? snapshot=null;
        if(project!=null){
            try{
                stations=Load(project);
                // Un unico oggetto di progetto per le due GUI, sia su pipe sia su HTTPS.
                snapshot=new(project.Id,project.Name,project.Version,stations){LegacyArchiveId=project.ArchiveStamp};
                snapshot.Validate(project.Id);
            }catch when(status){
                notice="Il progetto non è leggibile o è cambiato sul PC della GUI. Aggiornare la cartella o riaprire l’archivio.";
                project=null;snapshot=null;stations=[];
            }
        }else if(!sessions&&!mirrored){
            Local.Require(status,"Scegliere un progetto nella GUI.");
            if(command.ProjectId!=null)notice="Progetto non disponibile. Aggiornare la cartella o scegliere un altro progetto.";
        }
        var request=command with{ConnectionId=null,Value=null,Remember=false,ProjectId=sessions||mirrored?id:project?.Id,Snapshot=snapshot};
        if(!status)return await send(request);
        if(project!=null&&command.Remember&&command.ProjectId==project.Id){
            Remember(source,project);
            if(source.MissingSelection){source.Notice=null;source.MissingSelection=false;}
        }

        // Durante l'attesa un altro browser può cambiare il catalogo della GUI.
        var list=JsonSerializer.SerializeToNode(source.Items.Select(p=>new{p.Id,p.Name,p.Folder,p.Kind,p.Version}),Local.Json)!.AsArray();
        var catalog=JsonSerializer.SerializeToNode(source.Description(notice),Local.Json)!.AsObject();
        // Anche senza Helper si possono aprire e consultare progetti. I comandi VM
        // restano disabilitati finché mancano stato e revisione del destinatario.
        Answer result;
        try{result=await send(request);}
        // La pipe assente dà TimeoutException in ConnectAsync. Solo a pipe
        // connessa può scadere il tempo di lettura dell'inventario.
        catch(OperationCanceledException) when(local){
            result=new(false,null,"Tempo di attesa dell’inventario scaduto.",504);
        }
        catch(Exception e) when(e is IOException or TimeoutException or OperatorError or OperationCanceledException){
            result=new(false,null,e is OperatorError?e.Message:"Helper non raggiungibile.",503);
        }
        JsonObject state;
        if(result.Ok){
            state=JsonSerializer.SerializeToNode(result.Data,Local.Json)!.AsObject();
            string? returned=state["projectId"]?.GetValue<string>();
            Local.Require(returned==request.ProjectId||mirrored&&returned==SimulationProject.Unavailable,
                "Inventario di un altro progetto.");
            if(snapshot!=null){
                var extra=state["unofficialModels"]?.AsArray().Select(n=>n!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var visible=stations.Where(s=>!UnofficialPack.IsCustom(s.Model)||extra?.Contains(s.Model)==true);
                Local.Require(state["stations"]!.AsArray().Select(row=>row!["id"]!.GetValue<string>())
                    .SequenceEqual(visible.Select(s=>s.Id)),"Elenco AS diverso dal progetto selezionato.");
            }
        }else{
            state=JsonSerializer.SerializeToNode(new{
                helperError=string.IsNullOrWhiteSpace(result.Error)?"Helper non raggiungibile.":result.Error,
                helperBusy=GuiRequests.InventoryBusy(result),
                projectId=mirrored?SimulationProject.Unavailable:request.ProjectId,hasSessions=sessions,
                stations=stations.Where(s=>!UnofficialPack.IsCustom(s.Model)).Select(s=>new{s.Id,s.Code,s.Description,s.Model,s.Instance,s.Ip,
                    mac=SimulationProject.VmMac(snapshot!.StationKey(s)).ToUpperInvariant(),
                    state="unknown",reason="Helper non raggiungibile",bacnet="off",mode="unknown"}),
                taps=Array.Empty<object>(),models=Array.Empty<object>(),image=(object?)null,network=(object?)null
            },Local.Json)!.AsObject();
        }
        var remote=state["remoteProject"] as JsonObject;
        state.Remove("remoteProject");
        if(local){
            bool expired=state["projectId"]?.GetValue<string>()==SimulationProject.Unavailable;
            if(expired)catalog["notice"]="Il progetto remoto è cambiato o non è più disponibile. Seleziona un progetto.";
            if(remote==null)
                list.Add(new JsonObject{["id"]=SimulationProject.Unavailable,["name"]="Progetto remoto non disponibile",
                    ["folder"]="",["kind"]="remote",["version"]="",["available"]=false});
            if(remote!=null){
                remote["kind"]="remote";remote["folder"]="";remote["available"]=true;
                list.Add(remote);
            }
        }
        if(state["hasSessions"]?.GetValue<bool>()==true)
            list.Add(new JsonObject{["id"]=SimulationProject.Sessions,["name"]="Sessioni e riserve · tutti i progetti",
                ["folder"]="",["kind"]="recovery",["version"]=""});
        state["projects"]=list;
        state["catalog"]=catalog;
        return new(true,state);
    }
}
