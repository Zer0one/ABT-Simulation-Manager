using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace AbtSim;
internal static class LocalWeb
{
    internal static WebApplication Build(IPAddress ip,int port,X509Certificate2? cert){
        // All assets are embedded. Do not monitor a VMware shared directory for appsettings.
        var settings=new WebApplicationOptions{Args=[],ContentRootPath=Environment.SystemDirectory,ApplicationName=Assembly.GetExecutingAssembly().GetName().Name};
        var builder=WebApplication.CreateEmptyBuilder(settings);
        builder.Services.AddRoutingCore();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(k=>{
            k.AddServerHeader=false;k.Limits.MaxRequestBodySize=2*1024*1024;
            if(cert==null)k.Listen(IPAddress.Loopback,0);
            else{
                k.Limits.MaxConcurrentConnections=32;
                k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(10);
                k.Listen(ip,port,endpoint=>endpoint.UseHttps(cert));
            }
        });
        return builder.Build();
    }

    internal static async Task<int> Serve(bool test,string? testRoot=null,Func<LanAddress[]>? testAddresses=null){
        if(!test&&(testRoot!=null||testAddresses!=null))throw new ArgumentException();
        var gui=new GuiControl();
        var link=new GuiLink(test,testRoot);
        using var instance=test?null:gui.TryClaim();
        if(!test && instance==null) {
            await gui.Reopen();
            return 0;
        }
        await using var app=Build(IPAddress.Loopback,0,null);
        var token=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expected=Encoding.ASCII.GetBytes("Bearer "+token);
        var assets=new Dictionary<string,(byte[] Bytes,string Type)>();
        foreach(var (file,type) in new Dictionary<string,string>{{"index.html","text/html; charset=utf-8"},{"app.css","text/css; charset=utf-8"},{"app.js","text/javascript; charset=utf-8"},{"transfer.js","text/javascript; charset=utf-8"},{"stationOps.js","text/javascript; charset=utf-8"},{"stationInfo.js","text/javascript; charset=utf-8"},{"drop.js","text/javascript; charset=utf-8"},{"icon.ico","image/x-icon"}}){
            using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream(file)??throw new InvalidOperationException();
            using var mem=new MemoryStream();stream.CopyTo(mem);
            assets["/"+file]=(mem.ToArray(),type);
        }
        string? launchError=null;
        int firstConnection=test?0:1;
        var lanPage=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(assets["/index.html"].Bytes)
            .Replace("<html lang=\"it\">","<html lang=\"it\" data-lan=\"true\">"));
        await using var lan=new GuiLan(test?testRoot:Local.Profile,testAddresses??GuiLan.Addresses,
            (context,access)=>Handle(context,access,true));
        async Task Handle(HttpContext context,GuiLan access,bool fromLan){
            var req=context.Request;
            var res=context.Response;
            var host=$"{context.Connection.LocalIpAddress}:{context.Connection.LocalPort}";
            res.Headers.CacheControl="no-store";
            res.Headers["X-Content-Type-Options"]="nosniff";
            res.Headers["Referrer-Policy"]="no-referrer";
            res.Headers["X-Frame-Options"]="DENY";
            res.Headers["Content-Security-Policy"]="default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'";
            if(req.Host.Value!=host || req.QueryString.HasValue){res.StatusCode=400;return;}
            if(fromLan&&!access.Authorized(context)){
                res.StatusCode=401;
                res.Headers.WWWAuthenticate="Basic realm=\"ABT Simulation Manager\", charset=\"UTF-8\"";
                return;
            }
            string path=req.Path.Value??"";
            if(req.Method=="GET"&&assets.TryGetValue(path=="/"?"/index.html":path,out var asset)){
                res.ContentType=asset.Type;
                await res.Body.WriteAsync(fromLan&&(path is "/" or "/index.html")?lanPage:asset.Bytes);
                return;
            }
            bool transfer=StationHttp.Matches(path);
            if((!transfer&&path!="/api")||req.Method!="POST"){res.StatusCode=404;return;}
            if(req.Headers.Origin.ToString()!=req.Scheme+"://"+host || (!transfer&&!req.HasJsonContentType())||
                !fromLan&&!CryptographicOperations.FixedTimeEquals(expected,Encoding.ASCII.GetBytes(req.Headers.Authorization.ToString()))){
                res.StatusCode=403;return;
            }
            bool entered=false,read=false;
            try{
                Request? command=transfer?await StationHttp.Read(req,context.RequestAborted):
                    await JsonSerializer.DeserializeAsync<Request>(req.Body,Local.Json,context.RequestAborted);
                if(command?.Op==null){res.StatusCode=400;return;}
                read=command.Op is "status" or "connectionInfo" or "lanInfo";
                entered=gui.Enter(read);
                if(!entered){res.StatusCode=503;return;}
                // Al primo inventario lascia tempo all'Helper di aprire la pipe.
                int connectMs=command.Op=="status" && Interlocked.Exchange(ref firstConnection,0)==1 && launchError==null?6000:420;
                int timeoutMs=command.Op switch {
                    "status"=>RemoteTransport.InventorySeconds*1000, "start"=>StartupTimeouts.ClientSeconds*1000,
                    "import" or "export" or "deployRuntime" or "exportRuntime" or "deployUnofficial" or "exportUnofficial" or "helperFolder"=>890000,
                    _=>215000};
                var reply=command.Op is "lanInfo" or "lanSet"
                    ?await access.Execute(command)
                    :await link.Call(command with{User=null},timeoutMs,connectMs,context.RequestAborted,transfer?new StationHttp(context):null);
                if(res.HasStarted){if(!reply.Ok)context.Abort();return;}
                launchError=null;
                res.StatusCode=reply.Status;
                await res.WriteAsJsonAsync(reply,Local.Json);
            }catch(OperatorError e) when(!res.HasStarted){
                res.StatusCode=400;
                await res.WriteAsJsonAsync(new Answer(false,null,e.Message,400),Local.Json);
            }catch(JsonException) when(!res.HasStarted){res.StatusCode=400;}
            catch when(!res.HasStarted){
                res.StatusCode=503;
                await res.WriteAsJsonAsync(new Answer(false,null,launchError??"Helper non raggiungibile.",503),Local.Json);
            }finally{
                if(entered)gui.Leave(read);
            }
        }
        app.Run(context=>Handle(context,lan,false));
        await app.StartAsync();
        await lan.Restore();
        string entry=app.Urls.Single()+"/#"+token;
        if(test){
            if(testRoot==null&&!Console.IsOutputRedirected)throw new InvalidOperationException();
            Console.WriteLine(entry);Console.Out.Flush();
            var input=Task.Run(()=>Console.ReadLine());
            await Task.WhenAny(input,Task.Delay(90000));
        }else{
            await gui.Run(()=>{
                launchError=link.LocalStart?Channels.StartHelperIfNeeded():null;
                Interlocked.Exchange(ref firstConnection,1);
                Process.Start(new ProcessStartInfo(entry){UseShellExecute=true})?.Dispose();
            });
        }
        await app.StopAsync();return 0;
    }
}
