using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AbtSim;

internal sealed record RemoteEndpoint(string Ip,int Port,string Code)
{
    public override string ToString()=>$"{Ip}:{Port}";
}

// Canale facoltativo tra i due processi Windows. Il browser comunica
// solo il server locale della GUI. La lista dei comandi ammessi spetta all'Helper.
internal sealed partial class RemoteTransport : IAsyncDisposable
{
    const string Route="/v1/request";
    internal const int InventorySeconds=15;
    const int RequestLimit=2*1024*1024, ReplyLimit=4*1024*1024;
    const SslProtocols Protocols=SslProtocols.Tls12|SslProtocols.Tls13;
    const string UnknownOutcome="Verificare lo stato della AS prima di riprovare.";
    static readonly object IdentityLock=new();
    readonly WebApplication app;
    readonly X509Certificate2 certificate;
    readonly byte[] authorization;
    int disposed;

    RemoteTransport(WebApplication app,X509Certificate2 certificate,byte[] authorization)
        =>(this.app,this.certificate,this.authorization)=(app,certificate,authorization);

    // Nessuna installazione di CA. Il certificato resta lo stesso a ogni avvio.
    // Schannel su Windows richiede una chiave utilizzabile dal profilo corrente.
    static X509Certificate2 Identity()
    {
        try{lock(IdentityLock)return ReadIdentity();}
        catch(CryptographicException){
            throw new OperatorError("Certificato HTTPS non accessibile. Verificare il profilo Windows dell’Helper.");
        }
    }

    static X509Certificate2 ReadIdentity()
    {
        var file=Path.Combine(Local.Root,"helper-https.dpapi");
        if(!File.Exists(file)){
            Directory.CreateDirectory(Local.Root);
            using var rsa=RSA.Create(3072);
            var request=new CertificateRequest("CN=ABTSimHelper",rsa,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature,true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") },true));
            var now=DateTimeOffset.UtcNow;
            using var generated=request.CreateSelfSigned(now.AddMinutes(-5),now.AddYears(10));
            byte[] pfx=generated.Export(X509ContentType.Pfx);
            try{
                byte[] encrypted=ProtectedData.Protect(pfx,null,DataProtectionScope.CurrentUser);
                using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                output.Write(encrypted);
            }finally{CryptographicOperations.ZeroMemory(pfx);}
        }
        byte[] data=ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser);
        try{return new X509Certificate2(data,(string?)null,X509KeyStorageFlags.UserKeySet);}
        finally{CryptographicOperations.ZeroMemory(data);}
    }

    internal static string CreateCode()
    {
        using var cert=Identity();
        return cert.GetCertHashString(HashAlgorithmName.SHA256)+"."+Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    }

    static (byte[] pin,string secret) Decode(string code)
    {
        if(code is not {Length:129} || code[64]!='.' ||
            !code[..64].All(char.IsAsciiHexDigit) || !code[65..].All(char.IsAsciiHexDigit))
            throw new OperatorError("Codice di abbinamento non valido.");
        return (Convert.FromHexString(code[..64]),code[65..].ToUpperInvariant());
    }

    static IPAddress Address(string input,int? port=null)
    {
        if(port is <1024 or >65535)throw new OperatorError("Porta richiesta tra 1024 e 65535.");
        if(!IPAddress.TryParse(input,out var ip)||ip.AddressFamily!=AddressFamily.InterNetwork||
            ip.ToString()!=input || ip.GetAddressBytes()[0] is 0 or 127 or >=224)
            throw new OperatorError("Indicare un singolo indirizzo IPv4 della rete locale.");
        return ip;
    }

