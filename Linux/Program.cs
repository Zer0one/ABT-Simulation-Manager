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
    string? Mode=null,string? DeviceId=null,string? ConnectionId=null,int Protocol=0,SimulationProject? Snapshot=null,string? User=null);
internal sealed record Answer(bool Ok,object? Data=null,string? Error=null,int Status=200);

internal static class Local
{
    internal static readonly string Root="/var/lib/abt-sim";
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
    internal static readonly string Inbox=Path.Combine(Local.Root,"Incoming");
    static bool Equal(string a,string b)=>CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a),Encoding.UTF8.GetBytes(b));

    static string GuiAuthorization(string directory)
    {
        string Read(string name)=>File.ReadAllText(Path.Combine(directory,name)).TrimEnd('\r','\n');
        var user=Read("username");
        var password=Read("password");
        Local.Require(!string.IsNullOrWhiteSpace(user) && !user.Contains(':') && !user.Any(char.IsControl) &&
            !string.IsNullOrWhiteSpace(password) && !password.Any(char.IsControl), "Credenziali GUI non valide.");
        return "Basic "+Convert.ToBase64String(Encoding.UTF8.GetBytes(user+":"+password));
    }

    static async Task<int> Main(string[] args)
    {
        if(args is ["--self-test"]) {
            Vm.SelfTest();
            Console.WriteLine("OK QEMU ARM, QCOW2 e comandi QMP");
            return 0;
        }
        if(args.Length!=1||args[0] is not ("gui" or "helper")) return 2;
        bool gui=args[0]=="gui";
        Directory.CreateDirectory(Inbox);
        var ip=IPAddress.Parse(File.ReadAllText("/run/abt-address/ip").Trim());
        using var cert=X509Certificate2.CreateFromPemFile(Config+"cert.pem",Config+"key.pem");
        string? paired=File.Exists(Config+"client") ? IPAddress.Parse(File.ReadAllText(Config+"client").Trim()).ToString() : null;
        var auth=gui ? GuiAuthorization(Config)
            : "Bearer "+File.ReadAllText(Config+"pair-token").Trim();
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
            if(gui||paired!=null) k.Listen(ip,gui?47891:47890,x=>x.UseHttps(cert));
        });
        await using var app=builder.Build();
        using var engine=gui?null:new Engine();
        using var client=gui?new Gui(SocketPath):null;
        var gate=new object();
        bool preparing=false;
        app.Run(async context=>{
            var req=context.Request;
            var res=context.Response;
            res.Headers.CacheControl="no-store";
            res.Headers["X-Content-Type-Options"]="nosniff";
            res.Headers["Referrer-Policy"]="no-referrer";
            res.Headers["Content-Security-Policy"]="default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            bool socket=!gui&&!req.IsHttps&&context.Connection.LocalIpAddress==null;
            if(!socket){
                if(!req.IsHttps||req.Host.Value!=$"{ip}:{context.Connection.LocalPort}"||
                    (!gui&&(context.Connection.RemoteIpAddress?.ToString()!=paired||req.Headers.ContainsKey("Origin")))){
                    res.StatusCode=403;return;
                }
                if(req.Headers.Authorization.Count!=1||!Equal(auth,req.Headers.Authorization.ToString())){
                    res.StatusCode=401;
                    if(gui) res.Headers.WWWAuthenticate="Basic realm=\"ABT Simulation Manager\", charset=\"UTF-8\"";
                    return;
                }
            }
            try{
                if(gui){
                    if(req.Method=="GET"){await Gui.Asset(context);return;}
                    if(req.Method!="POST" || req.Headers.Origin.ToString()!="https://"+req.Host.Value ||
                        req.Headers["X-ABT"].ToString()!="1"){res.StatusCode=403;return;}
                    await Write(context,await client!.Handle(context));return;
                }
                if(req.Method!="POST" || req.Path.Value!=(socket?"/api":"/v1/request")||!req.HasJsonContentType()){
                    res.StatusCode=404;return;
                }
                var cmd=await Read(req,context.RequestAborted);
                if(!socket && (cmd.Protocol!=3 || cmd.Op is not ("hello" or "status" or "pin" or "start" or "stop" or "pause" or "resume" or "restart" or "reset"))){
                    await Write(context,new(false,null,"Comando remoto non disponibile.",403));return;
                }
                Answer result;
                lock(gate){
                    if(preparing) result=new(false,null,"Aggiornamento in corso.",503);
                    else if(socket && cmd.Op=="prepareUpdate"){
                        engine!.CheckIdle();
                        preparing=true;result=new(true,null);
                    }else if(socket && cmd.Op=="runtime"){
                        Local.Require(Guid.TryParseExact(cmd.Value,"N",out _),"Caricamento non valido.");
                        engine!.ImportRuntime(Path.Combine(Inbox,cmd.Value+".abtruntime"));
                        result=new(true,null);
                    }else result=engine!.Execute(cmd,remote:!socket);
                }
                await Write(context,result);
            }catch(Exception e) when(!res.HasStarted){
                var reply=e switch{
                    HttpRequestException=>new Answer(false,null,"Helper non raggiungibile.",503),
                    JsonException or Microsoft.AspNetCore.Http.BadHttpRequestException=>new Answer(false,null,"Richiesta non valida o troppo grande.",400),
                    _=>new Answer(false,null,Local.Error(e),400)
                };
                await Write(context,reply);
            }
        });
        await app.RunAsync();
        return 0;
    }

    internal static async Task<Request> Read(HttpRequest req,CancellationToken cancel){
        Local.Require(req.HasJsonContentType() && req.ContentLength is >0 and <=ApiLimit,"Richiesta non valida.");
        var data=await JsonSerializer.DeserializeAsync<Request>(req.Body,Local.Json,cancel);
        return data?.Op!=null ? data : throw new OperatorError("Comando mancante.");
    }

    static async Task Write(HttpContext ctx,Answer reply){
        // Il client Windows legge Answer.Status dal JSON per le operazioni gestite.
        if(ctx.Request.Path!="/v1/request") ctx.Response.StatusCode=reply.Status;
        await ctx.Response.WriteAsJsonAsync(reply,Local.Json);
    }
}
