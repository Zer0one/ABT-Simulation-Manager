using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AbtSim;

// Fixture indipendente. Nessun accesso all'Helper, al profilo reale o alle AS.
internal sealed class OperatorError(string message):Exception(message);
internal sealed record Request(string Op,string? Value=null);
internal sealed record Answer(bool Ok,object? Data=null,string? Error=null,int Status=200);
internal static class Local
{
    internal static readonly string Root=Directory.CreateTempSubdirectory("AbtSim-Https-").FullName;
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
}
internal static class BacnetWatch
{
    internal static bool SameLink(IPAddress local,IPAddress destination,int prefix)
        =>throw new InvalidOperationException("La prova deve restare sulla loopback.");
}

internal sealed partial class RemoteTransport
{
    static void Check(bool success,string error)
    {
        if(!success)throw new InvalidOperationException(error);
    }

    static async Task Rejected(Func<Task> action,string reason,string? expected=null)
    {
        try{await action();}
        catch(OperatorError e) when(expected==null||e.Message.Contains(expected)){return;}
        throw new InvalidOperationException(reason);
    }

    static async Task Main()
    {
        var loop=IPAddress.Loopback;
        int calls=0;
        Task<Answer> Handle(Request request)
        {
            Interlocked.Increment(ref calls);
            if(request.Value=="timeout")throw new OperationCanceledException();
            return Task.FromResult(request.Op=="status" ? new Answer(true,new {count=3}) :
                new Answer(false,null,"Comando non ammesso.",403));
        }
        try{
            var code=CreateCode();
            var rotated=CreateCode();
            Check(code.Length==129 && code[..64]==rotated[..64] && code[65..]!=rotated[65..],"Rotazione e persistenza identità");
            Check(!new RemoteEndpoint("127.0.0.1",1234,code).ToString().Contains(code[65..]),"Segreto nel testo del record");
            Check(SplitCode(code)==(null,code),"Abbinamento senza IP sorgente");
            var split=SplitCode("192.0.2.246/"+code);
            Check(split.local?.Equals(IPAddress.Parse("192.0.2.246"))==true && split.code==code,"IPv4 selezionato");
            await Rejected(()=>Call(new("192.0.2.9",1234,"127.0.0.1/"+code),new("status"),default),"Loopback nel prefisso","IPv4");
            foreach(string address in new[]{"0.0.0.0","127.0.0.1","224.0.0.1","255.255.255.255","::1","localhost","127.1"})
                await Rejected(()=>Listen(address,1234,"127.0.0.1",code,Handle),"Indirizzo pubblico non valido");
            await Rejected(()=>Listen("127.0.0.1",1023,"127.0.0.1",code,Handle),"Porta privilegiata","Porta");
            var badPin=(code[0]=='A'?"B":"A")+code[1..];
            await Rejected(()=>Start(loop,0,loop,badPin,Handle),"Identità server errata","non appartiene");

            await using(var server=await Start(loop,0,loop,code,Handle)){
                var peer=new IPEndPoint(loop,new Uri(server.app.Urls.Single()).Port);
                Task<Answer> CallHere(string key,Request request)=>Send(loop,peer,key,request,CancellationToken.None);
                async Task RejectHttp(Action<HttpRequest> change,int expected)
                {
                    var ctx=new DefaultHttpContext();
                    ctx.Connection.LocalIpAddress=ctx.Connection.RemoteIpAddress=loop;
                    ctx.Connection.LocalPort=peer.Port;
                    var req=ctx.Request;
                    req.Scheme="https";
                    req.Host=new HostString(peer.ToString());
                    req.Path=Route;
                    req.Method="POST";
                    req.ContentType="application/json";
                    req.Headers.Authorization="Bearer "+code[65..];
                    var data=JsonSerializer.SerializeToUtf8Bytes(new Request("status"),Local.Json);
                    req.ContentLength=data.Length;
                    req.Body=new MemoryStream(data);
                    change(req);
                    await server.Receive(ctx,loop,loop,Handle);
                    Check(ctx.Response.StatusCode==expected,"Filtro HTTP "+expected);
                }
                await RejectHttp(r=>r.Method="GET",404);
                await RejectHttp(r=>r.Path="/other",404);
                await RejectHttp(r=>r.QueryString=new QueryString("?test"),404);
                await RejectHttp(r=>r.Headers.Origin="http://localhost",403);
                await RejectHttp(r=>r.ContentType="text/plain",415);
                await RejectHttp(r=>r.ContentLength=RequestLimit+1,413);
                var result=await CallHere(code,new Request("status"));
                Check(result.Ok && ((JsonElement)result.Data!).GetProperty("count").GetInt32()==3,"Risposta JSON");
                await Rejected(()=>CallHere(rotated,new("status")),"Segreto errato","Accesso negato");
                await Rejected(()=>CallHere(badPin,new("status")),"Pin errato","Certificato");
                await Rejected(()=>CallHere("test",new("status")),"Codice non valido","Codice");
                await Rejected(()=>CallHere(code,new("status",new string('a',RequestLimit))),"Limite POST","troppo grande");
                result=await CallHere(code,new("denied"));
                Check(!result.Ok && result.Status==403 && result.Error=="Comando non ammesso.","Risposta applicativa");
                result=await CallHere(code,new("status","timeout"));
                Check(!result.Ok && result.Status==504,"Timeout dell'inventario sul canale autenticato");
                await Rejected(()=>CallHere(code,new("start","timeout")),"Timeout di Avvia nascosto","non ha confermato");
            }
            await using(var other=await Start(loop,0,IPAddress.Parse("127.0.0.2"),rotated,Handle)){
                var peer=new IPEndPoint(loop,new Uri(other.app.Urls.Single()).Port);
                await Rejected(()=>Send(loop,peer,rotated,new("status"),CancellationToken.None),"IP chiamante non ammesso");
            }
            Check(calls==4,"Ricevuto comando duplicato o non autenticato");
            Console.WriteLine("OK HTTPS loopback, DPAPI, pin, rotazione, autorizzazione, IP, dimensione e JSON.");
        }finally{
            File.Delete(Path.Combine(Local.Root,"helper-https.dpapi"));
            Directory.Delete(Local.Root);
        }
    }
}
