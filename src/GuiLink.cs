using System.Security.Cryptography;
using System.Text.Json;

namespace AbtSim;

internal static class ProfileFiles
{
    internal static void Write(string file,byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string tmp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{
            using(var output=File.Open(tmp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                output.Write(content);output.Flush(true);
            }
            File.Move(tmp,file,true);
        }finally{if(File.Exists(tmp))File.Delete(tmp);}
    }

    internal static void Save<T>(string file,T value)
    {
        var clear=JsonSerializer.SerializeToUtf8Bytes(value,Local.Json);
        try{Write(file,ProtectedData.Protect(clear,null,DataProtectionScope.CurrentUser));}
        finally{CryptographicOperations.ZeroMemory(clear);}
    }

    internal static T? Load<T>(string file) where T:class
    {
        if(!File.Exists(file))return null;
        var clear=ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser);
        try{return JsonSerializer.Deserialize<T>(clear,Local.Json)??throw new InvalidDataException();}
        finally{CryptographicOperations.ZeroMemory(clear);}
    }
}

// I browser parlano al server della GUI. Solo la GUI apre il canale dell'Helper.
// Il codice di abbinamento non viene mai restituito alla pagina.
internal sealed class GuiLink
{
    const int DefaultPort=47890;
    sealed record Settings(bool Remote,RemoteEndpoint? Endpoint);
    readonly string file;
    readonly string root;
    GuiProjects? projects;
    readonly bool test;
    readonly bool isolated;
    readonly GuiRequests requests=new();
    Settings settings=new(false,null);
    string id=Guid.NewGuid().ToString("N");
    bool changed,broken;
    internal bool LocalStart=>!broken&&!settings.Remote;

    internal GuiLink(bool test,string? directory=null)
    {
        this.test=test;
        isolated=test&&directory!=null;
        root=directory??Local.Profile;
        file=Path.Combine(root,"gui-helper.dpapi");
        if(test)return;
        try{
            settings=ProfileFiles.Load<Settings>(file)??settings;
            if(settings.Remote&&settings.Endpoint==null)broken=true;
        }catch{broken=true;}
    }
    Answer Info()=>new(true,new{mode=broken||settings.Remote?"remote":"local",
        ip=settings.Endpoint?.Ip??"",port=settings.Endpoint?.Port??DefaultPort,
        paired=settings.Endpoint!=null,connectionId=id});
    async Task<Answer> Select(Request req,CancellationToken cancel)
    {
        Local.Require(!test,"Configurazione non disponibile nella GUI di prova.");
        var endpoint=settings.Endpoint;
        if(req.Mode=="remote"){
            string ip=req.DeviceId?.Trim()??"";
            int port=req.Number??DefaultPort;
            string code=req.Value?.Trim()??"";
            if(code.Length==0&&endpoint?.Ip==ip&&endpoint.Port==port)code=endpoint.Code;
            Local.Require(code.Length>0,"Inserisci il codice di abbinamento copiato dalla GUI locale sul PC dell’Helper.");
            endpoint=new RemoteEndpoint(ip,port,code);
            RemoteTransport.ValidateEndpoint(endpoint);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var check=await RemoteTransport.Call(endpoint,new("hello",Protocol:HelperAccess.Protocol),timeout.Token);
            if(!check.Ok)return check;
            Local.Require(check.Data is JsonElement {ValueKind:JsonValueKind.Object} obj &&
                obj.TryGetProperty("protocol",out var field)&&field.TryGetInt32(out int protocol)&&protocol==HelperAccess.Protocol,
                "Versione dell’Helper remoto non compatibile.");
        }else{
            Local.Require(req.Mode=="local","Scegli Locale o Remoto.");
            string? error=Channels.StartHelperIfNeeded();
            if(error!=null)return new(false,null,error,503);
        }
        var next=new Settings(req.Mode=="remote",endpoint);
        ProfileFiles.Save(file,next);
        settings=next;
        broken=false;changed=true;id=Guid.NewGuid().ToString("N");
        return Info();
    }

