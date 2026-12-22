using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace AbtSim;

// Servizio separato con CAP_NET_ADMIN. Soltanto i bridge Linux già esistenti
// possono ricevere le TAP. Schede, routing e gateway del PC non sono modificabili.
internal sealed partial class BridgeService
{
    internal const string RevisionChanged="Configurazione di rete cambiata. Aggiornare la vista.";
    const string Home="br-abt", FileName="/var/lib/abt-bridge/bridges.json";
    sealed record Config(string Bridge, Dictionary<string,string[]> Profiles);
    sealed record Address(string Cidr, string Label, bool Secondary);
    sealed record Link(string Name, string? Master, bool Up, bool Carrier, bool IsBridge, Address[] Ips,
        int Index,bool GlobalV6);
    sealed record View(Dictionary<string,Link> Links, HashSet<string> Protected, string Management, string? Shared);
    Config config=new(Home,new());
    string? failure;

    static bool Valid(string? name) => name is {Length:>0 and <=15} and not "." and not ".." &&
        char.IsAsciiLetterOrDigit(name[0]) && name.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    static string Label(string dev)=>dev.Length<=11?dev+":abt":dev;
    static string Sys(string name,string field)=>File.ReadAllText("/sys/class/net/"+name+"/"+field).Trim();
    static void Check(bool ok,string message) { if(!ok)throw new OperatorError(message); }

