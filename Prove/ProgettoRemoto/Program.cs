// dotnet run --project .\Prove\ProgettoRemoto\ProgettoRemoto.csproj -c Release
// Trasporto in memoria dopo l'autenticazione. Nessun listener, driver, disco AS o chiave.
using System.Text.Json;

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

    static JsonElement View(Answer answer)
    {
        Check(answer.Ok,answer.Error??"Risposta negativa");
        return JsonSerializer.SerializeToElement(answer.Data,Local.Json);
    }
    static string Text(JsonElement obj,string key)=>obj.GetProperty(key).GetString()!;
    static JsonElement Row(JsonElement state)=>state.GetProperty("stations").EnumerateArray().Single();
    static IEnumerable<JsonElement> Remote(JsonElement state)=>
        state.GetProperty("projects").EnumerateArray().Where(p=>Text(p,"kind")=="remote");
    static string Option(JsonElement state,string? name)
    {
        var choices=Remote(state).ToArray();
        Check(choices.Length==1,"Numero di voci remote errato");
        var option=choices[0];
        string id=Text(option,"id");
        Check(option.GetProperty("available").GetBoolean()==(name!=null),"Disponibilità errata");
        Check(name==null?id==Unavailable:Text(option,"name")==name&&id.StartsWith("remote:")&&id!=Unavailable,
            "Voce del progetto remoto errata");
        return id;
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
        using var manager=new Manager(testing:true,readNetwork:_=>new("tap",nic.Id,nic.Name,[nic],"test",null),clockMs:()=>now);

        Task<Answer> Send(Request request,bool local)
        {
            Check(request.Op is "status" or "pin","Operazione non prevista dalla prova");
            var input=OnWire(local?request:request with{Protocol=HelperAccess.Protocol});
            if(input.Snapshot!=null)
                Check(!string.IsNullOrEmpty(input.Snapshot.Stations.Single().Description),
                    "Campo mancante nell’oggetto progetto inviato all’Helper");
            var reply=local?manager.Accept(input):manager.AcceptRemote(input);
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
        now+=2;
        await Reject(pinBeta);
        var expired=await Host(next);
        Invalidated(expired);
        Option(expired,null);
        Check(!Row(await GuestStatus(ids[1])).GetProperty("npcap").GetBoolean(),"Comando scaduto applicato a Beta");
        string renewed=Option(await Host(),"Beta");
        Check(renewed!=next,"Riattivato il riferimento scaduto");
        await Reject(pinBeta);

        await GuestStatus(ids[0]);
        string back=Option(await Host(),"Alfa");
        Check(back!=token&&Row(await Host(back)).GetProperty("npcap").GetBoolean(),"Rientro su Alfa o riserva errati");
        await Reject(unpin);
        manager.ClearRemote();
        await Reject(unpin with{ProjectId=back});
        var revoked=await Host(back);
        Invalidated(revoked);
        Option(revoked,null);
        Check(Text(Row(await Host(SimulationProject.Sessions)),"id")==Local.Hash(ids[0]+"/"+Node),
            "Riserva persa dopo scadenza o revoca");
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
            Console.WriteLine("OK · Progetto remoto, descrizioni AS, identità e riserva, cambio, scadenza, riconnessione e revoca.");
            return 0;
        }catch(Exception ex){
            Console.Error.WriteLine(ex);
            return 1;
        }finally{
            Directory.Delete(root,true);
        }
    }
}
