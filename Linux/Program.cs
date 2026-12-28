using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace AbtSim;

internal sealed class OperatorError(string message) : Exception(message);
internal sealed record Request(string Op,string? ProjectId=null,string? StationId=null,int? Number=null,
    string? ImageId=null,string? Value=null,string? Revision=null,bool Force=false,bool Remember=false,
    string? Mode=null,string? DeviceId=null,string? ConnectionId=null,int Protocol=0,SimulationProject? Snapshot=null,string? User=null,
    string[]? StationIds=null);
internal sealed record Answer(bool Ok,object? Data=null,string? Error=null,int Status=200);

internal static class Local
{
    internal const string Profile="/var/lib/abt-sim";
    internal static string Root=>DataPaths.Current;
    internal static string Siemens=>RuntimeStore.Root;
    internal static string BaseDisk=>RuntimeStore.BaseDisk;
    internal static string LayerReference=>BaseDisk;
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    internal static void Require(bool ok,string message) { if(!ok) throw new OperatorError(message); }
    internal static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    internal static string FileHash(string path) {
        using var f=File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(f));
    }
    internal static string Error(Exception e)=> e switch {
        OperatorError => e.Message,
        TimeoutException or OperationCanceledException => "Operazione scaduta. Verificare lo stato prima di riprovare.",
        UnauthorizedAccessException => "Permessi insufficienti. Verificare il servizio e le cartelle.",
        IOException => "Verificare il disco, la TAP e la disponibilità del servizio.",
        _ => "Operazione non riuscita ("+e.GetType().Name+")."
    };
}

internal static class Program
{
    const string SocketPath="/run/abt-sim/helper.sock";
    const string Config="/etc/abt-sim/";
    const long UploadLimit=2200L*1024*1024;
    internal const int ApiLimit=2*1024*1024;
    internal static readonly string Inbox=Path.Combine(Local.Profile,"Incoming");

