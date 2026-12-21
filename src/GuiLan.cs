using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Hosting;

namespace AbtSim;

internal sealed record LanAddress(IPAddress Ip,int Prefix);

// Secondo listener del processo GUI. Il server di avvio su loopback rimane
// disponibile anche se l'IP della scheda non esiste più o la porta è occupata.
internal sealed class GuiLan(string? directory,Func<LanAddress[]> addresses,Func<HttpContext,GuiLan,Task> handle):IAsyncDisposable
{
    sealed record Settings(bool Enabled,string Ip,int Port,string User,string PasswordHash);
    sealed record Listener(string Ip,int Port,WebApplication App,X509Certificate2 Certificate)
    {
        internal async Task Close(){
            try { await App.StopAsync(TimeSpan.FromSeconds(10)); }
            catch { /* Il listener è già escluso dal controllo di accesso. */ }
            finally { try{await App.DisposeAsync();}finally{Certificate.Dispose();} }
        }
    }

    readonly SemaphoreSlim gate=new(1,1);
    readonly PasswordHasher<string> hasher=new();
    readonly List<Task> retiring=[];
    readonly string? file=directory==null?null:Path.Combine(directory,"gui-lan.dpapi");
    volatile Settings settings=new(false,"",47891,"","");
    volatile Listener? listener;
    string revision=Guid.NewGuid().ToString("N");
    string? issue;
    bool closed;
    internal bool Active=>listener!=null;