    // Nessun DNS o percorso via gateway. In presenza di due reti sovrapposte
    // con lo stesso prefisso, evitiamo di scegliere arbitrariamente la sorgente.
    static IPAddress Source(IPAddress peer,IPAddress? selected=null)
    {
        var addresses=NetworkInterface.GetAllNetworkInterfaces()
            .Where(n=>n.OperationalStatus==OperationalStatus.Up && n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
            .SelectMany(n=>n.GetIPProperties().UnicastAddresses)
            .Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork).ToArray();
        if(addresses.Any(a=>a.Address.Equals(peer)))
            throw new OperatorError("Usare un indirizzo remoto diverso dagli indirizzi di questo PC.");
        var candidates=addresses.Where(a=>(selected==null || selected.Equals(a.Address)) &&
            a.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred &&
            BacnetWatch.SameLink(a.Address,peer,a.PrefixLength) &&
            BacnetWatch.SameLink(peer,a.Address,a.PrefixLength))
            .OrderByDescending(a=>a.PrefixLength).ToArray();
        if(candidates.Length==0)throw new OperatorError("Verificare che gli IPv4 della GUI e dell’Helper siano sulla stessa sottorete attiva.");
        if(candidates.Length>1 && candidates[0].PrefixLength==candidates[1].PrefixLength)
            throw new OperatorError("Più indirizzi locali compatibili con questa sottorete. Verificare le interfacce.");
        return candidates[0].Address;
    }

    // Il codice copiato dall'Helper può includere l'IPv4 autorizzato della GUI.
    // È anche la sorgente da vincolare quando la NIC ha più IP sulla stessa rete.
    static (IPAddress? local,string code) SplitCode(string? value)
    {
        value??="";
        int slash=value.IndexOf('/');
        if(slash<0)return (null,value);
        return (Address(value[..slash]),value[(slash+1)..]);
    }

    internal static void ValidateEndpoint(RemoteEndpoint target)
    {
        var (selected,code)=SplitCode(target.Code);
        Decode(code);
        Source(Address(target.Ip,target.Port),selected);
    }

    internal static Task<RemoteTransport> Listen(string ip,int port,string allowedClientIp,string code,Func<Request,Task<Answer>> handle)
    {
        var local=Address(ip,port);
        var client=Address(allowedClientIp,port);
        Source(client,local);
        return Start(local,port,client,code,handle);
    }

    static async Task<RemoteTransport> Start(IPAddress local,int port,IPAddress client,string code,Func<Request,Task<Answer>> handle)
    {
        var (pin,secret)=Decode(code);
        var cert=Identity();
        WebApplication? server=null;
        try{
            if(!cert.HasPrivateKey || !CryptographicOperations.FixedTimeEquals(pin,cert.GetCertHash(HashAlgorithmName.SHA256)))
                throw new OperatorError("Il codice non appartiene a questo Helper. Generare un nuovo codice sul PC dell’Helper.");

            var builder=WebApplication.CreateEmptyBuilder(new WebApplicationOptions{
                Args=[],ContentRootPath=Environment.SystemDirectory,ApplicationName=typeof(RemoteTransport).Assembly.GetName().Name
            });
            builder.Logging.ClearProviders();
            builder.Services.AddRoutingCore();
            builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(k=>{
                k.AddServerHeader=false;
                k.Limits.MaxConcurrentConnections=8;
                k.Limits.MaxRequestBodySize=RequestLimit;
                k.Limits.MaxRequestHeadersTotalSize=8192;
                k.Limits.RequestHeadersTimeout=TimeSpan.FromSeconds(8);
                k.Limits.KeepAliveTimeout=TimeSpan.FromSeconds(5);
                k.Listen(local,port,listener=>{
                    listener.Protocols=HttpProtocols.Http1;
                    listener.Use(next=>connection=>connection.RemoteEndPoint is IPEndPoint remote && client.Equals(remote.Address)
                        ?next(connection):Task.CompletedTask);
                    listener.UseHttps(https=>{
                        https.ServerCertificate=cert;
                        https.SslProtocols=Protocols;
                        https.HandshakeTimeout=TimeSpan.FromSeconds(6);
                    });
                });
            });
            server=builder.Build();
            var transport=new RemoteTransport(server,cert,Encoding.ASCII.GetBytes("Bearer "+secret));
            server.Run(ctx=>transport.Receive(ctx,local,client,handle));
            await server.StartAsync().ConfigureAwait(false);
            return transport;
        }catch(Exception e){
            if(server!=null)await server.DisposeAsync().ConfigureAwait(false);
            cert.Dispose();
            if(e is OperatorError)throw;
            throw new OperatorError("Avvio HTTPS non riuscito. Verificare indirizzo, porta e certificato dell’Helper.");
        }
    }

