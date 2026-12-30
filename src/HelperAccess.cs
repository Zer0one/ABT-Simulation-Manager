using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace AbtSim;

// La GUI locale gestisce l'abbinamento. Una GUI già autorizzata può
// configurare la ripartenza delle AS senza modificare l'accesso remoto.
internal sealed class HelperAccess : IDisposable
{
    internal const int Protocol=3; // storage.path ora identifica l'intera base dell'Helper.
    internal static bool Permitted(string op)=>op is "status" or "start" or "stop" or "pause" or "resume"
        or "restart" or "reset" or "pin" or "export" or "import" or "network" or "createTap" or "removeTap" or "autoStartSet"
        or "setStationProfile" or "setStationTuning" or "pauseProject" or "resumeProject" or "stopProject" or "restartProject" or "startProject" or "startAllProject";

    Answer Receive(Request req)
    {
        if(req.Protocol!=Protocol)return new(false,null,"Versioni del protocollo incompatibili. Aggiorna GUI e Helper.",409);
        if(req.Op=="hello")return new(true,new{protocol=Protocol});
        if(!Permitted(req.Op))return new(false,null,"Operazione disponibile solo sul PC locale.",403);
        return handle(req);
    }

    sealed record Access(string Ip,int Port,string Client,string Code,bool Enabled);
    static string FilePath=>Path.Combine(Local.Root,"helper-access.dpapi");
    readonly object gate=new();
    readonly Func<Request,Answer> handle;
    readonly Action? clearRemote;
    RemoteTransport? listener;
    Access access=new("",47890,"","",false);
    string revision=Guid.NewGuid().ToString("N");
    string? issue;
    bool closed;

    internal HelperAccess(Func<Request,Answer> receive,Action? clearRemote=null)
    {
        handle=receive;
        this.clearRemote=clearRemote;
        try{
            access=ProfileFiles.Load<Access>(FilePath)??access;
            if(access.Enabled)Start(access);
        }catch(Exception e){issue=Local.Error(e);}
    }

    static string[] Addresses()=>NetworkInterface.GetAllNetworkInterfaces()
        .Where(n=>n.OperationalStatus==OperationalStatus.Up&&n.NetworkInterfaceType!=NetworkInterfaceType.Loopback)
        .SelectMany(n=>n.GetIPProperties().UnicastAddresses)
        .Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork &&
            a.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred)
        .Select(a=>a.Address.ToString()).Distinct().ToArray();

    internal string DisplayIp(){
        try{
            var addresses=Addresses();
            if(listener!=null&&addresses.Contains(access.Ip))return access.Ip;
            return addresses.Length==0?"—":string.Join(" · ",addresses);
        }catch{return "—";}
    }

    void Start(Access cfg)
    {
        listener=Task.Run(()=>RemoteTransport.Listen(cfg.Ip,cfg.Port,cfg.Client,cfg.Code,
            req=>Task.Run(()=>Receive(req)))).GetAwaiter().GetResult();
    }
    void Stop()
    {
        var old=listener;
        listener=null;
        if(old==null)return;
        Task.Run(async()=>await old.DisposeAsync()).GetAwaiter().GetResult();
    }

    void Apply(Access cfg)
    {
        bool wasActive=listener!=null;
        Stop();
        try{
            // La chiusura dell'Helper conserva la copia. La revoca esplicita
            // e la sostituzione del client autorizzato la eliminano.
            if(!cfg.Enabled || cfg.Client!=access.Client || cfg.Code!=access.Code)
                clearRemote?.Invoke();
            if(cfg.Enabled)Start(cfg);
            ProfileFiles.Save(FilePath,cfg);
            access=cfg;issue=null;revision=Guid.NewGuid().ToString("N");
        }catch{
            Stop();
            if(wasActive)try{Start(access);}catch(Exception e){issue=Local.Error(e);}
            throw;
        }
    }

    // La copia delle impostazioni e la commutazione della base sono un'unica
    // operazione rispetto a modifiche dell'accesso HTTPS dalla GUI locale.
    internal Answer ChangeFolder(Func<Answer> change){
        lock(gate)return closed?new(false,null,"Helper in chiusura.",409):change();
    }

    internal Answer Execute(Request req)
    {
        lock(gate){
            try{
                Local.Require(!closed,"Helper in chiusura.");
                if(req.Op!="accessInfo")
                    Local.Require(req.Revision==revision,"Impostazioni cambiate. Riaprire il pannello dell’Helper.");
                if(req.Op=="accessCode"){
                    Local.Require(listener!=null,"Attivare prima il collegamento remoto.");
                    return new(true,new{code=access.Client+"/"+access.Code});
                }
                if(req.Op=="accessSet"){
                    Local.Require(req.Mode is "enabled" or "disabled","Scelta di accesso non valida.");
                    bool enable=req.Mode=="enabled";
                    var ip=enable?req.DeviceId?.Trim()??"":access.Ip;
                    var client=enable?req.Value?.Trim()??"":access.Client;
                    var port=enable?req.Number??47890:access.Port;
                    if(enable)Local.Require(Addresses().Contains(ip)&&port is >=1024 and <=65535,
                        "Seleziona un IPv4 di questo Helper e una porta tra 1024 e 65535.");
                    bool same=access.Ip==ip&&access.Client==client&&access.Port==port;
                    var secret=!enable?"":same&&!req.Force&&access.Code.Length!=0?access.Code:RemoteTransport.CreateCode();
                    Apply(new(ip,port,client,secret,enable));
                }
                var addresses=Addresses();
                bool active=listener!=null&&addresses.Contains(access.Ip);
                return new(true,new{access.Enabled,active,access.Ip,access.Port,access.Client,addresses,revision,
                    issue=issue??(access.Enabled&&!active?"Indirizzo non più disponibile. Verifica e riapplica le impostazioni.":null)});
            }catch(Exception e){return new(false,null,Local.Error(e),400);}
        }
    }

    public void Dispose(){lock(gate){closed=true;Stop();}}
}
