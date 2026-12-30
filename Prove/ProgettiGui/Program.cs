using System.Text.Json;

namespace AbtSim;

// Nessuna enumerazione delle schede, accesso alle credenziali o avvio di VM.
internal static class ModelCatalog
{
    internal static string[] Discover(string root,string disk)=>[];
    internal static bool Matches(string root,string disk,string model)=>false;
    internal static long PrivateSize(Stream file)=>throw new InvalidOperationException();
}
internal sealed record TapDevice(int Number,string Name,string Guid,string Status,string? Reason);
internal static class TapDevices
{
    internal const string InUse="occupata";
    internal static List<TapDevice> Scan()=>[];
    internal static TapDevice Create(int n)=>throw new InvalidOperationException();
    internal static void Remove(int n,string guid)=>throw new InvalidOperationException();
    internal static int RunElevated(string[] args)=>throw new InvalidOperationException();
}

internal static class ProvaProgettiGui
{
    const string Hidden="DATO_RISERVATO_GUI";
    const string Description="Descrizione AS di prova";
    static void Check(bool success,string error)
    {
        if(!success)throw new InvalidOperationException(error);
    }

    static T OnWire<T>(T value)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(value,Local.Json);
        var wire=System.Text.Encoding.UTF8.GetString(bytes);
        Check(!wire.Contains(".ABTArchive",StringComparison.OrdinalIgnoreCase) && !wire.Contains("filePath")
            && !wire.Contains("archivePath") && !wire.Contains("rootOverride") && !wire.Contains(Hidden),
            "Archivio o campo riservato del progetto sul filo");
        // La risposta contiene storage.path e storage.defaultPath sul PC dell'Helper.
        if(value is Request)
            Check(!wire.Contains(":\\") && !wire.Contains("\\\\\\\\"),"Percorso locale nella richiesta");
        return JsonSerializer.Deserialize<T>(bytes,Local.Json)!;
    }

    static JsonElement View(Answer answer)
    {
        Check(answer.Ok,answer.Error??"Risposta negativa");
        return JsonSerializer.SerializeToElement(answer.Data,Local.Json);
    }

    static ProjectInfo SiteProject(string site,string? prefix)
    {
        foreach(var project in Projects.Discover(site,out _)){
            if(!string.IsNullOrEmpty(prefix)&&!project.Name.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))continue;
            try{
                var stations=Projects.Load(project);
                if(stations.Count==0)continue;
                new SimulationProject(project.Id,project.Name,project.Version,stations).Validate(project.Id);
                return project;
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException
                or System.Xml.XmlException or OperatorError){
                // Un progetto illeggibile o incompatibile non esclude gli altri.
            }
        }
        throw new InvalidDataException("Nessun progetto compatibile con almeno una AS per la selezione richiesta.");
    }

    // Senza argomenti usa solo due progetti sintetici. Sintassi: [archivio|-] [cartella] [prefisso progetto].
    // Argomenti opzionali in sola lettura. Usa "-" al posto del file per provare solo la cartella ABT Site.
    static async Task<int> Main(string[] args)
    {
        var id=Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("ABTSIM_TEST_ID",id);
        var root=Path.Combine(Path.GetTempPath(),"ABTSimTest-"+id);
        var gui=Path.Combine(root,"guest");
        var profile=Path.Combine(gui,"gui-projects.json");
        var oldDb=Path.Combine(gui,"manager.db");
        if(Directory.Exists(root))return 1;
        Directory.CreateDirectory(gui);
        try{
            Check(HelperAccess.Protocol==3 && HelperAccess.Permitted("status"),"Protocollo o stato");
            foreach(string op in new[]{"helperFolder","browse","folder","pickFolder","dropFolder","accessCode","keyGet","keySet","exportRuntime","deployRuntime"})
                Check(!HelperAccess.Permitted(op),"Operazione remota ammessa: "+op);

            using var manager=new Manager(testing:true,readNetwork:_=>new("tap",null,null,[],"test",null));
            var drop=new DirectoryDrop(Hidden,[
                new("uno",id,"6.1","Prova A",[new("Dev_FOO","AS900001","PXC7.E400L",900001,"192.0.2.10")]),
                new("due",id+"2","6.1","Prova B",[new("Dev_BAR","AS900002","PXC7.E400L",900002,"192.0.2.11",Description)])],0);
            var json=JsonSerializer.Serialize(drop,Local.Json);
            var items=ProjectCatalog.FromDrop(json).Items;
            var expected=items[1].Id;
            // Una vecchia selezione non predefinita e dati dell'Helper che non
            // devono finire nel profilo GUI. Il vecchio database resta in sola lettura.
            using(var legacy=new RegistryStore(gui)){
                legacy.Save(new ManagerState{DefaultNpcap=true,NetworkName="SoloHelper",Legacy=new(){
                    ["rootOverride"]=JsonSerializer.SerializeToElement(gui,Local.Json),
                    ["lastProjectId"]=JsonSerializer.SerializeToElement(expected,Local.Json),
                    ["dropped"]=JsonSerializer.SerializeToElement(drop,Local.Json)
                }});
            }
            string original=Local.FileHash(oldDb);
            var archive=args.ElementAtOrDefault(0) is string path&&path!="-"?path:null;
            var site=args.ElementAtOrDefault(1);
            int files=0,folders=0;
            GuiProjects Open()=>new(gui,()=>{files++;return archive;},_=>{folders++;return site;});
            var catalog=Open();

            async Task<JsonElement> Change(Request cmd)
            {
                bool forwarded=false;
                var reply=await catalog.Dispatch(cmd,_=>{forwarded=true;throw new InvalidOperationException();});
                Check(!forwarded,cmd.Op+" inoltrato all’Helper");
                return View(reply);
            }

            async Task<JsonElement> State(string expected,bool remote=false,bool remember=false,bool offline=false)
            {
                int calls=0;
                int count=0;
                Task<Answer> Send(Request request)
                {
                    calls++;
                    Check(request.Op=="status","Operazione inattesa");
                    var incoming=OnWire(remote?request with{Protocol=HelperAccess.Protocol}:request);
                    Check(incoming.ProjectId==expected && incoming.Snapshot?.Id==expected,"Identità non conservata");
                    var stations=incoming.Snapshot!.Stations;
                    count=stations.Count;
                    Check(count>0,"Stazioni assenti");
                    if(expected==items[1].Id)Check(stations.Single().Description==Description,"Descrizione nel progetto assente");
                    if(offline)throw new OperatorError("Helper non raggiungibile in prova.");
                    var reply=OnWire(remote?manager.AcceptRemote(incoming):manager.Accept(incoming));
                    var data=View(reply);
                    Check(data.GetProperty("projectId").GetString()==expected && data.GetProperty("stations").GetArrayLength()==count,
                        "Identità o stazioni alterate");
                    Check(!data.TryGetProperty("projects",out _) && !data.TryGetProperty("catalog",out _),"Catalogo sul filo");
                    return Task.FromResult(reply);
                }
                var answer=await catalog.Dispatch(new Request("status",remember?expected:null,Remember:remember,
                    Value:Hidden,ConnectionId:Hidden),Send,local:!remote);
                var view=View(answer);
                Check(calls==1 && view.GetProperty("projectId").GetString()==expected,"Selezione GUI diversa");
                Check(view.GetProperty("projects").EnumerateArray().Any(p=>p.GetProperty("id").GetString()==expected),"Elenco GUI");
                var rows=view.GetProperty("stations");
                Check(rows.GetArrayLength()==count,"Stazioni GUI");
                foreach(var row in rows.EnumerateArray()){
                    string key=Local.Hash(expected+"/"+row.GetProperty("id").GetString());
                    Check(row.GetProperty("mac").GetString()==Firmware.Mac(key).ToUpperInvariant(),
                        "MAC mostrato diverso dal MAC della VM");
                    Check(!row.TryGetProperty("serialNumber",out var serial)||serial.ValueKind==JsonValueKind.Null,
                        "Seriale presente senza conferma della AS");
                }
                if(remote&&!offline){
                    // Lettura del medesimo oggetto sull'Host con un catalogo GUI distinto.
                    var host=new GuiProjects(root,transient:true);
                    Task<Answer> Read(Request req)=>Task.FromResult(OnWire(manager.Accept(OnWire(req))));
                    var menu=View(await host.Dispatch(new("status",SimulationProject.Sessions),Read));
                    var id=menu.GetProperty("projects").EnumerateArray().Single(p=>p.GetProperty("kind").GetString()=="remote")
                        .GetProperty("id").GetString();
                    var onHost=View(await host.Dispatch(new("status",id),Read)).GetProperty("stations");
                    Check(onHost.GetRawText()==rows.GetRawText(),"Dati AS diversi tra Host e Guest");
                    int described=rows.EnumerateArray().Count(row=>row.TryGetProperty("description",out var text)&&
                        !string.IsNullOrWhiteSpace(text.GetString()));
                    if(count>1)Console.WriteLine($"OK tutti i campi di {count} AS corrispondenti fra GUI, {described} descrizioni.");
                }
                if(offline){
                    Check(view.GetProperty("helperError").GetString()=="Helper non raggiungibile in prova.","Errore Helper mancante");
                    Check(rows.EnumerateArray().All(row=>row.GetProperty("state").GetString()=="unknown" &&
                        !row.TryGetProperty("revision",out _) && (!row.TryGetProperty("canStart",out var canStart)||!canStart.GetBoolean())),
                        "Stazioni attivabili in assenza dell’Helper");
                }else Check(!view.TryGetProperty("helperError",out _),"Errore Helper ancora presente");
                return view;
            }

            var migrated=JsonSerializer.Deserialize<ProjectSelection>(File.ReadAllBytes(profile),Local.Json);
            Check(migrated?.RootOverride==gui && migrated.LastProjectId==expected &&
                JsonSerializer.Serialize(migrated.Dropped,Local.Json)==json,"Vecchia selezione non importata");
            Check(!File.ReadAllText(profile).Contains("SoloHelper") && Local.FileHash(oldDb)==original,
                "Dati Helper trasferiti o registro modificato durante la migrazione");
            await State(expected);
            await State(items[0].Id,remember:true);
            catalog=Open();
            await State(items[0].Id,remote:true);
            Check(original==Local.FileHash(oldDb),"Vecchio registro modificato alla riapertura");
            Console.WriteLine("OK migrazione selettiva al primo avvio, scelta GUI conservata e registro originale invariato.");

            await Change(new("dropFolder",Value:json));
            var state=await State(expected,remember:true);
            Check(state.GetProperty("stations")[0].GetProperty("description").GetString()==Description,"Descrizione locale assente");
            catalog=Open();
            await State(expected,remote:true);
            state=await State(expected,offline:true);
            Check(state.GetProperty("stations")[0].GetProperty("description").GetString()==Description,"Descrizione assente offline");
            foreach(bool local in new[]{true,false}){
                var status=new Request("status",expected);
                async Task Fallback(Answer failure,bool busy){
                    int count=0;
                    var fallback=View(await catalog.Dispatch(status,_=>{
                        count++;
                        return Task.FromResult(OnWire(failure));
                    },local));
                    Check(count==1 && fallback.GetProperty("helperBusy").GetBoolean()==busy &&
                        fallback.GetProperty("helperError").GetString()==failure.Error,"Classificazione stato: "+failure.Error);
                }
                await Fallback(new(false,new {helperBusy=true},"Occupato",409),true);
                await Fallback(new(false,null,"Helper occupato. Riprovare.",409),true);
                await Fallback(new(false,null,"Helper occupato. Riprovare dopo l’aggiornamento.",409),true);
                await Fallback(new(false,null,"Tempo di attesa dell’inventario scaduto.",504),true);
                await Fallback(new(false,null,"Versione del protocollo incompatibile.",409),false);
                await Fallback(new(false,null,"Accesso negato.",403),false);
                await Fallback(new(false,null,"Helper non raggiungibile.",503),false);
                var missing=View(await catalog.Dispatch(status,_=>throw new TimeoutException(),local));
                Check(!missing.GetProperty("helperBusy").GetBoolean(),"Connessione assente scambiata per contesa");
                var expired=View(await catalog.Dispatch(status,_=>throw new OperationCanceledException(),local));
                Check(expired.GetProperty("helperBusy").GetBoolean()==local,"Timeout pipe o annullamento remoto");
                int starts=0;
                var start=await catalog.Dispatch(new Request("start",expected,"Dev_BAR"),_=>{
                    starts++;
                    return Task.FromResult(new Answer(false,null,"Esito incerto.",504));
                },local);
                Check(starts==1 && !start.Ok && start.Status==504 && start.Data==null,"Avvia ripetuto o convertito in inventario");
            }
            Console.WriteLine("OK contesa, compatibilità, timeout, disconnessione e singolo invio di Avvia.");
            await State(expected);
            Console.WriteLine("OK trascinamento, selezione, riapertura, descrizione, Helper assente e riconnessione.");

            if(site!=null){
                var project=SiteProject(site,args.ElementAtOrDefault(2));
                await Change(new("pickFolder"));
                Check(folders==1,"Selettore cartella");
                state=await State(project.Id,remember:true);
                await Change(new("folder",Value:site,ProjectId:project.Id));
                catalog=Open();
                await State(project.Id,remote:true);
                Console.WriteLine($"OK cartella ABT Site, Sfoglia e percorso, {state.GetProperty("stations").GetArrayLength()} AS.");
            }
            if(archive!=null){
                var project=Projects.FromPath(archive);
                Check(project.Kind=="archive","Archivio atteso");
                await Change(new("browse"));
                Check(files==1,"Selettore archivio");
                state=await State(project.Id,remote:true,remember:true);
                catalog=Open();
                await State(project.Id);
                Console.WriteLine($"OK archivio, {state.GetProperty("stations").GetArrayLength()} AS e riapertura.");
            }
            Check(original==Local.FileHash(oldDb),"Registro originale modificato dopo i cambi di progetto");
            return 0;
        }catch(Exception e){
            Console.Error.WriteLine(e.GetType().Name+" "+e.Message);
            return 1;
        }finally{
            File.Delete(profile);
            File.Delete(oldDb);
            File.Delete(Path.Combine(root,"manager.db"));
            File.Delete(Path.Combine(root,"remote-project.dpapi"));
            Directory.Delete(gui);
            Directory.Delete(root);
        }
    }
}