    async Task Receive(HttpContext ctx,IPAddress local,IPAddress client,Func<Request,Task<Answer>> handle)
    {
        var req=ctx.Request;
        var res=ctx.Response;
        res.Headers.CacheControl="no-store";
        res.Headers.Connection="close";
        if(!req.IsHttps || !local.Equals(ctx.Connection.LocalIpAddress) || !client.Equals(ctx.Connection.RemoteIpAddress) ||
           req.Host.Value!=$"{local}:{ctx.Connection.LocalPort}" || req.Headers.ContainsKey("Origin") ||
           req.Headers.Authorization.Count!=1 || !CryptographicOperations.FixedTimeEquals(authorization,
              Encoding.ASCII.GetBytes(req.Headers.Authorization.ToString()))){
            res.StatusCode=403;
            return;
        }
        if(req.Method!="POST" || req.Path.Value!=Route || req.QueryString.HasValue){res.StatusCode=404;return;}
        if(!req.HasJsonContentType() || req.Headers.ContainsKey("Content-Encoding")){res.StatusCode=415;return;}
        if(req.ContentLength is null or <=0 or >RequestLimit){res.StatusCode=413;return;}
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try{
            Request? request;
            try{request=await JsonSerializer.DeserializeAsync<Request>(req.Body,Local.Json,limit.Token);}
            catch(JsonException){res.StatusCode=400;return;}
            if(string.IsNullOrWhiteSpace(request?.Op)){res.StatusCode=400;return;}

            // Un comando già partito può terminare anche se si perde il collegamento.
            // Non ripetere l'operazione e non restituire dettagli di eccezioni interne.
            limit.CancelAfter(TimeSpan.FromSeconds(request.Op switch {
                "start"=>StartupTimeouts.HelperSeconds, "import" or "export"=>840, _=>195 }));
            var answer=await Task.Run(()=>handle(request),limit.Token).WaitAsync(limit.Token);
            var data=JsonSerializer.SerializeToUtf8Bytes(answer,Local.Json);
            if(data.Length>ReplyLimit){res.StatusCode=500;return;}
            res.ContentType="application/json";
            res.ContentLength=data.Length;
            await res.Body.WriteAsync(data,limit.Token);
        }catch(OperationCanceledException) when(!res.HasStarted){res.StatusCode=504;}
        catch when(!res.HasStarted){res.StatusCode=500;}
    }

    internal static Task<Answer> Call(RemoteEndpoint target,Request request,CancellationToken cancel,
        Func<HttpClient,HttpRequestMessage,byte[],CancellationToken,Task<Answer>>? relay=null)
    {
        var peer=Address(target.Ip,target.Port);
        var (selected,code)=SplitCode(target.Code);
        return Send(Source(peer,selected),new IPEndPoint(peer,target.Port),code,request,cancel,relay);
    }

