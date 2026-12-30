using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AbtSim;

// La GUI legge il progetto, l'Helper riceve solo il catalogo delle stazioni.
internal sealed class Gui : IDisposable
{
    static readonly string Version=typeof(Gui).Assembly.GetName().Version!.ToString(3);
    readonly GuiRequests requests=new();
    readonly HttpClient helper;
    readonly RemoteClient link=new();
    static readonly string ProjectFile=Path.Combine(Local.Profile,"gui-project.json");
    SimulationProject? selected;
    readonly GuiAccess access;

    internal Gui(string socketPath, GuiAccess access)
    {
        this.access=access;
        selected=PrivateSettings.Load<SimulationProject>(ProjectFile);
        selected?.Validate(selected.Id);
        helper=new HttpClient(new SocketsHttpHandler {
            UseProxy=false,
            ConnectCallback=async (_,cancel)=>{
                var sock=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
                try {
                    await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath),cancel);
                    return new NetworkStream(sock,true);
                }catch{sock.Dispose();throw;}
            }
        }) { Timeout=TimeSpan.FromSeconds(850) };
    }

    internal static async Task Asset(HttpContext ctx)
    {
        var (key,mime)=ctx.Request.Path.Value switch {
            "/" => ("index.html","text/html; charset=utf-8"),
            "/app.css"=>("app.css","text/css; charset=utf-8"),
            "/app.js"=>("app.js","text/javascript; charset=utf-8"),
            "/transfer.js"=>("transfer.js","text/javascript; charset=utf-8"),
            "/stationOps.js"=>("stationOps.js","text/javascript; charset=utf-8"),
            "/stationInfo.js"=>("stationInfo.js","text/javascript; charset=utf-8"),
            "/icon.ico"=>("icon.ico","image/x-icon"),
            _=>("","")
        };
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(key.Length>0?key:"unknown");
        if(stream==null){ctx.Response.StatusCode=404;return;}
        ctx.Response.ContentType=mime;
        await stream.CopyToAsync(ctx.Response.Body,ctx.RequestAborted);
    }

    async Task<Answer> Send(Request cmd)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(cmd,Local.Json);
        Local.Require(bytes.Length<=Program.ApiLimit,"Progetto troppo grande per l’Helper.");
        using var body=new ByteArrayContent(bytes);
        body.Headers.ContentType=new("application/json");
        using var timeout=cmd.Op=="status"?new CancellationTokenSource(TimeSpan.FromSeconds(RemoteClient.InventorySeconds)):null;
        using var response=await helper.PostAsync("http://localhost/api",body,timeout?.Token??default);
        return await response.Content.ReadFromJsonAsync<Answer>(Local.Json) ??
            throw new OperatorError("Risposta dell’Helper non valida.");
    }

    internal async Task<Answer> Handle(HttpContext ctx)
    {
        var req=ctx.Request;
        var cancel=ctx.RequestAborted;
        bool pack=req.Path=="/api/deployUnofficial"||req.Path=="/api/exportUnofficial";
        bool upload=req.Path=="/project"||req.Path=="/runtime"||pack;
        bool transfer=StationHttp.Matches(req.Path.Value);
        if(!transfer&&!upload&&req.Path!="/api")return new(false,null,"Percorso non disponibile.",404);
        var cmd=transfer?await StationHttp.Read(req,cancel):
            upload ? new Request("upload",ConnectionId:req.Headers["X-Connection"].ToString()) : await Program.Read(req,cancel);
        Local.Require(cmd.Snapshot==null&&cmd.Protocol==0,"Dati di progetto non ammessi dal browser.");
        using var lease=await requests.Enter(cancel);
        if(lease==null)return new(false,null,"GUI occupata. Attendi il termine del comando.",409);
        if(cmd.Op=="connectionInfo")return link.Info();
        if(cmd.ConnectionId!=link.Id && !(cmd.ConnectionId==null && cmd.Op=="status" && link.IsLocal))
            return new(false,null,"Connessione modificata. Aggiorna la pagina.",409);
        if(cmd.Op=="setConnection")return lease.CanSwitch ? await link.Select(cmd,cancel)
            : new(false,null,"Attendere la fine dei comandi AS prima di cambiare Helper.",409);
        if(cmd.Op is "lanInfo" or "lanSet")return access.Execute(cmd);
        if(upload){
            if(req.Path!="/project"&&!link.IsLocal)return LocalOnly();
            if(pack){
                lease.Forward(true);
                if(req.Path=="/api/exportUnofficial")return await ExportUnofficial(ctx);
            }
            return await Upload(ctx,req.Path=="/project");
        }
        if(cmd.Op is "removeUnofficial" or "setPxcProfile"){
            if(!link.IsLocal)return LocalOnly();
            lease.Forward(true);
            return await Send(new(cmd.Op,Mode:cmd.Mode));
        }
        if(cmd.Op=="qemuTune"){
            if(!link.IsLocal)return LocalOnly();
            return await Send(new(cmd.Op,Mode:cmd.Mode,Number:cmd.Number,Revision:cmd.Revision));
        }
        if(cmd.Op is "qemuInstall" or "qemuRemove"){
            if(!link.IsLocal)return LocalOnly();
            var pending=Send(new(cmd.Op,DeviceId:cmd.DeviceId,Revision:cmd.Revision));
            lease.Forward(true);
            return await pending;
        }
        if(cmd.Op is "accessInfo" or "accessSet" or "accessCode" or "keySet" or "keyClear" or "helperFolder")
            return link.IsLocal ? await Send(cmd with {ConnectionId=null}) : LocalOnly();
        if(cmd.Op=="autoStartSet"){
            var change=new Request(cmd.Op,Mode:cmd.Mode,Number:cmd.Number);
            return link.IsLocal ? await Send(change) : await link.Send(change,cancel);
        }
        if(cmd.Op is "network" or "createTap" or "removeTap"){
            var change=new Request(cmd.Op,Number:cmd.Number,Revision:cmd.Revision,Mode:cmd.Mode,DeviceId:cmd.DeviceId,
                Value:cmd.Op=="network" && cmd.Mode is "addressAdd" or "addressRemove" ? cmd.Value : null);
            if(!link.IsLocal)return await link.Send(change,cancel);
            return await Send(change);
        }
        Local.Require(cmd.Op is "status" or "start" or "stop" or "pause" or "resume" or "restart" or "reset" or "pin" or "export" or "import"
            or "setStationProfile" or "setStationTuning" or "pauseProject" or "resumeProject" or "stopProject" or "restartProject" or "startProject" or "startAllProject",
            "Comando non disponibile.");
        return await Dispatch(cmd,cancel,transfer?new StationHttp(ctx):null,lease);
    }

    static Answer LocalOnly()=>new(false,null,"Seleziona l’Helper locale su questa macchina.",403);

    async Task<Answer> Dispatch(Request cmd,CancellationToken cancel,StationHttp? transfer,GuiRequests.Lease lease)
    {
        bool status=cmd.Op=="status",mirrored=SimulationProject.IsRemote(cmd.ProjectId);
        bool view=mirrored||cmd.ProjectId==SimulationProject.Sessions;
        if(mirrored&&!link.IsLocal)return LocalOnly();
        if(!status)Local.Require(cmd.ProjectId!=null,"Seleziona il progetto.");
        var connection=link.Id;
        var catalog=selected;
        var project=view?null:catalog;
        string? id=view?cmd.ProjectId:project?.Id;
        if(!status)Local.Require(id==cmd.ProjectId,"Progetto cambiato. Aggiorna la vista.");
        // Né il codice di abbinamento né le credenziali della GUI devono
        // essere inoltrati come parte del comando. Nessun fallback locale.
        var request=new Request(cmd.Op,id,cmd.StationId,cmd.Number,Revision:cmd.Revision,Force:cmd.Force,
            Mode:cmd.Mode,Snapshot:project,StationIds:cmd.StationIds);
        // Il cambio di Helper resta protetto fino al termine delle scritture.
        // Le letture verificano il destinatario anche al rientro.
        var local=link.IsLocal;
        if(transfer!=null){
            lease.Forward(true);
            if(!local)return await link.Send(request,cancel,transfer);
            var json=JsonSerializer.SerializeToUtf8Bytes(request,Local.Json);
            Local.Require(json.Length<=Program.ApiLimit,"Progetto troppo grande per l’Helper.");
            using var message=new HttpRequestMessage(HttpMethod.Post,"http://localhost/api");
            return await transfer.Relay(helper,message,json,cancel);
        }
        Answer reply;
        try{
            var pending=local ? Send(request) : link.Send(request,cancel);
            lease.Forward(!status);
            reply=await pending;
        }
        catch(OperationCanceledException) when(status && local){
            reply=new(false,null,"Tempo di attesa dell’inventario scaduto.",504);
        }
        catch(Exception e) when(status && e is HttpRequestException or IOException or OperationCanceledException or JsonException){
            reply=new(false,null,"Helper non raggiungibile.",503);
        }
        if(!status)return reply;
        if(connection!=link.Id)return new(false,null,"Connessione modificata. Aggiorna la pagina.",409);
        object inventory;
        if(reply.Ok){
            if(reply.Data is not JsonElement obj || obj.ValueKind!=JsonValueKind.Object ||
               !obj.TryGetProperty("projectId",out var field))throw new OperatorError("Inventario dell’Helper non valido.");
            string? returned=field.GetString();
            Local.Require(returned==id||mirrored&&returned==SimulationProject.Unavailable,"Inventario di un altro progetto.");
            if(project!=null){
                var extra=obj.TryGetProperty("unofficialModels",out var list)
                    ? list.EnumerateArray().Select(x=>x.GetString()).ToArray() : [];
                var visible=project.Stations.Where(s=>!UnofficialPack.IsCustom(s.Model) ||
                    extra.Contains(s.Model,StringComparer.OrdinalIgnoreCase));
                Local.Require(obj.GetProperty("stations").EnumerateArray().Select(s=>s.GetProperty("id").GetString())
                    .SequenceEqual(visible.Select(s=>s.Id)),"Elenco AS diverso dal progetto selezionato.");
            }
            inventory=obj;
        }else{
            inventory=new {
                projectId=mirrored?SimulationProject.Unavailable:id,helperError=reply.Error??"Helper non raggiungibile.",
                helperBusy=GuiRequests.InventoryBusy(reply),
                hasSessions=id==SimulationProject.Sessions,remoteProject=(object?)null,
                stations=project?.Stations.Where(s=>!UnofficialPack.IsCustom(s.Model)).Select(s=>new {s.Id,s.Code,s.Model,s.Ip,s.Instance,s.Description,
                    mac=SimulationProject.VmMac(project.StationKey(s)).ToUpperInvariant(),state="unknown",
                    reason="Helper non raggiungibile",bacnet="off",mode="unknown"}).ToArray()??[],
                taps=Array.Empty<object>(),models=Array.Empty<object>(),storage=(object?)null,network=(object?)null,image=(object?)null
            };
        }
        return new(true,new {
            project=catalog==null?null:new {catalog.Id,catalog.Name},
            projects=catalog==null?Array.Empty<object>():[new {catalog.Id,catalog.Name,catalog.Version,kind="archive"}],
            inventory,version=Version
        });
    }

    async Task<Answer> Upload(HttpContext ctx,bool project)
    {
        var req=ctx.Request;
        var suffix=project?".ABTArchive":".abtruntime";
        string name=Uri.UnescapeDataString(req.Headers["X-Filename"].ToString());
        Local.Require(req.ContentLength is >0 && name.EndsWith(suffix,StringComparison.OrdinalIgnoreCase),
            "Selezionare un file "+suffix+".");
        var id=Guid.NewGuid().ToString("N");
        string path=Path.Combine(Program.Inbox,id+suffix);
        try {
            Local.Require(new DriveInfo(Program.Inbox).AvailableFreeSpace>2*req.ContentLength+512L*1024*1024,
                "Spazio insufficiente per l’importazione.");
            await using(var temp=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                await req.Body.CopyToAsync(temp,ctx.RequestAborted);
            if(!project)return await Send(new(req.Path=="/api/deployUnofficial"?"deployUnofficial":"runtime",Value:id));
            var next=ProjectStore.Read(path,name);
            Local.Require(JsonSerializer.SerializeToUtf8Bytes(next,Local.Json).Length<Program.ApiLimit-4096,"Progetto troppo grande per l’Helper.");
            PrivateSettings.Save(ProjectFile,next);
            selected=next;
            return new(true,new {next.Id,next.Name});
        }finally{File.Delete(path);}
    }

    async Task<Answer> ExportUnofficial(HttpContext ctx)
    {
        string family=ctx.Request.Query["mode"].ToString();
        Local.Require(family is "PXG3" or "PXC","Selezionare il pack da esportare.");
        var id=Guid.NewGuid().ToString("N");
        var path=Path.Combine(Program.Inbox,id+".abtruntime");
        try {
            var answer=await Send(new("exportUnofficial",Value:id,Mode:family));
            if(!answer.Ok)return answer;
            await using var zip=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            ctx.Response.ContentType="application/octet-stream";
            ctx.Response.ContentLength=zip.Length;
            ctx.Response.Headers.ContentDisposition=$"attachment; filename=\"Unofficial_Pack_{family}.abtruntime\"";
            await zip.CopyToAsync(ctx.Response.Body,ctx.RequestAborted);
            return answer;
        }finally{File.Delete(path);}
    }

    public void Dispose(){helper.Dispose();requests.Dispose();}
}
