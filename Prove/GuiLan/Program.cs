// dotnet run --project .\Prove\GuiLan\GuiLan.csproj -c Release
// Listener HTTP locale e HTTPS sulla sola loopback. Profilo temporaneo, nessuna rete esterna, Helper o VM.
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal static class ProvaGuiLan
{
    const string Ip="127.0.0.1";
    static void Check(bool success,string error)
    {
        if(!success)throw new InvalidOperationException(error);
    }

    // Il collegamento locale, compreso il frammento di sessione, resta in memoria.
    sealed class Output:StringWriter
    {
        internal readonly TaskCompletionSource<string> Entry=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void WriteLine(string? value){
            if(value?.StartsWith("http://"+Ip+":",StringComparison.Ordinal)==true)Entry.TrySetResult(value);
        }
    }

    sealed class Input(ManualResetEventSlim stop):TextReader
    {
        public override string ReadLine(){stop.Wait();return "";}
    }

    static async Task Run(string root,Func<Uri,string,Task> test)
    {
        var stdin=Console.In;
        var stdout=Console.Out;
        using var stop=new ManualResetEventSlim();
        using var input=new Input(stop);
        using var output=new Output();
        Console.SetIn(input);
        Console.SetOut(output);
        var server=LocalWeb.Serve(test:true,testRoot:root,testAddresses:()=>[new LanAddress(IPAddress.Loopback,8)]);
        try{
            var first=await Task.WhenAny(server,output.Entry.Task).WaitAsync(TimeSpan.FromSeconds(15));
            if(first==server)throw new InvalidOperationException($"GUI terminata durante l'avvio ({await server}).");
            var url=new Uri(await output.Entry.Task);
            Check(url.Host==Ip&&url.Fragment.Length>1,"Avvio locale senza sessione");
            await test(new Uri(url.GetLeftPart(UriPartial.Authority)),url.Fragment[1..]);
        }finally{
            stop.Set();
            try{Check(await server.WaitAsync(TimeSpan.FromSeconds(15))==0,"Arresto della GUI");}
            finally{Console.SetIn(stdin);Console.SetOut(stdout);}
        }
    }

    static int AvailablePort()
    {
        using var socket=new TcpListener(IPAddress.Loopback,0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    static async Task Closed(int port)
    {
        using var client=new TcpClient();
        try{await client.ConnectAsync(IPAddress.Loopback,port).WaitAsync(TimeSpan.FromSeconds(4));}
        catch(SocketException e) when(e.SocketErrorCode==SocketError.ConnectionRefused){return;}
        throw new InvalidOperationException("Listener ancora attivo dopo la chiusura");
    }

    static async Task Test(string root)
    {
        var drop=new DirectoryDrop("Prove",[
            new("Prove/Primo",Guid.NewGuid().ToString("N"),"6.1","Banco A",[
                new("Dev_A","AS900001","PXC7.E400L",900001,"192.0.2.10","Sala prove")]),
            new("Prove/Secondo",Guid.NewGuid().ToString("N"),"6.1","Banco B",[
                new("Dev_B","AS900002","PXC7.E400L",900002,"192.0.2.11","Sala prove B")])],0);
        var projects=ProjectCatalog.FromDrop(JsonSerializer.Serialize(drop,Local.Json)).Items;
        var selection=new ProjectSelection{Dropped=drop,LastProjectId=projects[0].Id,RootOverride=root};
        var file=Path.Combine(root,"gui-projects.json");
        var profile=JsonSerializer.SerializeToUtf8Bytes(selection,Local.Json);
        File.WriteAllBytes(file,profile);

        const string user="prova";
        string before=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string after=Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        string? fingerprint=null;
        using var http=new HttpClient(new HttpClientHandler{
            UseProxy=false,UseCookies=false,AllowAutoRedirect=false,
            ServerCertificateCustomValidationCallback=(req,cert,_,_)=>req.RequestUri?.Host==Ip&&
                cert!=null&&cert.MatchesHostname(Ip,allowWildcards:false,allowCommonName:false)&&
                fingerprint!=null&&cert.GetCertHashString(HashAlgorithmName.SHA256)==fingerprint
        }){Timeout=TimeSpan.FromSeconds(10)};
        static AuthenticationHeaderValue Basic(string password)=>
            new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(user+":"+password)));
        async Task<HttpResponseMessage> Send(Uri url,Request? command,string? secret,int expected,string? origin=null)
        {
            Check(url.Host==Ip,"Destinazione fuori da loopback");
            bool lan=url.Scheme==Uri.UriSchemeHttps;
            using var request=command==null?new HttpRequestMessage(HttpMethod.Get,url):
                new HttpRequestMessage(HttpMethod.Post,new Uri(url,"/api"));
            if(command!=null){
                request.Headers.Add("Origin",origin??url.GetLeftPart(UriPartial.Authority));
                request.Content=JsonContent.Create(command,options:Local.Json);
            }
            if(secret!=null)request.Headers.Authorization=lan?Basic(secret):new AuthenticationHeaderValue("Bearer",secret);
            var reply=await http.SendAsync(request);
            int status=(int)reply.StatusCode;
            Check(expected==0?status is >=400 and <500:status==expected,$"{command?.Op??"GET"} codice HTTP inatteso {status}");
            if(expected==401)Check(reply.Headers.WwwAuthenticate.Any(h=>h.Scheme=="Basic"),"Richiesta di autenticazione assente");
            return reply;
        }
        async Task<JsonElement> Post(Uri url,Request command,string? secret=null,int expected=200,string? origin=null)
        {
            using var reply=await Send(url,command,secret,expected,origin);
            if(expected!=200)return default;
            string body=await reply.Content.ReadAsStringAsync();
            Check(!body.Contains(before)&&!body.Contains(after),"Password ritornata nella risposta della GUI");
            using var doc=JsonDocument.Parse(body);
            var answer=doc.RootElement;
            Check(answer.GetProperty("ok").GetBoolean(),command.Op+" rifiutato");
            return answer.GetProperty("data").Clone();
        }
        static string Text(JsonElement data,string key)=>data.GetProperty(key).GetString()!;
        static bool Active(JsonElement info)=>info.GetProperty("active").GetBoolean();
        static Request Set(JsonElement info,int port,string? pass=null,string ip=Ip,bool enable=true)=>new("lanSet",
            Mode:enable?"enabled":"disabled",DeviceId:ip,Number:port,Revision:Text(info,"revision"),User:user,Value:pass);
        int port=0;
        Uri Lan()=>new($"https://{Ip}:{port}/");
        await Run(root,async (local,token)=>{
            port=AvailablePort();
            var info=await Post(local,new("lanInfo"),token);
            Check(!Active(info)&&!info.GetProperty("enabled").GetBoolean(),"LAN attiva al primo avvio");
            Check(info.GetProperty("addresses").EnumerateArray().Single().GetString()==Ip,"Indirizzi non isolati");
            await Post(local,new("connectionInfo"),expected:403);
            await Post(local,Set(info,port,before,"192.0.2.200"),token,0);
            await Post(local,Set(info,0,before),token,0);
            await Post(local,Set(info,port),token,0);
            await Post(local,Set(info,port,"breve"),token,0);
            await Post(local,Set(info,port,before) with{User=""},token,0);
            await Post(local,Set(info,port,before) with{User="non:valido"},token,0);
            Check(!Active(await Post(local,new("lanInfo"),token)),"Configurazione non valida applicata");
            var current=await Post(local,Set(info,port,before),token);
            Check(Active(current)&&new Uri(Text(current,"url"))==Lan(),"URL LAN non attivo");
            fingerprint=Text(current,"fingerprint");
            Check(fingerprint.Length==64&&fingerprint.All(char.IsAsciiHexDigit),"Impronta del certificato non valida");
            await Post(local,Set(info,port,enable:false),token,0);
            using(var occupied=new TcpListener(IPAddress.Loopback,0)){
                occupied.Start();
                int busy=((IPEndPoint)occupied.LocalEndpoint).Port;
                await Post(local,Set(current,busy),token,0);
            }
            var restored=await Post(local,new("lanInfo"),token);
            Check(Active(restored)&&new Uri(Text(restored,"url"))==Lan(),"La porta occupata ha interrotto la GUI");
            using var rejected=await Send(Lan(),null,null,401);
            using var wrong=await Send(Lan(),null,after,401);
            using var ok=await Send(Lan(),null,before,200);
            string page=await ok.Content.ReadAsStringAsync();
            Check(page.Contains("data-lan=\"true\"")&&!page.Contains(token),"Pagina LAN o sessione locale non isolata");
            Check(!(await http.GetStringAsync(local)).Contains("data-lan=\"true\""),"Pagina locale in modalità LAN");
            await Post(Lan(),new("connectionInfo"),expected:401);
            await Post(Lan(),new("connectionInfo"),after,401);
            await Post(Lan(),new("connectionInfo"),before,403,origin:local.GetLeftPart(UriPartial.Authority));
            var id=Text(await Post(Lan(),new("connectionInfo"),before),"connectionId");
            var view=await Post(Lan(),new("status",ConnectionId:id),before);
            Check(view.GetProperty("projects").EnumerateArray().Any(p=>Text(p,"name")=="Banco A")&&
                Text(view.GetProperty("stations")[0],"description")=="Sala prove","Catalogo LAN incompleto");
            var other=await Post(Lan(),new("status",projects[1].Id,ConnectionId:id,Remember:true),before);
            Check(Text(other.GetProperty("stations")[0],"code")=="AS900002","Cambio progetto LAN");
            Check(Active(await Post(Lan(),new("lanInfo",ConnectionId:id),before)),"Impostazioni LAN non accessibili");
            var rotated=await Post(Lan(),Set(restored,port,after),before);
            Check(Active(rotated),"Rotazione password non riuscita");
            fingerprint=Text(rotated,"fingerprint");
            await Post(Lan(),new("connectionInfo"),before,401);
            await Post(Lan(),new("connectionInfo"),after);
            await Post(local,new("connectionInfo"),expected:403);
            await Post(local,new("connectionInfo"),token);
        });
        await Closed(port);
        foreach(var path in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)){
            var bytes=File.ReadAllBytes(path);
            foreach(string password in new[]{before,after})
                Check(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(password))<0&&
                    bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(password))<0,"Password in chiaro nel profilo");
        }
        await Run(root,async (local,token)=>{
            var info=await Post(local,new("lanInfo"),token);
            Check(Active(info)&&new Uri(Text(info,"url"))==Lan(),"Configurazione LAN persa al riavvio");
            Check(Text(info,"fingerprint")==fingerprint,"Certificato diverso al riavvio");
            await Post(Lan(),new("connectionInfo"),before,401);
            await Post(Lan(),new("connectionInfo"),after);
            int oldPort=port;
            var oldEndpoint=Lan();
            port=AvailablePort();
            // La richiesta di cambio porta deve concludersi sul listener precedente.
            var moved=await Post(oldEndpoint,Set(info,port,"") with{User=null},after);
            Check(Active(moved)&&new Uri(Text(moved,"url"))==Lan(),"Cambio di porta senza reinserire le credenziali");
            fingerprint=Text(moved,"fingerprint");
            await Closed(oldPort);
            await Post(Lan(),new("connectionInfo"),after);
            var disabled=await Post(Lan(),Set(moved,port,enable:false),after);
            Check(!Active(disabled)&&!disabled.GetProperty("enabled").GetBoolean(),"Disattivazione LAN");
            await Closed(port);
            await Post(local,new("connectionInfo"),token);
        });
        await Run(root,async (local,token)=>{
            Check(!Active(await Post(local,new("lanInfo"),token)),"Riattivazione LAN inattesa");
            await Closed(port);
        });
    }

    static async Task Main()
    {
        var root=Directory.CreateTempSubdirectory("ABTSimTest-GuiLan-");
        try{
            await Test(root.FullName);
            Console.WriteLine("OK GUI HTTPS su loopback, HTTP Basic, rotazione credenziali, catalogo, conflitto, riavvio e disattivazione.");
        }finally{
            root.Delete(recursive:true);
        }
    }
}
