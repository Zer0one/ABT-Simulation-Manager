using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AbtSim;

// Read viene chiamato sotto il lock di Engine. Letture del sistema operativo,
// verifica della TAP e attese UDP si svolgono soltanto nel task della AS.
internal sealed class BacnetMonitor : IDisposable
{
    internal sealed record Indicator(string State,string Detail,string? CurrentIp=null,string? SerialNumber=null);
    internal sealed record Target(string Owner,string Tap,string Bridge,string Mac,int? Instance,int? Port);
    internal sealed record Sample(long At,Indicator Lamp,bool SerialTried=false);
    sealed class Watch(Target target,long boot)
    {
        internal readonly Target Target=target;
        internal readonly long Boot=boot;
        internal readonly CancellationTokenSource Stop=new();
        internal Task<Sample>? Pending;
        internal Sample? Last;
        internal long Next;
        internal BacnetWatch.SerialCheck Serial;
        internal bool Answered;
    }
    readonly Dictionary<string,Watch> watches=new();
    // Il seriale letto appartiene alla sessione QEMU. Una pausa o un cambio
    // della rete interrompono le sonde, ma il disco rimane lo stesso.
    readonly Dictionary<string,(string Token,string Number)> serials=new();
    const int Period=5000, Lifetime=12000, Startup=300000;
    readonly Func<long> clock;
    readonly Func<Target,BacnetWatch.SerialCheck,CancellationToken,Task<Sample>> query;

    internal BacnetMonitor(Func<long>? clock=null,Func<Target,BacnetWatch.SerialCheck,CancellationToken,Task<Sample>>? probe=null)
    {
        this.clock=clock??(()=>Environment.TickCount64);
        query=probe??Probe;
    }

    internal void Forget(string id)
    {
        serials.Remove(id);
        Suspend(id);
    }

    internal void Suspend(string id)
    {
        if(!watches.Remove(id,out var watch))return;
        watch.Stop.Cancel();
        watch.Stop.Dispose();
    }

    public void Dispose()
    {
        foreach(var id in watches.Keys.ToArray())Suspend(id);
        serials.Clear();
    }

    internal Indicator Read(string id,string state,string? token,string? tap,string bridge,Station station)
    {
        string? number=null;
        if(serials.TryGetValue(id,out var previous)){
            if(previous.Token==token && state!="stopped")number=previous.Number;
            else serials.Remove(id);
        }
        if(state!="running" || string.IsNullOrEmpty(token) || tap==null || !BacnetObserver.ValidTap(tap)){
            Suspend(id);
            return state switch{
                "stopped"=>new("off","VM ferma. Verifica BACnet sospesa."),
                "paused"=>new("paused","VM in pausa. Verifica BACnet sospesa.",SerialNumber:number),
                _=>new("unavailable","Stato della VM o della TAP non confermato.",SerialNumber:number)
            };
        }
        var target=new Target(BacnetObserver.Owner(id,token),tap,bridge,SimulationProject.VmMac(id),station.Instance,station.UdpPort);
        long now=clock();
        if(!watches.TryGetValue(id,out var item)||item.Target!=target){
            Suspend(id);
            watches[id]=item=new Watch(target,now);
        }
        if(item.Pending is {IsCompleted:true} done){
            item.Pending=null;
            item.Last=done.IsCompletedSuccessfully?done.Result:null;
            if(item.Last?.Lamp.State is "online" or "unassigned" or "busy")item.Answered=true;
            if(item.Last?.Lamp.State is "online" or "unassigned"){
                if(item.Last.Lamp.SerialNumber is {Length:>0} value){
                    number=value;
                    serials[id]=(token,value);
                }
                if(item.Last.SerialTried)
                    item.Serial=BacnetWatch.SerialCheck.After(item.Last.Lamp.State,item.Last.Lamp.SerialNumber,now);
            }
        }
        if(item.Pending==null&&now>=item.Next){
            item.Next=now+Period;
            var cancel=item.Stop.Token;
            var serial=item.Serial.At(now);
            item.Pending=Task.Run(()=>query(target,serial,cancel),cancel);
        }
        var last=item.Last;
        if(last==null||now-last.At>Lifetime)return new("starting","Verifica della risposta BACnet in corso.",SerialNumber:number);
        var lamp=last.Lamp with{SerialNumber=number};
        if(!item.Answered && now-item.Boot<Startup && lamp.State is "offline" or "waiting")
            return lamp with{State="starting",Detail=lamp.State=="waiting"?lamp.Detail:
                $"Avvio della AS. In attesa della risposta BACnet da {lamp.CurrentIp}."};
        return lamp.State=="waiting"?lamp with{State="unavailable"}:lamp;
    }

