// dotnet run --project .\Prove\ProgettoRemoto\ProgettoRemoto.csproj -c Release
// Trasporto in memoria dopo l'autenticazione. Nessun listener, driver, disco AS o chiave.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AbtSim;

internal static class ProvaProgettoRemoto
{
    const string Node="Dev_TEST", Unavailable="remote:unavailable";
    const string UpdatedDescription="Unità di ventilazione nord";
    static void Check(bool success,string error)
    {
        if(!success)throw new InvalidOperationException(error);
    }

    static T OnWire<T>(T value)
    {
        string json=JsonSerializer.Serialize(value,Local.Json);
        Check(!json.Contains("CartellaPrivata")&&!json.Contains("gui-projects.json")&&!json.Contains(".ABTArchive"),
            "Percorso o catalogo GUI nella comunicazione con l'Helper");
        return JsonSerializer.Deserialize<T>(json,Local.Json)!;
    }

    static void CheckCache(string file,string id,SimulationProject project)
    {
        var saved=ProfileFiles.Load<JsonObject>(file);
        var expected=JsonSerializer.SerializeToNode(new{id,project},Local.Json);
        Check(JsonNode.DeepEquals(saved,expected),
            "La cache protetta deve contenere solo l’alias e il progetto corrente, senza percorsi o cataloghi");
    }

    sealed class HelperProfile(Func<Manager> open):IDisposable
    {
        internal Manager Current{get;private set;}=open();
        internal void Restart(){Current.Dispose();Current=open();}
        public void Dispose()=>Current.Dispose();
    }

    static JsonElement View(Answer answer)
    {
        Check(answer.Ok,answer.Error??"Risposta negativa");
        return JsonSerializer.SerializeToElement(answer.Data,Local.Json);
    }
    static string Text(JsonElement obj,string key)=>obj.GetProperty(key).GetString()!;
    static JsonElement Row(JsonElement state)=>state.GetProperty("stations").EnumerateArray().Single();
    static IEnumerable<JsonElement> Remote(JsonElement state)=>
        state.GetProperty("projects").EnumerateArray().Where(p=>Text(p,"kind")=="remote");
    static string Option(JsonElement state,string? name,bool cached=false)
    {
        var choices=Remote(state).ToArray();
        Check(choices.Length==1,"Numero di voci remote errato");
        var option=choices[0];
        string id=Text(option,"id");
        Check(option.GetProperty("available").GetBoolean()==(name!=null),"Disponibilità errata");
        Check(name==null?id==Unavailable:Text(option,"name")==name&&id.StartsWith("remote:")&&id!=Unavailable,
            "Voce del progetto remoto errata");
        if(name!=null)Check(option.GetProperty("cached").GetBoolean()==cached,
            $"Stato della cache errato per {name}, atteso cached={cached}");
        return id;
    }
    static void Cached(JsonElement state,string id,string name,JsonElement expected)
    {
        Check(Option(state,name,cached:true)==id&&Text(state,"projectId")==id,
            "Riferimento locale cambiato durante la disconnessione");
        Check(Row(state).GetRawText()==Row(expected).GetRawText(),
            "Dati AS, descrizione, identità o revisione cambiati nella copia locale");
    }
    static void Invalidated(JsonElement state)
    {
        Check(Text(state,"projectId")==Unavailable&&state.GetProperty("stations").GetArrayLength()==0,
            "Selezione obsoleta ancora attiva oppure passaggio implicito ad altro progetto");
    }

    // Stesso identificativo di stazione in tutti i progetti per rilevare scambi di riserva.
    static string[] Prepare(string folder,params string[] names)
    {
        Directory.CreateDirectory(folder);
        var drop=new DirectoryDrop("CartellaPrivata",names.Select((name,i)=>
            new DroppedProject("CartellaPrivata/"+name,Guid.NewGuid().ToString("N"),"6.1",name,
                [new(Node,"AS"+name,"PXC7.E400L",1000+i,"192.0.2."+(10+i),"Sala prove "+name)])).ToList(),0);
        var items=ProjectCatalog.FromDrop(JsonSerializer.Serialize(drop,Local.Json)).Items;
        var profile=new ProjectSelection{Dropped=drop,LastProjectId=items[0].Id,RootOverride=folder};
        File.WriteAllBytes(Path.Combine(folder,"gui-projects.json"),JsonSerializer.SerializeToUtf8Bytes(profile,Local.Json));
        return items.Select(p=>p.Id).ToArray();
    }