    static string Ip(params string[] args)
    {
        var info=new ProcessStartInfo(File.Exists("/usr/sbin/ip")?"/usr/sbin/ip":"/usr/bin/ip"){
            UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(string value in args)info.ArgumentList.Add(value);
        using var p=Process.Start(info)??throw new IOException();
        var output=p.StandardOutput.ReadToEndAsync();
        var error=p.StandardError.ReadToEndAsync();
        if(!p.WaitForExit(3000)){p.Kill();throw new TimeoutException();}
        Task.WaitAll(output,error);
        Check(p.ExitCode==0,"Linux ha rifiutato la configurazione di rete. Controllare porte, indirizzi e permessi.");
        return output.Result;
    }

    static View Inspect()
    {
        using var doc=JsonDocument.Parse(Ip("-j","address","show"));
        var links=new Dictionary<string,Link>();
        var reserved=new HashSet<string>();
        string management=File.ReadAllText("/run/abt-address/ip").Trim();
        const string sharedPath="/run/abt-address/shared-bridge";
        string? shared=File.Exists(sharedPath)?File.ReadAllText(sharedPath).Trim():null;
        foreach(var item in doc.RootElement.EnumerateArray()){
            string name=item.GetProperty("ifname").GetString()!;
            var flags=item.GetProperty("flags").EnumerateArray().Select(f=>f.GetString()).ToArray();
            var ips=new List<Address>();
            bool globalV6=false;
            foreach(var address in item.GetProperty("addr_info").EnumerateArray()){
                if(address.GetProperty("family").GetString()!="inet"){
                    globalV6|=address.TryGetProperty("scope",out var scope) && scope.GetString()=="global";
                    continue;
                }
                string local=address.GetProperty("local").GetString()!;
                if(local==management)reserved.Add(name);
                ips.Add(new(local+"/"+address.GetProperty("prefixlen").GetInt32(),
                    address.TryGetProperty("label",out var label)?label.GetString()!:"",
                    address.TryGetProperty("secondary",out var second)&&second.ValueKind==JsonValueKind.True));
            }
            links[name]=new(name,item.TryGetProperty("master",out var master)?master.GetString():null,
                flags.Contains("UP"),flags.Contains("LOWER_UP"),
                Valid(name)&&Directory.Exists("/sys/class/net/"+name+"/bridge"),ips.ToArray(),
                item.GetProperty("ifindex").GetInt32(),globalV6);
        }
        foreach(string family in new[]{"-4","-6"}){
            using var routes=JsonDocument.Parse(Ip("-j",family,"route","show","default"));
            foreach(var item in routes.RootElement.EnumerateArray())
                if(item.TryGetProperty("dev",out var dev))reserved.Add(dev.GetString()!);
        }
        foreach(string dev in reserved.ToArray())
            if(links.GetValueOrDefault(dev)?.Master is { } parent)reserved.Add(parent);
        return new(links,reserved,management,shared);
    }

    string[] OtherPorts(View view,string name) => view.Links.Values
        .Where(d=>d.Master==name && !Pool.Contains(d.Name)).Select(d=>d.Name).Order().ToArray();

    string? Problem(View view,string name)
    {
        if(!view.Links.TryGetValue(name,out var link) || !link.IsBridge)return "Bridge non disponibile.";
        if(view.Shared!=null){
            if(name!=view.Shared || name==Home)return "È configurato un unico bridge condiviso con la gestione.";
            if(!link.Ips.Any(a=>a.Cidr.Split('/')[0]==view.Management))
                return "IPv4 di gestione assente sul bridge condiviso.";
        }else if(view.Protected.Contains(name))return "Bridge di gestione o con gateway predefinito.";
        if(link.Master!=null || !link.Up)return "Bridge disattivato o subordinato a un’altra interfaccia.";
        var ports=OtherPorts(view,name);
        if(ports.Any(view.Protected.Contains))return "Il bridge contiene una porta di gestione.";
        if(name==Home && (Sys(Home,"ifalias")!="abt-sim" || ports.Length!=0))
            return "Il bridge interno è riservato alle TAP del simulatore.";
        return null;
    }

    void CheckPool(View view)
    {
        foreach(string name in Pool)
            Check(view.Links.TryGetValue(name,out var tap) && tap.Up && OwnsTap(view,tap),
                "Controllare le TAP del Manager prima di cambiare bridge.");
    }

    string[] Profile(string name)=>config.Profiles.GetValueOrDefault(name)??[];
    bool Managed(View view,Link link,Address a)=>a.Cidr.Split('/')[0]!=view.Management &&
        Profile(link.Name).Contains(a.Cidr) && a.Label==Label(link.Name);

    BridgeInfo Snapshot(View view)
    {
        string selected=config.Bridge;
        var devices=view.Links.Values.Where(v=>v.IsBridge).OrderBy(v=>v.Name!=Home).ThenBy(v=>v.Name)
            .Select(v=>new BridgeDevice(v.Name,v.Name,OtherPorts(view,v.Name),
                v.Ips.Select(a=>new BridgeAddress(a.Cidr,Managed(view,v,a))).ToArray(),Problem(view,v.Name))).ToArray();
        string? issue=failure??Problem(view,selected);
        var busy=Pool.Any(name=>view.Links.GetValueOrDefault(name)?.Carrier==true);
        var numbers=Pool.Select(TapPool.Number).Order().ToArray();
        var links=numbers.Select(n=>view.Links.GetValueOrDefault(TapPool.Name(n))).ToArray();
        string revision=Local.Hash(JsonSerializer.Serialize(new{selected,devices,issue,busy,numbers,links},Local.Json));
        return new(selected,devices,revision,issue,busy,numbers);
    }

    static (uint Ip,int Prefix) Parse(string cidr,bool validate)
    {
        var parts=cidr.Split('/');
        if(parts.Length!=2 || !IPAddress.TryParse(parts[0],out var ip) || ip.AddressFamily!=AddressFamily.InterNetwork ||
           !int.TryParse(parts[1],out int bits)||bits is <0 or >32||cidr!=ip+"/"+bits)
            throw new OperatorError("Indicare IPv4 e prefisso, per esempio 192.0.2.2/24.");
        uint number=BinaryPrimitives.ReadUInt32BigEndian(ip.GetAddressBytes());
        if(validate){
            Check(bits is >=1 and <=30 && number>>24 is >0 and <224 and not 127,"IPv4 o prefisso non valido.");
            uint hosts=uint.MaxValue>>bits;
            Check((number&hosts)!=0 && (number&hosts)!=hosts,"Non usare un indirizzo di rete o broadcast.");
        }
        return (number,bits);
    }

    static bool Overlap(string a,string b)
    {
        var x=Parse(a,false);var y=Parse(b,false);
        int bits=Math.Min(x.Prefix,y.Prefix);
        return bits==0 || ((x.Ip^y.Ip)&~(uint.MaxValue>>bits))==0;
    }

    static void CheckAddress(View view,string name,string cidr)
    {
        var next=Parse(cidr,true);
        foreach(var link in view.Links.Values)
            foreach(var current in link.Ips){
                var old=Parse(current.Cidr,false);
                Check(old.Ip!=next.Ip,"Indirizzo già assegnato sulla macchina.");
                if(link.Name==view.Shared && current.Cidr.Split('/')[0]==view.Management)
                    Check(!Overlap(cidr,current.Cidr),"La rete di gestione è già disponibile sul bridge.");
                if(Overlap(cidr,current.Cidr))
                    Check(name==link.Name && next.Prefix==old.Prefix,
                        "La sottorete coincide o si sovrappone alla rete di "+link.Name+".");
            }
        using var routes=JsonDocument.Parse(Ip("-j","-4","route","show"));
        foreach(var route in routes.RootElement.EnumerateArray()){
            if(!route.TryGetProperty("dst",out var field) || field.GetString() is not string destination ||
               destination=="default" || destination=="0.0.0.0/0")continue;
            if(route.TryGetProperty("dev",out var dev) && dev.GetString()==name)continue;
            Check(!Overlap(cidr,destination.Contains('/')?destination:destination+"/32"),
                "Sottorete già instradata su un altro collegamento.");
        }
    }

    static void Add(string name,string cidr) =>
        Ip("-4","addr","add",cidr,"brd","+","dev",name,"label",Label(name));
    static void Remove(string name,string cidr) => Ip("-4","addr","del",cidr,"dev",name);
    static void Attach(string tap,string? name)
    {
        if(name==null)Ip("link","set","dev",tap,"nomaster");
        else Ip("link","set","dev",tap,"master",name);
    }

    // Con promote_secondaries=0 Linux elimina anche gli alias quando si
    // rimuove il primario. Conservare le altre voci e non toccare IP di sistema.
    void Withdraw(Link link,string cidr,Stack<Action> undo)
    {
        var item=link.Ips.Single(a=>a.Cidr==cidr);
        var view=Inspect();
        Check(Managed(view,link,item),"Rimuovere soltanto gli indirizzi creati dal Manager.");
        var others=link.Ips.Where(a=>a.Secondary && Overlap(a.Cidr,cidr) && a.Cidr!=cidr).ToArray();
        if(!item.Secondary && others.Length!=0 &&
           Sysctl("all")!="1" && Sysctl(link.Name)!="1")
            Check(others.All(x=>Managed(view,link,x)),"Indirizzi secondari di sistema dipendono da questo IPv4.");
        Remove(link.Name,cidr);
        undo.Push(()=>Add(link.Name,cidr));
        if(item.Secondary || others.Length==0)return;
        var left=Inspect().Links[link.Name].Ips;
        foreach(var a in others.Where(a=>!left.Any(x=>x.Cidr==a.Cidr))){
            try{Add(link.Name,a.Cidr);}
            catch{undo.Push(()=>Add(link.Name,a.Cidr));throw;}
        }
        static string Sysctl(string name)=>File.ReadAllText("/proc/sys/net/ipv4/conf/"+name+"/promote_secondaries").Trim();
    }

    static void Assign(string name,string cidr,Stack<Action> undo)
    {
        CheckAddress(Inspect(),name,cidr);
        Add(name,cidr);
        undo.Push(()=>Remove(name,cidr));
    }

    void ChangeBridge(View view,string dest,Stack<Action> undo)
    {
        bool changing=dest!=config.Bridge || Pool.Any(t=>view.Links.GetValueOrDefault(t)?.Master!=dest);
        if(changing){
            CheckPool(view);
            Check(Pool.All(t=>!view.Links[t].Carrier),"Fermare le AS prima di cambiare bridge.");
            Check(Pool.All(t=>view.Links[t].Master is null or Home || view.Links[t].Master==config.Bridge),
                "Una TAP è stata collegata a un altro bridge fuori dal Manager.");
            if(config.Bridge!=dest && view.Links.TryGetValue(config.Bridge,out var old) && old.IsBridge){
                Check(!view.Protected.Contains(old.Name),"Il vecchio bridge è ora usato per la gestione.");
                foreach(var a in old.Ips.Where(a=>Managed(view,old,a)).OrderByDescending(a=>a.Secondary)){
                    var current=Inspect().Links[old.Name];
                    if(current.Ips.Any(i=>i.Cidr==a.Cidr))Withdraw(current,a.Cidr,undo);
                }
            }
        }
        var link=view.Links[dest];
        foreach(var cidr in Profile(dest)){
            var match=link.Ips.FirstOrDefault(a=>a.Cidr==cidr);
            if(match==null)Assign(dest,cidr,undo);
            else Check(Managed(view,link,match),"Un indirizzo salvato è ora gestito dal sistema.");
        }
        if(!changing)return;
        foreach(string tap in Pool){
            string? before=view.Links[tap].Master;
            if(before==dest)continue;
            Check(Sys(tap,"carrier")=="0","Una TAP risulta in uso.");
            if(before!=null)Attach(tap,null);
            undo.Push(()=>{
                if(Directory.Exists("/sys/class/net/"+tap+"/master"))Attach(tap,null);
                if(before!=null)Attach(tap,before);
            });
            Attach(tap,dest);
        }
    }

    BridgeInfo Apply(BridgeAction action,bool startup=false)
    {
        var view=Inspect();
        var before=Snapshot(view);
        if(action.Mode=="status")return before;
        Check(startup || before.Revision==action.Revision,RevisionChanged);
        string dest=action.DeviceId??"";
        Check(Valid(dest),"Selezionare un bridge valido.");
        if(Problem(view,dest) is string issue)throw new OperatorError(issue);
        if(action.Mode is "createTap" or "removeTap" or "syncTap")
            return ChangeTap(action,view,dest);
        var profiles=new Dictionary<string,string[]>(config.Profiles);
        var undo=new Stack<Action>();
        try{
            if(action.Mode=="bridge"){
                Check(action.Value==null,"Parametri del bridge non validi.");
                ChangeBridge(view,dest,undo);
            }else{
                Check(action.Mode is "addressAdd" or "addressRemove" && dest==config.Bridge &&
                    before.Issue==null,"Selezionare il bridge attivo.");
                string cidr=action.Value??"";
                Parse(cidr,true);
                var addresses=Profile(dest).ToList();
                if(action.Mode=="addressAdd"){
                    Check(addresses.Count<64 && !addresses.Contains(cidr),"Indirizzo già gestito o limite del bridge raggiunto.");
                    Assign(dest,cidr,undo);
                    addresses.Add(cidr);
                }else{
                    Check(addresses.Remove(cidr) && view.Links[dest].Ips.Any(a=>a.Cidr==cidr),
                        "L’indirizzo non appartiene al Manager.");
                    Withdraw(view.Links[dest],cidr,undo);
                }
                profiles[dest]=addresses.ToArray();
            }
            var next=new Config(dest,profiles);
            var current=Inspect();
            Check(Problem(current,dest)==null && Pool.All(n=>current.Links.GetValueOrDefault(n)?.Master==dest) &&
                (profiles.GetValueOrDefault(dest)??[]).All(c=>current.Links[dest].Ips.Any(a=>a.Cidr==c && a.Label==Label(dest))),
                "Impossibile confermare lo stato delle TAP o degli indirizzi.");
            if(!startup)PrivateSettings.Save(FileName,next);
            config=next;
            failure=null;
            return Snapshot(current);
        }
        catch{
            while(undo.TryPop(out var restore)){
                try{restore();}catch{failure="Ripristino incompleto. Verificare bridge e TAP sul server.";}
            }
            throw;
        }
    }

    void Restore()
    {
        try{
            var saved=PrivateSettings.Load<Config>(FileName);
            // Il solo amministratore sceglie la modalità condivisa al boot.
            // Un precedente profilo isolato non deve riportare le TAP su br-abt.
            var shared=Inspect().Shared;
            if(shared!=null)saved=new(shared,saved?.Profiles??new());
            saved??=new(Home,new());
            Check(Valid(saved.Bridge) && saved.Profiles!=null,"Configurazione del bridge illeggibile.");
            config=saved;
            RestoreTaps();
            Apply(new("bridge",saved.Bridge),true);
        }catch(Exception e){
            failure=e is OperatorError?e.Message:"Controllare la configurazione salvata del bridge.";
            Console.Error.WriteLine(failure);
        }
    }

    static async Task Serve(BridgeService service,Socket socket,CancellationToken cancel)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        using var io=new NetworkStream(socket);
        var command=await BridgeControl.Read<BridgeAction>(io,2048,limit.Token);
        BridgeReply result;
        try{result=new(service.Apply(command),null);}
        catch(Exception e){
            result=new(null,e is OperatorError?e.Message:"Operazione non riuscita. Controllare il servizio abt-bridge.");
        }
        // Il canale systemd di una nuova TAP può richiedere più del timeout
        // di lettura. Una richiesta già accettata ha una risposta autonoma.
        using var reply=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        reply.CancelAfter(TimeSpan.FromSeconds(2));
        await BridgeControl.Write(io,result,reply.Token);
    }

    internal static async Task RunAsync(CancellationToken cancel)
    {
        if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
        var service=new BridgeService();
        service.Restore();
        File.Delete(BridgeControl.SocketPath);
        using var listener=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(BridgeControl.SocketPath));
        File.SetUnixFileMode(BridgeControl.SocketPath,UnixFileMode.UserRead|UnixFileMode.UserWrite|
            UnixFileMode.GroupRead|UnixFileMode.GroupWrite);
        listener.Listen(8);
        while(!cancel.IsCancellationRequested){
            using var client=await listener.AcceptAsync(cancel);
            try{await Serve(service,client,cancel);}
            catch(Exception e) when(e is IOException or SocketException or JsonException or OperationCanceledException or InvalidDataException){ }
        }
    }
}