    static async Task<int> Main(string[] args)
    {
        if(args is ["bridge" or "observe"]) {
            using var stop=new CancellationTokenSource();
            using var signal=System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx=>{ctx.Cancel=true; stop.Cancel();});
            try {
                if(args[0]=="bridge")await BridgeService.RunAsync(stop.Token);
                else await BacnetObserver.RunAsync(stop.Token);
            } catch(OperationCanceledException) when(stop.IsCancellationRequested) { }
            return 0;
        }
        if(args is ["vm",var number] && int.TryParse(number,out int tap) &&
            tap is >=1 and <=TapPool.Maximum && number==tap.ToString("D2"))return VmHost.Run(tap);
        if(args is ["--self-test"]) {
            try{
                Vm.SelfTest();
                Console.WriteLine("OK QEMU ARM, QCOW2 e comandi QMP");
                return 0;
            }catch(Exception e){
                Console.Error.WriteLine(e is OperatorError?e.Message:Local.Error(e));
                return 1;
            }
        }
        if(args.Length!=1||args[0] is not ("gui" or "helper")) return 2;
        bool gui=args[0]=="gui";
        Directory.CreateDirectory(Inbox);
        var ip=IPAddress.Parse(File.ReadAllText("/run/abt-address/ip").Trim());
        using var cert=X509Certificate2.CreateFromPemFile(Config+"cert.pem",Config+"key.pem");
        var auth=gui ? new GuiAccess(ip,cert,Config) : null;
        var builder=WebApplication.CreateSlimBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k=>{
            k.AddServerHeader=false;
            k.Limits.MaxConcurrentConnections=48;
            k.Limits.MaxRequestBodySize=gui?UploadLimit:ApiLimit;
            k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(10);
            if(!gui){
                File.Delete(SocketPath);
                k.ListenUnixSocket(SocketPath,x=>x.Protocols=HttpProtocols.Http1);
            }
            if(gui) k.Listen(ip,47891,x=>x.UseHttps(cert));
        });
        await using var app=builder.Build();
        using var engine=gui?null:new Engine();
        using var client=gui?new Gui(SocketPath,auth!):null;
        // Solo il passaggio ad una nuova versione richiede di escludere
        // ogni altra richiesta. Le singole VM sono protette dall'Engine.
        using var update=new ReaderWriterLockSlim();
        bool preparing=false;
        Answer Execute(Request cmd,bool remote,string? file=null)
        {
            bool exclusive=!remote && cmd.Op=="prepareUpdate";
            if(exclusive){
                if(!update.TryEnterWriteLock(1000))return new(false,null,"Operazioni ancora in corso. Riprovare.",409);
            }else update.EnterReadLock();
            try{
                if(preparing)return new(false,null,"Aggiornamento in corso.",503);
                if(exclusive){
                    engine!.PrepareUpdate(cmd.Number);
                    preparing=true;
                    return new(true);
                }
                if(file!=null)return engine!.TransferStation(cmd,file,remote);
                if(!remote && cmd.Protocol==0 && cmd.Op is "deployUnofficial" or "exportUnofficial" or "removeUnofficial" or "setPxcProfile"){
                    string? path=null;
                    if(cmd.Op is "deployUnofficial" or "exportUnofficial"){
                        Local.Require(Guid.TryParseExact(cmd.Value,"N",out _),"Trasferimento non valido.");
                        path=Path.Combine(Inbox,cmd.Value+".abtruntime");
                    }
                    return new(true,engine!.ManageUnofficial(cmd.Op,path,cmd.Mode));
                }
                if(!remote && cmd.Op=="runtime"){
                    Local.Require(Guid.TryParseExact(cmd.Value,"N",out _),"Caricamento non valido.");
                    return new(true,engine!.ImportRuntime(Path.Combine(Inbox,cmd.Value+".abtruntime")));
                }
                if(!remote && cmd.Op=="health")
                    return new(true,engine!.Health());
                return engine!.Execute(cmd,remote);
            }finally{
                if(exclusive)update.ExitWriteLock();
                else update.ExitReadLock();
            }
        }
        await using var listener=gui?null:new HelperListener(ip,cert,cmd=>Execute(cmd,true),engine!.ClearRemote,Config,
            (cmd,path)=>Execute(cmd,true,path));
        if(listener!=null)await listener.StartAsync();
        Task<Answer> LocalTransfer(Request cmd,string path) => Task.FromResult(
            cmd.Protocol==0?Execute(cmd,false,path):new Answer(false,null,"Protocollo non valido.",400));
        async Task Handle(HttpContext context){
            var req=context.Request;
            var res=context.Response;
            res.Headers.CacheControl="no-store";
            res.Headers["X-Content-Type-Options"]="nosniff";
            res.Headers["Referrer-Policy"]="no-referrer";
            res.Headers["Content-Security-Policy"]="default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            if(gui){
                if(!req.IsHttps||req.Host.Value!=$"{ip}:{context.Connection.LocalPort}"){
                    res.StatusCode=403;return;
                }
                if(req.Headers.Authorization.Count!=1||!auth!.Accept(req.Headers.Authorization.ToString())){
                    res.StatusCode=401;
                    res.Headers.WWWAuthenticate="Basic realm=\"ABT Simulation Manager\", charset=\"UTF-8\"";
                    return;
                }
            }
            try{
                if(gui){
                    if(req.Method=="GET"){await Gui.Asset(context);return;}
                    if(req.Method!="POST" || req.Headers.Origin.ToString()!="https://"+req.Host.Value ||
                        req.Headers["X-ABT"].ToString()!="1"){res.StatusCode=403;return;}
                    var reply=await client!.Handle(context);
                    if(!res.HasStarted)await Write(context,reply);
                    else if(!reply.Ok)context.Abort();
                    return;
                }
                if(context.Connection.LocalIpAddress==null && req.Path.Value==StationHttp.Route){
                    await StationEndpoint.Receive(context,LocalTransfer);
                    return;
                }
                if(context.Connection.LocalIpAddress!=null || req.Method!="POST" || req.Path.Value!="/api"||!req.HasJsonContentType()){
                    res.StatusCode=404;return;
                }
                var cmd=await Read(req,context.RequestAborted);
                var result=cmd.Op is "accessInfo" or "accessSet" or "accessCode"
                    ? await listener!.ExecuteAsync(cmd) : cmd.Op=="helperFolder"
                    ? await listener!.WithSettings(()=>Execute(cmd,false)) : Execute(cmd,false);
                await Write(context,result);
            }catch(Exception e) when(!res.HasStarted){
                var reply=e switch{
                    HttpRequestException=>new Answer(false,null,"Helper non raggiungibile.",503),
                    JsonException or Microsoft.AspNetCore.Http.BadHttpRequestException=>new Answer(false,null,"Richiesta non valida o troppo grande.",400),
                    _=>new Answer(false,null,Local.Error(e),400)
                };
                await Write(context,reply);
            }
        }
        app.Run(Handle);
        await app.RunAsync();
        return 0;
    }

    internal static async Task<Request> Read(HttpRequest req,CancellationToken cancel){
        Local.Require(req.HasJsonContentType() && req.ContentLength is >0 and <=ApiLimit,"Richiesta non valida.");
        var data=await JsonSerializer.DeserializeAsync<Request>(req.Body,Local.Json,cancel);
        return data?.Op!=null ? data : throw new OperatorError("Comando mancante.");
    }

    static async Task Write(HttpContext ctx,Answer reply){
        ctx.Response.StatusCode=reply.Status;
        await ctx.Response.WriteAsJsonAsync(reply,Local.Json);
    }
}