    static async Task<Answer> Send(IPAddress local,IPEndPoint peer,string code,Request request,CancellationToken cancel,
        Func<HttpClient,HttpRequestMessage,byte[],CancellationToken,Task<Answer>>? relay=null)
    {
        var (pin,secret)=Decode(code);
        var body=JsonSerializer.SerializeToUtf8Bytes(request,Local.Json);
        if(body.Length>RequestLimit)throw new OperatorError("Richiesta troppo grande per l’Helper remoto.");
        int connections=0;
        bool pinFailed=false,verified=false;
        using var handler=new SocketsHttpHandler{
            UseCookies=false,UseProxy=false,AllowAutoRedirect=false,
            MaxResponseHeadersLength=16,ConnectTimeout=TimeSpan.FromSeconds(8),
            ConnectCallback=async (_,ct)=>{
                if(Interlocked.Increment(ref connections)!=1)throw new IOException();
                var socket=new Socket(AddressFamily.InterNetwork,SocketType.Stream,ProtocolType.Tcp);
                try{
                    socket.Bind(new IPEndPoint(local,0));
                    await socket.ConnectAsync(peer,ct).ConfigureAwait(false);
                    return new NetworkStream(socket,ownsSocket:true);
                }catch{socket.Dispose();throw;}
            },
            SslOptions=new SslClientAuthenticationOptions{
                EnabledSslProtocols=Protocols,AllowTlsResume=false,
                CertificateChainPolicy=new X509ChainPolicy{DisableCertificateDownloads=true,RevocationMode=X509RevocationMode.NoCheck},
                RemoteCertificateValidationCallback=(_,cert,_,_)=>{
                    // Certificato autofirmato. La fiducia deriva dall'impronta
                    // completa scambiata fuori banda, mai dal primo collegamento.
                    pinFailed=cert is not X509Certificate2 c || DateTime.Now<c.NotBefore || DateTime.Now>c.NotAfter ||
                        !CryptographicOperations.FixedTimeEquals(pin,c.GetCertHash(HashAlgorithmName.SHA256));
                    verified=!pinFailed;
                    return verified;
                }
            }
        };
        using var http=new HttpClient(handler){
            Timeout=TimeSpan.FromSeconds(relay!=null || request.Op is "import" or "export"
                ?850:request.Op switch { "status"=>InventorySeconds, "start"=>StartupTimeouts.ClientSeconds, _=>200 }),
            MaxResponseContentBufferSize=ReplyLimit};
        using var message=new HttpRequestMessage(HttpMethod.Post,$"https://{peer}{Route}"){
            Version=HttpVersion.Version11,VersionPolicy=HttpVersionPolicy.RequestVersionExact,
            Content=new ByteArrayContent(body)
        };
        message.Headers.ConnectionClose=true;
        message.Headers.Authorization=new AuthenticationHeaderValue("Bearer",secret);
        message.Content.Headers.ContentType=new MediaTypeHeaderValue("application/json");
        try{
            if(relay!=null)return await relay(http,message,body,cancel).ConfigureAwait(false);
            using var response=await http.SendAsync(message,cancel).ConfigureAwait(false);
            if(response.StatusCode==HttpStatusCode.Forbidden)
                throw new OperatorError("Accesso negato. Verificare codice e IP della GUI autorizzata.");
            if(request.Op=="status" && response.StatusCode==HttpStatusCode.GatewayTimeout)
                return new(false,null,"Tempo di attesa dell’inventario scaduto.",504);
            if(response.StatusCode!=HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType!="application/json")
                throw new OperatorError("L’Helper remoto non ha confermato il comando. "+UnknownOutcome);
            var bytes=await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false);
            return JsonSerializer.Deserialize<Answer>(bytes,Local.Json)??throw new JsonException();
        }catch(OperationCanceledException) when(!cancel.IsCancellationRequested){
            // Un timeout di connessione non dimostra che l'Helper sia raggiungibile.
            if(request.Op=="status" && verified)
                return new(false,null,"Tempo di attesa dell’inventario scaduto.",504);
            throw new OperatorError("Tempo di attesa dell’Helper remoto scaduto. "+UnknownOutcome);
        }catch(HttpRequestException) when(pinFailed){
            throw new OperatorError("Certificato dell’Helper remoto diverso o scaduto. Verificare l’abbinamento.");
        }catch(Exception e) when(e is HttpRequestException or JsonException or IOException){
            throw new OperatorError("Comunicazione HTTPS con l’Helper interrotta. "+UnknownOutcome);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        try{
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try{await app.StopAsync(timeout.Token).ConfigureAwait(false);}
            finally{await app.DisposeAsync().ConfigureAwait(false);}
        }finally{
            CryptographicOperations.ZeroMemory(authorization);
            certificate.Dispose();
        }
    }
}
