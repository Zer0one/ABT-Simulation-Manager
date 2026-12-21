using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AbtSim;

// La GUI legge il progetto, l'Helper riceve solo il catalogo delle stazioni.
internal sealed class Gui : IDisposable
{
    static readonly string ProjectFile=Path.Combine(Local.Root,"gui-project.json");
    static readonly string Version=typeof(Gui).Assembly.GetName().Version!.ToString(3);
    readonly SemaphoreSlim upload=new(1,1);
    readonly HttpClient helper;
    volatile SimulationProject? selected;

    internal Gui(string socketPath)
    {
        if(File.Exists(ProjectFile)){
            selected=JsonSerializer.Deserialize<SimulationProject>(File.ReadAllBytes(ProjectFile),Local.Json);
            selected?.Validate(selected.Id);
        }
        helper=new HttpClient(new SocketsHttpHandler {
            UseProxy=false,
            ConnectCallback=async (_,cancel)=>{
                var sock=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
                try {
                    await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath),cancel);
                    return new NetworkStream(sock,true);
                }catch{sock.Dispose();throw;}
            }
        }) { Timeout=TimeSpan.FromMinutes(8) };
    }

    internal static async Task Asset(HttpContext ctx)
    {
        var (key,mime)=ctx.Request.Path.Value switch {
            "/" => ("index.html","text/html; charset=utf-8"),
            "/app.css"=>("app.css","text/css; charset=utf-8"),
            "/app.js"=>("app.js","text/javascript; charset=utf-8"),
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
        using var response=await helper.PostAsync("http://localhost/api",body);
        return await response.Content.ReadFromJsonAsync<Answer>(Local.Json) ??
            throw new OperatorError("Risposta dell’Helper non valida.");
    }

    internal async Task<Answer> Handle(HttpContext ctx)
    {
        var req=ctx.Request;
        if(req.Path=="/project"||req.Path=="/runtime") return await Upload(ctx,req.Path=="/project");
        if(req.Path!="/api")return new(false,null,"Percorso non disponibile.",404);
        var cmd=await Program.Read(req,ctx.RequestAborted);
        Local.Require(cmd.Snapshot==null,"Dati di progetto non ammessi dal browser.");
        if(cmd.Op is "keySet" or "keyClear")
            return await Send(new(cmd.Op,ImageId:cmd.ImageId,Value:cmd.Value,Revision:cmd.Revision));
        Local.Require(cmd.Op is "status" or "start" or "stop" or "pause" or "resume" or "restart" or "reset" or "pin",
            "Comando non disponibile.");
        var project=selected;
        // Per le viste dell’Helper il browser invia solo l’identificatore scelto.
        // L’Helper controlla che corrisponda ancora al progetto condiviso.
        bool helperView=cmd.ProjectId==SimulationProject.Sessions || SimulationProject.IsRemote(cmd.ProjectId);
        var id=helperView ? cmd.ProjectId : project?.Id;
        if(cmd.Op!="status")Local.Require(id!=null && cmd.ProjectId==id,"Progetto cambiato. Aggiornare la vista.");
        var answer=await Send(new(cmd.Op,id,cmd.StationId,cmd.Number,Revision:cmd.Revision,Snapshot:helperView?null:project));
        if(!answer.Ok || cmd.Op!="status")return answer;
        return new(true,new {
            project=project==null?null:new {project.Id,project.Name},
            inventory=answer.Data,version=Version
        });
    }

    async Task<Answer> Upload(HttpContext ctx,bool project)
    {
        var req=ctx.Request;
        var suffix=project?".ABTArchive":".abtruntime";
        string name=Uri.UnescapeDataString(req.Headers["X-Filename"].ToString());
        Local.Require(req.ContentLength is >0 && name.EndsWith(suffix,StringComparison.OrdinalIgnoreCase),
            "Selezionare un file "+suffix+".");
        if(!await upload.WaitAsync(0))return new(false,null,"Caricamento già in corso.",409);
        var id=Guid.NewGuid().ToString("N");
        string path=Path.Combine(Program.Inbox,id+suffix);
        try {
            Local.Require(new DriveInfo(Local.Root).AvailableFreeSpace>2*req.ContentLength+512L*1024*1024,
                "Spazio insufficiente per l’importazione.");
            await using(var temp=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true))
                await req.Body.CopyToAsync(temp,ctx.RequestAborted);
            if(!project)return await Send(new("runtime",Value:id));
            var next=ProjectStore.Read(path,name);
            var bytes=JsonSerializer.SerializeToUtf8Bytes(next,Local.Json);
            Local.Require(bytes.Length<Program.ApiLimit-4096,"Progetto troppo grande per l’Helper.");
            await File.WriteAllBytesAsync(ProjectFile+".tmp",bytes);
            File.Move(ProjectFile+".tmp",ProjectFile,true);
            selected=next;
            return new(true,new {next.Id,next.Name});
        }finally{upload.Release();File.Delete(path);}
    }

    public void Dispose(){helper.Dispose();upload.Dispose();}
}