    // Verificare anche la generazione della sessione: una TAP può essere
    // riassegnata a una VM che riutilizza lo stesso indirizzo.
    static bool Matches(Target target,BacnetObserver.Observation sample,int index,long now) =>
        index>0 && sample.Owner==target.Owner && sample.Index==index &&
        string.Equals(sample.Mac,target.Mac,StringComparison.OrdinalIgnoreCase) && now-sample.At is >=0 and <=Lifetime;

    internal static bool WaitingDhcp(Target target,BacnetObserver.Observation? sample,int index,long now) =>
        sample is {Dhcp:true,Ip:null} && Matches(target,sample,index,now);

    internal static IPAddress? Observed(Target target,BacnetObserver.Observation? sample,int index,long now)
    {
        if(sample==null || sample.Dhcp || !Matches(target,sample,index,now) ||
            !IPAddress.TryParse(sample.Ip,out var ip) || ip.AddressFamily!=AddressFamily.InterNetwork ||
            ip.ToString()!=sample.Ip || ip.GetAddressBytes()[0] is 0 or 127 or >=224)return null;
        return ip;
    }

    static bool Member(Target target,int index)
    {
        string tap="/sys/class/net/"+target.Tap+"/";
        string bridge="/sys/class/net/"+target.Bridge+"/";
        return target.Bridge is {Length:>0 and <=15} and not "." and not ".." &&
            target.Bridge.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.') &&
            Directory.Exists(bridge+"bridge") && Directory.Exists(bridge+"brif/"+target.Tap) &&
            File.ReadAllText(tap+"master/ifindex")==File.ReadAllText(bridge+"ifindex") &&
            File.ReadAllText(tap+"carrier").Trim()=="1" && BacnetObserver.TapIndex(target.Tap)==index;
    }

    static bool LinkLocal(IPAddress ip)=>ip.GetAddressBytes() is [169,254,_,_];

    static IPAddress? Primary(string? text)
    {
        return IPAddress.TryParse(text,out var ip) && ip.AddressFamily==AddressFamily.InterNetwork &&
            ip.ToString()==text && ip.GetAddressBytes()[0] is >0 and <224 and not 127 && !LinkLocal(ip)
            ? ip : null;
    }

    // Una voce ARP può sopravvivere al riavvio dell'osservatore. Usarla solo come
    // candidato univoco sullo stesso bridge e per lo stesso MAC, mai come esito.
    internal static IPAddress? Neighbor(Target target,IEnumerable<string> rows)
    {
        IPAddress? found=null;
        foreach(var line in rows){
            var f=line.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(f.Length!=6||f[5]!=target.Bridge||!f[3].Equals(target.Mac,StringComparison.OrdinalIgnoreCase)||
                !f[2].StartsWith("0x",StringComparison.Ordinal)||
                !int.TryParse(f[2].AsSpan(2),System.Globalization.NumberStyles.HexNumber,null,out var flags)||
                (flags&2)==0||Primary(f[0]) is not {} ip)continue;
            if(found!=null&&!ip.Equals(found))return null;
            found=ip;
        }
        return found;
    }

    internal static IPAddress? Candidate(Target target,BacnetObserver.Observation? sample,int index,long now,
        IEnumerable<string> rows)
    {
        if(index<=0 || sample!=null && (!Matches(target,sample,index,now) || sample.Dhcp))return null;
        // Dopo Assign o un rinnovo prevale subito il nuovo indirizzo osservato.
        if(Observed(target,sample,index,now) is {} live && !LinkLocal(live))return null;
        return Primary(sample?.PrimaryHint)??Neighbor(target,rows);
    }