    internal async Task<Answer> Call(Request command,int timeoutMs,int connectMs,CancellationToken cancel,StationHttp? transfer=null)
    {
        if(command.Op=="connectionInfo")return Info();
        using var lease=await requests.Enter(cancel);
        if(lease==null)return new(false,null,"GUI occupata. Riprovare al termine del comando.",409);
        try{
            // Rifiuta conferme inviate da una scheda aperta prima del cambio di PC.
            if(command.ConnectionId!=id && (changed||settings.Remote||broken||command.ConnectionId!=null))
                return new(false,null,"Connessione modificata. Aggiornare la pagina.",409);
            if(command.Op=="setConnection")return lease.CanSwitch ? await Select(command,cancel)
                : new(false,null,"Attendere la fine dei comandi AS prima di cambiare Helper.",409);
            if(transfer!=null)
                Local.Require(!test&&!broken&&settings.Remote&&command.Op is "export" or "import",
                    "Per il trasferimento via browser seleziona l’Helper Linux.");
            var req=command with{ConnectionId=null,Protocol=0,Snapshot=null};
            Task<Answer> Forward(Request r)
            {
                if(isolated)return Task.FromResult(new Answer(false,null,"Helper scollegato nella prova isolata.",503));
                if(broken)return Task.FromResult(new Answer(false,null,"Riconfigura il collegamento dell’Helper.",503));
                if(!settings.Remote)return Channels.Call<Answer>(Channels.Main,r,timeoutMs,null,connectMs);
                Local.Require(HelperAccess.Permitted(r.Op),"Operazione disponibile solo nella GUI locale.");
                string? address=r.Op=="network" && r.Mode is "addressAdd" or "addressRemove" ? r.Value : null;
                return RemoteTransport.Call(settings.Endpoint!,r with{Protocol=HelperAccess.Protocol,Value=address},cancel,
                    transfer==null?null:transfer.Relay);
            }

            // Il browser non può fornire direttamente le stazioni da simulare.
            // La GUI le ricava dal proprio catalogo, anche con una pipe locale.
            if(GuiProjects.Handles(req.Op)){
                Local.Require(!test||req.Op is "status" or "folder" or "dropFolder","GUI di prova in sola lettura.");
                projects??=new GuiProjects(root,transient:test&&!isolated);
                var connection=id;
                Task<Answer> SendStation(Request request){
                    var reply=Forward(request);
                    lease.Forward(request.Op!="status");
                    return reply;
                }
                var answer=await projects.Dispatch(req,SendStation,local:LocalStart);
                return connection==id ? answer : new(false,null,"Connessione modificata. Aggiornare la pagina.",409);
            }
            if(req.Op=="qemuTune"){
                Local.Require(!test&&LocalStart,"Operazione disponibile solo nella GUI locale.");
                return await Forward(new Request(req.Op,Mode:req.Mode,Number:req.Number,Revision:req.Revision));
            }
            if(req.Op=="autoStartSet"){
                Local.Require(!test,"GUI di prova in sola lettura.");
                return await Forward(new Request(req.Op,Mode:req.Mode,Number:req.Number));
            }
            if(req.Op=="helperFolder"){
                Local.Require(!test&&LocalStart,"La cartella dati si modifica dalla GUI locale dell’Helper.");
                Local.Require(req.Mode is "pick" or "default","Comando cartella non valido.");
                var chosen=GuiRuntime.ArchiveDialog(owner=>{
                    string target=Local.Profile;
                    if(req.Mode=="pick"){
                        using var dialog=new FolderBrowserDialog{UseDescriptionForTitle=true,
                            Description="Cartella base dei dati dell’Helper su questo PC",ShowNewFolderButton=true};
                        if(dialog.ShowDialog(owner)!=DialogResult.OK)return null;
                        target=dialog.SelectedPath;
                    }
                    var result=MessageBox.Show(owner,
                        $"Usare questa cartella per i dati dell’Helper?\n\n{target}\n\n"+
                        "Il registro, le impostazioni e il simulatore importato saranno copiati qui. "+
                        "Scegli una cartella locale privata. La copia precedente rimarrà sul disco.\n\n"+
                        "I nuovi dischi delle AS saranno salvati nella sottocartella Disks. I dischi esistenti resteranno dove sono.",
                        "Cartella dati Helper",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2);
                    return result==DialogResult.Yes?target:null;
                });
                if(chosen==null)return new(true,new{cancelled=true});
                return await Forward(req with{Value=req.Mode=="pick"?chosen:null});
            }
            if(req.Op is "deployUnofficial" or "exportUnofficial" or "removeUnofficial" or "setPxcProfile"){
                Local.Require(!test&&LocalStart&&!settings.Remote,"Operazione disponibile solo nella GUI locale.");
                if(req.Op is "exportUnofficial" or "removeUnofficial")
                    Local.Require(req.Mode is "PXC" or "PXG3","Selezionare un Unofficial Pack.");
                Task<Answer> SendPack(Request request){
                    var reply=Forward(request);
                    lease.Forward(true);
                    return reply;
                }
                if(req.Op is "removeUnofficial" or "setPxcProfile")
                    return await SendPack(new(req.Op,Mode:req.Mode));
                return await GuiRuntime.Run(req.Op=="exportUnofficial",SendPack,true,req.Mode);
            }
            if(req.Op is "exportRuntime" or "deployRuntime"){
                Local.Require(!test&&LocalStart,"Operazione disponibile solo nella GUI locale.");
                return await GuiRuntime.Run(req.Op=="exportRuntime",Forward);
            }
            return await Forward(req);
        }catch(OperatorError e){return new(false,null,e.Message,command.Op=="status"?503:400);}
        catch(OperationCanceledException){return new(false,null,"Verifica interrotta. Controlla lo stato prima di ripetere il comando.",504);}
        catch(InvalidDataException e){return new(false,null,e.Message,400);}
        catch(Exception e) when(command.Op=="setConnection"||settings.Remote||GuiProjects.Handles(command.Op)){
            return new(false,null,Local.Error(e),command.Op=="status"?503:400);
        }
    }
}