    static async Task Test(string root)
    {
        var hostPath=Path.Combine(root,"Host");
        string localId=Prepare(hostPath,"Locale").Single();
        string profile=Path.Combine(hostPath,"gui-projects.json");
        var guestPath=Path.Combine(root,"Guest");
        var ids=Prepare(guestPath,"Alfa","Beta");
        var host=new GuiProjects(hostPath);
        var guest=new GuiProjects(guestPath);
        var nic=new LanDevice(Guid.NewGuid().ToString(),"Ethernet test","192.0.2.1/24",true,"020000000001");
        long now=100000;
        string cache=Path.Combine(root,"remote-project.dpapi");
        using var helper=new HelperProfile(()=>new Manager(testing:true,
            readNetwork:_=>new("tap",nic.Id,nic.Name,[nic],"test",null),clockMs:()=>now));

        Task<Answer> Send(Request request,bool local)
        {
            Check(request.Op is "status" or "pin" or "autoStartSet","Operazione non prevista dalla prova");
            if(!local)Check(HelperAccess.Permitted(request.Op),"Comando remoto non esposto dal trasporto");
            var input=OnWire(local?request:request with{Protocol=HelperAccess.Protocol});
            if(input.Snapshot!=null)
                Check(!string.IsNullOrEmpty(input.Snapshot.Stations.Single().Description),
                    "Campo mancante nell’oggetto progetto inviato all’Helper");
            var reply=local?helper.Current.Accept(input):helper.Current.AcceptRemote(input);
            return Task.FromResult(OnWire(reply));
        }

        Task<Answer> LocalRequest(Request request)=>host.Dispatch(request,q=>Send(q,true),local:true);
        async Task<JsonElement> Host(string? id=null,bool remember=false)=>
            View(await LocalRequest(new("status",id,Remember:remember)));
        async Task<JsonElement> GuestStatus(string id)
        {
            var result=View(await guest.Dispatch(new("status",id,Remember:true),q=>Send(q,false),local:false));
            Check(Text(result,"projectId")==id&&!Remote(result).Any(),"Selezione del Guest errata o voce remota sul Guest");
            return result;
        }
        async Task Reject(Request stale)
        {
            Check(!(await Send(stale,true)).Ok,"L'Helper ha accettato il comando scaduto");
            try{Check(!(await LocalRequest(stale)).Ok,"La GUI locale ha accettato il comando scaduto");}
            catch(OperatorError){/* Rifiutato prima dell'invio. */}
        }

        var initial=await Host();
        Check(Text(initial,"projectId")==localId,"Progetto iniziale dell'Host");
        Check(Text(Row(initial),"description")=="Sala prove Locale","Descrizione del progetto locale mancante");
        Option(initial,null);
        var first=await GuestStatus(ids[0]);
        static int Delay(JsonElement state)=>state.GetProperty("autoStart").GetProperty("delaySeconds").GetInt32();
        Check(Delay(initial)==3 && Delay(first)==3,"Intervallo predefinito diverso fra le GUI");
        Check(!HelperAccess.Permitted("accessSet") && !HelperAccess.Permitted("keySet") &&
            !HelperAccess.Permitted("helperFolder"),"Impostazioni locali esposte al client remoto");
        View(await Send(new("autoStartSet",Mode:"delay",Number:0),true));
        Check(Delay(await GuestStatus(ids[0]))==0,"Intervallo locale non visibile da remoto");
        View(await Send(new("autoStartSet",Mode:"delay",Number:17),false));
        Check(!(await Send(new("autoStartSet",Mode:"delay",Number:301),false)).Ok,"Ritardo superiore al limite");
        Check(Delay(await Host())==17 && Delay(await GuestStatus(ids[0]))==17,"Intervallo remoto non condiviso");
        string token=Option(await Host(),"Alfa");
        var selected=await Host(token,remember:true);
        Check(Text(selected,"projectId")==token&&Text(Row(selected),"code")=="ASAlfa","Selezione remota errata");
        Check(Text(Row(selected),"description")=="Sala prove Alfa","Descrizione del Guest assente sull'Host");
        Check(Row(first).GetRawText()==Row(selected).GetRawText(),"Campi della AS diversi fra Guest e Host");
        string revision=Text(Row(first),"revision");
        Check(Text(Row(selected),"revision")==revision,"La GUI locale punta a uno slot diverso dal Guest");
        Check(!File.ReadAllText(profile).Contains("remote:"),"Riferimento remoto salvato nel profilo");
        host=new GuiProjects(hostPath);
        Check(Text(await Host(),"projectId")==localId,"La voce speciale ha sostituito l'ultima scelta locale");

        // Rilettura dello stesso progetto con la sola descrizione aggiornata.
        var saved=JsonSerializer.Deserialize<ProjectSelection>(File.ReadAllBytes(Path.Combine(guestPath,"gui-projects.json")),Local.Json)!;
        var drop=saved.Dropped!;
        var stations=drop.Items[0].Stations;
        stations[0]=stations[0] with{Description=UpdatedDescription};
        View(await guest.Dispatch(new("dropFolder",ids[0],Value:JsonSerializer.Serialize(drop,Local.Json)),
            _=>throw new InvalidOperationException("Cartella inoltrata all'Helper"),local:false));
        var refreshed=await GuestStatus(ids[0]);
        var updated=await Host(token);
        Check(Option(updated,"Alfa")==token&&Text(updated,"projectId")==token&&
            Text(Row(refreshed),"revision")==revision&&Text(Row(updated),"revision")==revision,
            "La sola descrizione ha invalidato il riferimento o la revisione della AS");
        Check(Text(Row(updated),"description")==UpdatedDescription&&updated.GetProperty("stations").EnumerateArray()
            .Any(s=>Text(s,"id")==Node&&Text(s,"description").Contains("VENTILAZ",StringComparison.OrdinalIgnoreCase)),
            "Testo aggiornato assente nella riga usata dal filtro");
        var alfa=new SimulationProject(ids[0],"Alfa","6.1",stations);
        CheckCache(cache,token,alfa);

        var pin=new Request("pin",token,Node,Mode:"npcap",Revision:revision);
        View(await LocalRequest(pin));
        var after=await GuestStatus(ids[0]);
        string current=Text(Row(after),"revision");
        Check(Row(after).GetProperty("npcap").GetBoolean()&&current!=revision,"Riserva non visibile sul Guest");
        Check(Option(await Host(token),"Alfa")==token,"Riferimento cambiato durante il normale aggiornamento");
        Check(!(await Send(pin,true)).Ok,"Accettata una revisione ormai superata");
        Check(!(await guest.Dispatch(pin with{ProjectId=ids[0]},q=>Send(q,false),local:false)).Ok,
            "Il Guest ha riutilizzato una revisione superata");
        Check(!(await LocalRequest(pin with{ProjectId=localId})).Ok,"Revisione del Guest accettata sul progetto locale");
        var unpin=pin with{Mode=null,Revision=current};
        Check(!(await Send(unpin,false)).Ok,"Il Guest ha potuto usare la voce riservata all'Host");
        var sessions=await Host(SimulationProject.Sessions);
        Check(Text(Row(sessions),"id")==Local.Hash(ids[0]+"/"+Node),"Slot creato con l'identità della voce speciale");
        Check(!Row(await Host(localId)).GetProperty("npcap").GetBoolean(),"Riserva confluita nel progetto locale");

        var second=await GuestStatus(ids[1]);
        var changed=await Host(token);
        Invalidated(changed);
        string next=Option(changed,"Beta");
        var beta=await Host(next);
        Check(next!=token&&Text(Row(beta),"code")=="ASBeta","Nuovo progetto non selezionabile");
        Check(Text(Row(beta),"description")=="Sala prove Beta"&&!beta.GetRawText().Contains("ventilazione"),
            "Descrizione di Alfa rimasta su Beta a parità di identificativo AS");
        await Reject(unpin);
        var pinBeta=pin with{ProjectId=next,Revision=Text(Row(second),"revision")};
        now+=14999;
        Check(Option(await Host(next),"Beta")==next,"Progetto scaduto in anticipo");
        now++;
        Cached(await Host(next),next,"Beta",second);
        host=new GuiProjects(hostPath);
        var reopened=await Host();
        Check(Text(reopened,"projectId")==localId&&Option(reopened,"Beta",cached:true)==next,
            "Catalogo locale o progetto in cache perso riaprendo la GUI");
        Cached(await Host(next),next,"Beta",second);

        // La cache mantiene i dati tecnici. Le riserve e le revisioni restano quelle del Manager.
        Check(!(await Send(pinBeta,false)).Ok,"Alias in cache accettato sul canale remoto");
        Check(!(await Send(pinBeta with{Snapshot=new(ids[1],"Beta","6.1",drop.Items[1].Stations)},true)).Ok,
            "Accettato uno snapshot esterno al posto dei dati in cache");
        View(await LocalRequest(pinBeta));
        var pinned=await Host(next);
        string betaRevision=Text(Row(pinned),"revision");
        Check(Option(pinned,"Beta",cached:true)==next&&Row(pinned).GetProperty("npcap").GetBoolean()&&
            betaRevision!=pinBeta.Revision&&Text(Row(pinned),"mac")==Text(Row(second),"mac"),
            "Associazione locale in cache o identità della AS errata");
        await Reject(pinBeta);
        var reconnected=await GuestStatus(ids[1]);
        Check(Row(reconnected).GetRawText()==Row(pinned).GetRawText()&&Option(await Host(next),"Beta")==next,
            "Riconnessione allo stesso progetto con alias o riserva diversi");

        // Anche senza timeout il Guest può smettere di pubblicare un progetto.
        View(await Send(new("status"),false));
        Cached(await Host(next),next,"Beta",pinned);
        await GuestStatus(ids[1]);
        Check(Option(await Host(next),"Beta")==next,"Alias cambiato dopo uno stato remoto senza progetto");
        await GuestStatus(SimulationProject.Sessions);
        Cached(await Host(next),next,"Beta",pinned);

        // Cambia solo l'IP. L'identità della AS resta la stessa, l'alias precedente va respinto.
        var unpinBeta=pinBeta with{Mode=null,Revision=betaRevision};
        var betaStations=drop.Items[1].Stations;
        betaStations[0]=betaStations[0] with{Ip="192.0.2.77"};
        View(await guest.Dispatch(new("dropFolder",ids[1],Value:JsonSerializer.Serialize(drop,Local.Json)),
            _=>throw new InvalidOperationException("Cartella inoltrata all'Helper"),local:false));
        var modified=await GuestStatus(ids[1]);
        var stale=await Host(next);
        Invalidated(stale);
        string replacement=Option(stale,"Beta");
        Check(replacement!=next&&Text(Row(modified),"ip")=="192.0.2.77"&&Text(Row(modified),"revision")==betaRevision,
            "Cambio tecnico non rilevato o identità della AS perduta");
        await Reject(unpinBeta);
        View(await LocalRequest(unpinBeta with{ProjectId=replacement}));

        await GuestStatus(ids[0]);
        string back=Option(await Host(),"Alfa");
        var restored=await Host(back);
        Check(back!=token&&Row(restored).GetProperty("npcap").GetBoolean()&&Text(Row(restored),"description")==UpdatedDescription,
            "Rientro su Alfa, descrizione o riserva errati");
        await Reject(unpin);
        helper.Restart();
        host=new GuiProjects(hostPath);
        Check(Delay(await Host(back))==17,"Intervallo dell’Helper perso alla riapertura del database");
        Cached(await Host(back),back,"Alfa",restored);
        CheckCache(cache,back,alfa);
        helper.Current.ClearRemote();
        Check(!File.Exists(cache),"Cache ancora sul disco dopo la revoca");
        await Reject(unpin with{ProjectId=back});
        var revoked=await Host(back);
        Invalidated(revoked);
        Option(revoked,null);
        helper.Restart();
        var empty=await Host(back);
        Invalidated(empty);
        Option(empty,null);
        await Reject(unpin with{ProjectId=back});
        Check(Text(Row(await Host(SimulationProject.Sessions)),"id")==Local.Hash(ids[0]+"/"+Node),
            "Riserva persa dopo disconnessione, riavvio o revoca");
    }

    static async Task<int> Main()
    {
        string id=Guid.NewGuid().ToString("N");
        string root=Path.Combine(Path.GetTempPath(),"ABTSimTest-"+id);
        Check(!Path.Exists(root),"Cartella di prova già presente");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("ABTSIM_TEST_ID",id);
        try{
            await Test(root);
            Console.WriteLine("OK · Intervallo condiviso fra GUI locale e remota, limiti e persistenza nel database.");
            Console.WriteLine("OK · Progetto remoto, cache protetta, identità e riserve, riconnessione, cambi tecnici, riavvio e revoca.");
            return 0;
        }catch(Exception ex){
            Console.Error.WriteLine(ex);
            return 1;
        }finally{
            Directory.Delete(root,true);
        }
    }
}