    static IPAddress? Source(string bridge,IPAddress destination)
    {
        var nics=NetworkInterface.GetAllNetworkInterfaces();
        var nic=nics.SingleOrDefault(n=>n.Name==bridge && n.OperationalStatus==OperationalStatus.Up);
        if(nic==null || nics.Any(n=>n.GetIPProperties().UnicastAddresses.Any(u=>u.Address.Equals(destination))))return null;
        var addresses=nic.GetIPProperties().UnicastAddresses;
        string management=File.ReadAllText("/run/abt-address/ip").Trim();
        const string shared="/run/abt-address/shared-bridge";
        if(addresses.Any(a=>a.Address.ToString()==management) &&
            !(File.Exists(shared)&&File.ReadAllText(shared).Trim()==bridge))return null;
        return addresses.Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork &&
            BacnetWatch.SameLink(a.Address,destination,a.PrefixLength) &&
            BacnetWatch.SameLink(destination,a.Address,a.PrefixLength))
            .OrderByDescending(a=>a.PrefixLength).Select(a=>a.Address).FirstOrDefault();
    }

    // Il MAC deve essere stato appreso dal bridge sulla porta della VM.
    // brforward espone record __fdb_entry di 16 byte, port_no + port_hi.
    internal static bool MatchesPort(ReadOnlySpan<byte> table,ReadOnlySpan<byte> mac,int port)
    {
        if(mac.Length!=6||port<=0||table.Length%16!=0)return false;
        bool seen=false;
        for(int i=0;i<table.Length;i+=16){
            var row=table.Slice(i,16);
            if(!row[..6].SequenceEqual(mac))continue;
            if(row[7]!=0||(row[6]|row[12]<<8)!=port)return false;
            seen=true;
        }
        return seen;
    }

    static bool SameGuest(Target target,int index,IPAddress ip,bool requireNeighbor)
    {
        if(!Member(target,index))return false;
        var mac=Convert.FromHexString(target.Mac.Replace(":",""));
        var port=Convert.ToInt32(File.ReadAllText($"/sys/class/net/{target.Tap}/brport/port_no").Trim(),16);
        var table=File.ReadAllBytes($"/sys/class/net/{target.Bridge}/brforward");
        if(!MatchesPort(table,mac,port))return false;
        foreach(string row in File.ReadLines("/proc/net/arp")){
            var fields=row.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(fields.Length!=6||fields[0]!=ip.ToString()||fields[5]!=target.Bridge)continue;
            if((Convert.ToInt32(fields[2],16)&2)==0)return !requireNeighbor;
            return string.Equals(fields[3],target.Mac,StringComparison.OrdinalIgnoreCase);
        }
        return !requireNeighbor;
    }

    [DllImport("libc",SetLastError=true)]
    static extern int setsockopt(SafeSocketHandle fd,int level,int option,byte[] value,int length);

    static Socket Open(string bridge,IPAddress source,IPAddress destination,int port)
    {
        const int SOL_SOCKET=1, SO_BINDTODEVICE=25;
        var socket=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
        try{
            var name=Encoding.ASCII.GetBytes(bridge+"\0");
            if(setsockopt(socket.SafeHandle,SOL_SOCKET,SO_BINDTODEVICE,name,name.Length)!=0)
                throw new IOException("Vincolo al bridge non disponibile.");
            socket.SetSocketOption(SocketOptionLevel.Socket,SocketOptionName.DontRoute,true);
            socket.Ttl=1;
            socket.Bind(new IPEndPoint(source,0));
            socket.Connect(new IPEndPoint(destination,port));
            return socket;
        }catch{socket.Dispose();throw;}
    }

    static async Task<byte[]> Exchange(Socket socket,byte[] request,int timeout,CancellationToken cancel)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);
        limit.Token.ThrowIfCancellationRequested();
        await socket.SendAsync(request,SocketFlags.None,limit.Token);
        byte[] response=new byte[512];
        int n=await socket.ReceiveAsync(response,SocketFlags.None,limit.Token);
        return response[..n];
    }

    static async Task<Sample> Probe(Target target,BacnetWatch.SerialCheck serial,CancellationToken cancel)
    {
        Sample Result(string state,string detail)=>new(Environment.TickCount64,new(state,detail));
        try{
            cancel.ThrowIfCancellationRequested();
            int index=BacnetObserver.TapIndex(target.Tap);
            if(index<=0||!Member(target,index))return Result("unavailable","TAP non attiva sul bridge selezionato.");
            var observation=PrivateSettings.Load<BacnetObserver.Observation>(BacnetObserver.PathFor(target.Tap));
            long now=Environment.TickCount64;
            if(WaitingDhcp(target,observation,index,now))
                return Result("waiting","Richiesta DHCP osservata. In attesa di un IPv4 della AS.");
            var ip=Observed(target,observation,index,now);
            if(target.Instance is not (>=0 and <BacnetWatch.Wildcard)||target.Port is not (>0 and <=65535))
                return Result("unavailable","Istanza o porta BACnet di progetto assente.");
            var candidate=Candidate(target,observation,index,now,File.ReadLines("/proc/net/arp"));
            if(candidate!=null){
                var test=await Query(target,index,candidate,serial,cancel);
                if(test.Lamp.State is "online" or "unassigned" or "busy")return test;
                // Un tentativo fallito non deve ripubblicare l'IP scaduto.
                if(ip==null)return test with{Lamp=test.Lamp with{CurrentIp=null}};
            }
            if(ip==null)return Result("waiting",$"In attesa di un IPv4 dal MAC della AS su {target.Tap}.");
            return await Query(target,index,ip,serial,cancel);
        }catch(Exception){
            return Result("unavailable",$"Verifica BACnet non disponibile su {target.Bridge} e {target.Tap}.");
        }
    }

    static async Task<Sample> Query(Target target,int index,IPAddress ip,BacnetWatch.SerialCheck serial,CancellationToken cancel)
    {
        string actual=ip.ToString();
        Sample Result(string state,string detail,string? number=null,bool attempted=false)=>
            new(Environment.TickCount64,new(state,detail,actual,number),attempted);
        try{
            cancel.ThrowIfCancellationRequested();
            var source=Source(target.Bridge,ip);
            if(source==null)return Result("unavailable",$"Verifica l’IPv4 del bridge {target.Bridge} per raggiungere {actual}.");
            if(!SameGuest(target,index,ip,false))return Result("unavailable","MAC non confermato sulla TAP della AS.");
            using var socket=Open(target.Bridge,source,ip,target.Port!.Value);
            byte invoke=(byte)RandomNumberGenerator.GetInt32(256);
            var peer=new BacnetWatch.Target(target.Owner,target.Bridge,actual,target.Instance!.Value,target.Port.Value,
                target.Mac,Tap:true,Observed:true);
            var request=BacnetWatch.Request(peer.RequestInstance,invoke);
            var response=await Exchange(socket,request,1800,cancel);
            if(!SameGuest(target,index,ip,true))return Result("unavailable","Risposta non attribuibile alla AS sulla TAP.");
            var lamp=BacnetWatch.ClassifyReply(response,request,peer,target.Bridge);
            if(serial.InstanceFor(peer,lamp.State) is not int instance)return Result(lamp.State,lamp.Detail);
            string? number=null;
            try{
                var value=await BacnetWatch.ReadSerial(socket,instance,unchecked((byte)(invoke+1)),cancel);
                if(value!=null && SameGuest(target,index,ip,true))number=value;
            }catch(Exception e) when(e is IOException or SocketException or OperationCanceledException or UnauthorizedAccessException){}
            return Result(lamp.State,lamp.Detail,number,true);
        }catch(Exception e) when(e is OperationCanceledException ||
            e is SocketException { SocketErrorCode:SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.HostUnreachable }){
            return Result("offline",$"Nessuna risposta BACnet valida da {actual}, istanza {target.Instance}.");
        }catch(Exception){
            return Result("unavailable",$"Verifica BACnet non disponibile su {target.Bridge} e {target.Tap}.");
        }
    }
}