    internal static LanAddress[] Addresses()=>NetworkInterface.GetAllNetworkInterfaces()
        .Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
        .SelectMany(n=>n.GetIPProperties().UnicastAddresses)
        .Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork&&
            a.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred&&
            a.Address.GetAddressBytes()[0] is >0 and <224 and not 127)
        .Select(a=>new LanAddress(a.Address,a.PrefixLength)).Distinct().ToArray();

    string[] Options()=>addresses().Select(a=>a.Ip.ToString()).Distinct().Order().ToArray();

    // Basic è gestito dal browser esclusivamente sulla connessione HTTPS.
    // Nessuna credenziale dell'Helper o della GUI locale viene riutilizzata.
    internal bool Authorized(HttpContext context){
        var cfg=settings;
        var active=listener;
        var conn=context.Connection;
        if(!context.Request.IsHttps||!cfg.Enabled||active==null||
            active.Ip!=conn.LocalIpAddress?.ToString()||active.Port!=conn.LocalPort||
            cfg.Ip!=active.Ip||cfg.Port!=active.Port)return false;
        if(!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(),out var auth)||
            !auth.Scheme.Equals("Basic",StringComparison.OrdinalIgnoreCase)||auth.Parameter is not {Length:>0 and <=2048})return false;
        byte[] decoded=new byte[1536];
        try{
            if(!Convert.TryFromBase64String(auth.Parameter,decoded,out var count))return false;
            string pair=new UTF8Encoding(false,true).GetString(decoded,0,count);
            int separator=pair.IndexOf(':');
            if(separator<1||pair[..separator]!=cfg.User)return false;
            return hasher.VerifyHashedPassword(cfg.User,cfg.PasswordHash,pair[(separator+1)..])!=PasswordVerificationResult.Failed
                &&ReferenceEquals(cfg,settings)&&ReferenceEquals(active,listener);
        }catch(Exception e) when(e is DecoderFallbackException or FormatException){return false;}
        finally{CryptographicOperations.ZeroMemory(decoded);}
    }

    async Task<Listener> Start(Settings cfg){
        Local.Require(Options().Contains(cfg.Ip),"IPv4 non disponibile su questo PC. Seleziona un indirizzo attivo.");
        Local.Require(cfg.Port is >=1024 and <=65535,"Indica una porta tra 1024 e 65535.");
        Local.Require(cfg.User.Length>0&&cfg.PasswordHash.Length>0,"Imposta utente e password per la GUI.");
        var ip=IPAddress.Parse(cfg.Ip);
        var cert=LanCertificate.Open(directory!,ip);
        WebApplication? app=null;
        try{
            app=LocalWeb.Build(ip,cfg.Port,cert);
            app.Run(context=>handle(context,this));
            await app.StartAsync();
            return new(cfg.Ip,cfg.Port,app,cert);
        }catch{
            if(app!=null)await app.DisposeAsync();
            cert.Dispose();
            throw new OperatorError("Impossibile avviare la GUI HTTPS. Verifica che IP e porta siano disponibili.");
        }
    }

    internal async Task Restore(){
        if(file==null)return;
        try{
            settings=ProfileFiles.Load<Settings>(file)??settings;
            if(settings.Enabled)listener=await Start(settings);
        }catch(Exception e){issue=e is OperatorError?e.Message:"Accesso LAN non avviato. Verifica le impostazioni della GUI.";}
    }

    Answer Info(){
        var cfg=settings;
        var active=listener;
        var list=Options();
        bool online=active!=null&&list.Contains(active.Ip);
        return new(true,new{cfg.Enabled,active=online,cfg.Ip,cfg.Port,cfg.User,configured=cfg.PasswordHash.Length!=0,
            addresses=list,revision,url=online?$"https://{cfg.Ip}:{cfg.Port}/":"",
            fingerprint=active?.Certificate.GetCertHashString(HashAlgorithmName.SHA256)??"",
            issue=issue??(cfg.Enabled&&!online?"Indirizzo non disponibile. Riapplica le impostazioni della GUI.":null)});
    }

    Settings Prepare(Request req){
        var cfg=settings;
        Local.Require(req.Mode is "enabled" or "disabled","Scelta di accesso LAN non valida.");
        if(req.Mode=="disabled")return cfg with{Enabled=false};
        string user=req.User?.Trim()??cfg.User;
        Local.Require(user.Length is >0 and <=64&&!user.Any(char.IsControl)&&!user.Contains(':'),
            "Inserisci un nome utente valido, senza due punti.");
        string hash=cfg.PasswordHash;
        if(!string.IsNullOrEmpty(req.Value)){
            Local.Require(req.Value.Length is >=8 and <=256&&!req.Value.Any(char.IsControl),
                "Inserisci una password da 8 a 256 caratteri.");
            hash=hasher.HashPassword(user,req.Value);
        }
        Local.Require(hash.Length!=0,"Imposta una password per la GUI.");
        return new(true,req.DeviceId?.Trim()??"",req.Number??cfg.Port,user,hash);
    }

    internal async Task<Answer> Execute(Request request){
        await gate.WaitAsync();
        try{
            if(closed||file==null)return new(false,null,"Configurazione LAN non disponibile.",403);
            if(request.Op=="lanInfo")return Info();
            if(request.Op!="lanSet"||request.Revision!=revision)
                return new(false,null,"Impostazioni cambiate. Riapri il pannello della GUI.",409);
            var next=Prepare(request);
            var old=listener;
            var reuse=old!=null&&next.Ip==old.Ip&&next.Port==old.Port&&Options().Contains(next.Ip);
            var replacement=next.Enabled?(reuse?old:await Start(next)):null;
            try{ProfileFiles.Save(file,next);}
            catch{
                if(replacement!=null&&replacement!=old)await replacement.Close();
                throw new OperatorError("Salvataggio delle impostazioni della GUI non riuscito.");
            }
            settings=next;
            listener=replacement;
            issue=null;
            revision=Guid.NewGuid().ToString("N");
            // Il comando può arrivare dal listener da chiudere. Lasciargli
            // completare la risposta senza attendere se stesso.
            retiring.RemoveAll(task=>task.IsCompletedSuccessfully);
            if(old!=null&&old!=replacement)retiring.Add(old.Close());
            return Info();
        }catch(Exception e){return new(false,null,Local.Error(e),400);}
        finally{gate.Release();}
    }

    public async ValueTask DisposeAsync(){
        await gate.WaitAsync();
        try{
            closed=true;
            var old=listener;
            listener=null;
            if(old!=null)retiring.Add(old.Close());
        }finally{gate.Release();}
        await Task.WhenAll(retiring);
    }
}
