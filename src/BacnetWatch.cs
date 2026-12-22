using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;

namespace AbtSim;

// Linux condivide codifica e verifica delle risposte. Il vincolo alla scheda
// e l'identificazione della AS dipendono dal sistema operativo.
#if ABT_LINUX
internal static class BacnetWatch
#else
// Tutte le modifiche alla cache avvengono sotto il lock del Manager. Le letture UDP
// sono indipendenti e restituiscono solo un esito, senza trattenere il lock.
internal sealed class BacnetWatch : IDisposable
#endif
{
    internal const int Wildcard=4194303;
    internal sealed record Lamp(string State, string Detail);
    internal sealed record Target(string Session,string Device,string Ip,int Instance,int Port,
        string? GuestMac=null,bool Tap=false,bool Observed=false)
    {
        // Anche la richiesta wildcard è unicast e usa un indirizzo attribuito
        // al MAC della VM. L'istanza attesa resta sempre quella di progetto.
        internal int RequestInstance=>Observed && !string.IsNullOrEmpty(GuestMac) ? Wildcard : Instance;
    }

    // Il risultato vale solo per l'identità appena confermata. Dopo Assign o
    // Clear Device si rilegge subito, anche se IP e sessione non sono cambiati.
    internal readonly record struct SerialCheck(string? SkipState,long RetryAt)
    {
        internal static SerialCheck After(string state,string? number,long now) =>
            new(state,string.IsNullOrEmpty(number)?now+60000:long.MaxValue);
        internal SerialCheck At(long now)=>now>=RetryAt?default:this;
        internal int? InstanceFor(Target target,string state) => state==SkipState ? null : state switch {
            "unassigned" when target.RequestInstance==Wildcard => Wildcard,
            "online" => target.Instance,
            _ => null
        };
    }
#if !ABT_LINUX
    internal sealed record Sample(long At, Lamp Outcome,string? SerialNumber=null,bool SerialTried=false,string? Address=null)
    {
        internal bool Responded => Outcome.State is "online" or "unassigned" or "busy";
    }
    sealed class Watch(Target target, long boot)
    {
        internal readonly Target Target = target;
        internal readonly long Boot = boot;
        internal readonly CancellationTokenSource Stop = new();
        internal Task<Sample>? Pending;
        internal Sample? Last;
        internal string? Observed, Confirmed;
        internal long Next;
        internal SerialCheck Serial;
        internal bool Answered;
    }

    readonly Dictionary<string,Watch> watches = new();
    const int PeriodMs = 5000, LifetimeMs = 12000;
    const int StartupSeconds = 300;
    static readonly Lamp Off = new("off","VM ferma. Verifica BACnet sospesa.");
    static readonly Lamp Paused = new("paused","VM in pausa. Verifica BACnet sospesa.");
    static Lamp Unknown(string detail) => new("unavailable", detail);
    readonly Func<long> clock;
    readonly Func<Target,SerialCheck,CancellationToken,Task<Sample>> query;
    readonly Func<string,string,string?> neighbor;

    internal BacnetWatch(Func<long>? clock=null,Func<Target,SerialCheck,CancellationToken,Task<Sample>>? query=null,
        Func<string,string,string?>? neighbor=null)
    {
        this.clock=clock??(()=>Environment.TickCount64);
        this.query=query??Probe;
        this.neighbor=neighbor??TapAddress.PrimaryHint;
    }

    internal void Forget(string id)
    {
        if (!watches.Remove(id, out var item)) return;
        item.Stop.Cancel();
        item.Stop.Dispose();
    }

    internal void Reconcile(Dictionary<string,string> current)
    {
        foreach (var id in watches.Keys.ToArray())
            if (current.GetValueOrDefault(id) != "running") Forget(id);
    }

    public void Dispose()
    {
        foreach (var id in watches.Keys.ToArray()) Forget(id);
    }

    internal Lamp Read(string id, string state, Session? vm, TapRow? tap, Station station,string? observedIp,out string? currentIp)
    {
        currentIp=null;
        if (state != "running" || vm == null) {
            Forget(id);
            return state switch {
                "stopped" => Off, "paused" => Paused,
                _ => Unknown("Stato della VM non confermato.")
            };
        }
        if (vm.Npcap && vm.LinkIssue != null) {
            Forget(id);
            return Unknown(vm.LinkIssue);
        }
        if (!Guid.TryParse(vm.DeviceId,out _) || !vm.Npcap && (tap?.Status != "used" || tap.Number != vm.Tap)) {
            Forget(id);
            return Unknown("TAP della VM non disponibile per la verifica BACnet.");
        }
        currentIp=observedIp;
        if (station.Instance is not (>=0 and <Wildcard) ||
            station.UdpPort is not (>0 and <=65535)) {
            Forget(id);
            return Unknown("Istanza o porta BACnet assenti.");
        }
        // La sessione conserva soltanto una destinazione da riprovare. Un
        // nuovo IP primario osservato dopo Assign ha sempre la precedenza.
        var target = new Target(vm.Token, vm.DeviceId,station.Ip??"",station.Instance.Value,station.UdpPort.Value,
            Firmware.Mac(id),Tap:!vm.Npcap);
        long boot=vm.BootUtc>0?vm.BootUtc:vm.Started;
        var item=watches.GetValueOrDefault(id);
        if(item!=null && (item.Target!=target || item.Boot!=boot)){
            Forget(id);
            item=null;
        }
        if(item==null || item.Observed!=observedIp && Primary(observedIp) && item.Last?.Address!=observedIp){
            Forget(id);
            item = new Watch(target,boot){Answered=item?.Answered==true};
            watches.Add(id,item);
        }
        item.Observed=observedIp;
        long now = clock();
        var done=item.Pending is {IsCompleted:true} task ? task : null;
        if (done!=null) {
            item.Pending = null;
            item.Last = done.IsCompletedSuccessfully ? done.Result : null;
        }
        // Una risposta tardiva non può aggiornare il seriale dopo un cambio IP.
        if(item.Last is {Address:{ } addr} && (Primary(observedIp) ? addr!=observedIp :
            !Primary(addr) && addr!=(observedIp??target.Ip))){
            item.Last=null;
            item.Next=0;
        }
        if(done!=null){
            if (item.Last is {Responded:true}) item.Answered=true;
            if (item.Last is {Outcome.State:"online" or "unassigned"} answer){
                if(Primary(answer.Address))item.Confirmed=answer.Address;
                if(answer.SerialNumber is {Length:>0} value)vm.SerialNumber=value;
                if(answer.SerialTried)
                    item.Serial=SerialCheck.After(answer.Outcome.State,answer.SerialNumber,now);
            }
        }
        if (item.Pending == null && now >= item.Next) {
            item.Next = now + PeriodMs;
            var cancel = item.Stop.Token;
            var readSerial=item.Serial.At(now);
            var confirmed=item.Confirmed;
            var hint=vm.Npcap?vm.PrimaryHint:null;
            item.Pending = Task.Run(() => Poll(target,observedIp,confirmed,hint,readSerial,cancel),cancel);
        }
        var last = item.Last;
        if (last == null || now - last.At > LifetimeMs)
            return new("starting","Verifica della risposta BACnet in corso.");
        if (last.Responded)currentIp=last.Address;
        if (last.Outcome.State != "offline") return last.Outcome;
        if (!item.Answered && DateTime.UtcNow.Ticks - item.Boot < TimeSpan.FromSeconds(StartupSeconds).Ticks)
            return new("starting","Avvio della AS. In attesa della risposta BACnet da " + last.Address + ".");
        return last.Outcome;
    }

    static bool Primary(string? value) => IPAddress.TryParse(value,out var ip) && ip.ToString()==value &&
        ip.AddressFamily==AddressFamily.InterNetwork && ip.GetAddressBytes()[0] is >0 and <224 and not 127 &&
        !value.StartsWith("169.254.",StringComparison.Ordinal);

    async Task<Sample> Poll(Target project,string? observed,string? confirmed,string? hint,SerialCheck serial,CancellationToken cancel)
    {
        async Task<Sample> Check(string ip,bool attributed=true)
        {
            cancel.ThrowIfCancellationRequested();
            var sample=await query(project with{Ip=ip,Observed=attributed},serial,cancel);
            return sample with{Address=ip};
        }
        if(Primary(observed))return await Check(observed!);

        // L'Auto-IP può restare attivo mentre BACnet ascolta solo su DHCP.
        // Ricontrollare il MAC e la risposta anche per gli IP già verificati.
        var tried=new HashSet<string>();
        Sample? failed=null;
        foreach(var ip in Candidates()){
            if(!Primary(ip)||!tried.Add(ip!))continue;
            failed=await Check(ip!);
            if(failed.Responded)return failed;
        }
        if(observed!=null)return await Check(observed);
        if(project.Ip.Length>0&&tried.Add(project.Ip))return await Check(project.Ip,false);
        return failed??new(clock(),Unknown("In attesa di un IPv4 della AS."));

        IEnumerable<string?> Candidates(){
            yield return confirmed;
            yield return hint;
            yield return neighbor(project.Device,project.GuestMac!);
        }
    }

#endif
    // Nessun percorso predefinito e nessun broadcast. Solo un host IPv4 dello
    // stesso segmento della TAP assegnata. Scartare rete, broadcast e IP locali.
    internal static bool SameLink(IPAddress local, IPAddress destination, int prefix)
    {
        if (prefix is <1 or >30 || local.AddressFamily != AddressFamily.InterNetwork ||
            destination.AddressFamily != AddressFamily.InterNetwork || local.Equals(destination)) return false;
        uint a = BinaryPrimitives.ReadUInt32BigEndian(local.GetAddressBytes());
        uint b = BinaryPrimitives.ReadUInt32BigEndian(destination.GetAddressBytes());
        uint hosts = uint.MaxValue >> prefix;
        return (b>>24) is >0 and <224 and not 127 && ((a^b)&~hosts)==0 &&
            (b&hosts)!=0 && (b&hosts)!=hosts;
    }

    internal static byte[] Request(int instance, byte invoke)
    {
        // ReadProperty, oggetto Device e proprietà Object_Identifier (75).
        byte[] frame = [0x81,0x0a,0,17,1,4,0,5,invoke,12,12,0,0,0,0,25,75];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(11), (8u<<22)|(uint)instance);
        return frame;
    }

    internal static byte[] SerialRequest(int instance, byte invoke)
    {
        // ReadProperty su Device, Serial_Number (372), due ottetti per la proprietà.
        byte[] frame = [0x81,0x0a,0,18,1,4,0,5,invoke,12,12,0,0,0,0,0x1a,1,0x74];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(11),(8u<<22)|(uint)instance);
        return frame;
    }

    internal static string? ParseSerial(ReadOnlySpan<byte> reply,ReadOnlySpan<byte> request)
    {
        // ComplexACK diretto per la stessa transazione, oggetto e proprietà.
        if(request.Length!=18||request[9]!=12||request[15..] is not [0x1a,1,0x74]||
            reply.Length<22||reply[..2] is not [0x81,0x0a]||
            BinaryPrimitives.ReadUInt16BigEndian(reply[2..])!=reply.Length||
            reply[4..7] is not [1,0,0x30]||!reply[7..17].SequenceEqual(request[8..])||
            reply[17]!=0x3e||reply[^1]!=0x3f)return null;
        // CharacterString, compreso l'ottetto che identifica la codifica.
        int offset=19, length=reply[18]-0x70;
        if(length==5)length=reply[offset++];
        else if(length is <1 or >4)return null;
        if(length is <2 or >253||offset+length!=reply.Length-1)return null;
        var data=reply.Slice(offset+1,length-1);
        try{
            var value=reply[offset] switch{
                0=>new UTF8Encoding(false,true).GetString(data),
                4=>new UnicodeEncoding(true,false,true).GetString(data),
                5=>Encoding.Latin1.GetString(data),
                _=>null
            };
            return value is {Length:>0 and <=64}&&!value.Any(char.IsControl)&&!string.IsNullOrWhiteSpace(value)
                ?value.Trim():null;
        }catch(DecoderFallbackException){return null;}
    }

    static int? DeviceInstance(ReadOnlySpan<byte> reply,byte invoke)
    {
        // ComplexACK diretto. Anche con la wildcard il riferimento Device e
        // il valore Object_Identifier devono identificare lo stesso oggetto.
        if(reply.Length!=23 || reply[..7] is not [0x81,0x0a,0,23,1,0,0x30] ||
            reply[7]!=invoke || reply[8..10] is not [12,12] || reply[14..18] is not [25,75,62,196] ||
            reply[22]!=63 || !reply[10..14].SequenceEqual(reply[18..22]))return null;
        uint oid=BinaryPrimitives.ReadUInt32BigEndian(reply[10..14]);
        return oid>>22==8?(int)(oid&Wildcard):null;
    }

#if !ABT_LINUX
    // MIB_IPNET_ROW2 x64. Leggere solo il vicino appena interrogato sulla
    // scheda scelta evita di attribuire la risposta di una AS fisica alla VM.
    [DllImport("iphlpapi.dll")] static extern uint GetIpNetEntry2([In,Out] byte[] row);
    internal static bool MatchesGuest(int index, IPAddress ip, string mac,bool allowMissing=false)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork || index <= 0) return false;
        var row = new byte[88];
        BinaryPrimitives.WriteUInt16LittleEndian(row,(ushort)AddressFamily.InterNetwork);
        ip.GetAddressBytes().CopyTo(row,4);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(28),index);
        var result=GetIpNetEntry2(row);
        if(result!=0)return allowMissing&&result==1168; // ERROR_NOT_FOUND, su questa interfaccia
        uint length=BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(72));
        if(length==0)return allowMissing;
        return length==6 && (row[80]&2)==0 &&
            row.AsSpan(40,6).SequenceEqual(Convert.FromHexString(mac.Replace(":","")));
    }

#endif
    static Lamp Silent(Target target) =>
        new("offline",$"Nessuna risposta BACnet valida da {target.Ip}, istanza {target.Instance}.");

    internal static Lamp ClassifyReply(ReadOnlySpan<byte> reply, ReadOnlySpan<byte> request,
        Target target, string nicName)
    {
        if(target.Instance is <0 or >=Wildcard || request.Length!=17 ||
            !request.SequenceEqual(Request(target.RequestInstance,request[8])))return Silent(target);
        if(DeviceInstance(reply,request[8]) is int instance){
            if(instance==Wildcard && target.RequestInstance==Wildcard)
                return new("unassigned",$"La AS su {target.Ip} ha risposto con istanza {Wildcard}. Eseguire Assign in ABT Site.");
            if(instance==target.Instance)
                return new("online",$"Risposta BACnet confermata da {target.Ip}, istanza {target.Instance}, su {nicName}.");
            return new("offline",$"La AS su {target.Ip} ha risposto con istanza {instance}. Istanza attesa {target.Instance}.");
        }

        // Error-PDU diretto per la stessa ReadProperty. Device (0), Device Busy (3).
        // L'errore non riporta l'Object_Identifier e non conferma l'istanza.
        if (reply is [0x81,0x0a,0,13,1,0,0x50,var invoke,12,0x91,0,0x91,3] && invoke==request[8])
            return new("busy",$"La AS su {target.Ip} ha risposto Device Busy. Il controllo BACnet verrà ripetuto.");
        return Silent(target);
    }

    // Sullo stesso socket unicast usato per Object_Identifier. Un duplicato
    // della prima risposta non deve consumare il tentativo per Serial_Number.
    internal static async Task<string?> ReadSerial(Socket socket,int instance,byte invoke,CancellationToken cancel)
    {
        try{
            var query=SerialRequest(instance,invoke);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(900);
            timeout.Token.ThrowIfCancellationRequested();
            await socket.SendAsync(query,SocketFlags.None,timeout.Token);
            var buffer=new byte[512];
            while(true){
                timeout.Token.ThrowIfCancellationRequested();
                int length=await socket.ReceiveAsync(buffer,SocketFlags.None,timeout.Token);
                if(length<8||buffer[7]!=invoke)continue;
                return ParseSerial(buffer.AsSpan(0,length),query);
            }
        }catch(Exception e) when(e is OperationCanceledException or SocketException or ObjectDisposedException){
            return null;
        }
    }

#if !ABT_LINUX
    static async Task<Sample> Probe(Target target, SerialCheck readSerial,CancellationToken cancel)
    {
        static Sample Result(Lamp lamp) => new(Environment.TickCount64,lamp);
        static Sample Unavailable(string detail) => Result(Unknown(detail));
        try {
            cancel.ThrowIfCancellationRequested();
            var tap = target.Tap ? TapDevices.Scan().SingleOrDefault(d => d.Guid==target.Device) : null;
            if (target.Tap && (tap == null || tap.Reason != TapDevices.InUse))
                return Unavailable("TAP non attiva o isolamento non confermato.");
            var all = NetworkInterface.GetAllNetworkInterfaces();
            var nic = all.SingleOrDefault(n => Guid.TryParse(n.Id,out var id) && id==Guid.Parse(target.Device));
            if (nic == null || nic.OperationalStatus != OperationalStatus.Up || tap != null && nic.Name != tap.Name)
                return Unavailable("Collegamento di rete non attivo.");
            var ip = IPAddress.Parse(target.Ip);
            if (all.Any(n => n.GetIPProperties().UnicastAddresses.Any(u => u.Address.Equals(ip))))
                return Unavailable("L’IP della AS è assegnato anche a Windows.");
            var properties = nic.GetIPProperties();
            var source = properties.UnicastAddresses.FirstOrDefault(u =>
                u.Address.AddressFamily==AddressFamily.InterNetwork &&
                u.DuplicateAddressDetectionState==DuplicateAddressDetectionState.Preferred &&
                SameLink(u.Address,ip,u.PrefixLength));
            if (source == null)
                return Unavailable($"{nic.Name} non ha un indirizzo IPv4 nella sottorete di {ip}.");

            // Bloccare sia l'interfaccia di uscita sia l'indirizzo sorgente:
            // Ethernet può avere la stessa sottorete e una metrica identica.
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            int index = properties.GetIPv4Properties().Index;
            if (index <= 0) return Unavailable("Indice di rete non disponibile.");
            // Una vecchia concessione DHCP può essere già passata a un altro MAC.
            if(target.GuestMac!=null&&!MatchesGuest(index,ip,target.GuestMac,allowMissing:true))
                return Unavailable("L’indirizzo non corrisponde al MAC della AS su "+nic.Name+".");
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31 /* IP_UNICAST_IF */, IPAddress.HostToNetworkOrder(index));
            socket.Bind(new IPEndPoint(source.Address,0));
            socket.Connect(new IPEndPoint(ip,target.Port));
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(1800);
            var request = Request(target.RequestInstance,(byte)RandomNumberGenerator.GetInt32(256));
            cancel.ThrowIfCancellationRequested();
            await socket.SendAsync(request,SocketFlags.None,budget.Token);
            var reply = new byte[512];
            int count = await socket.ReceiveAsync(reply,SocketFlags.None,budget.Token);
            if (target.GuestMac != null && !MatchesGuest(index, ip, target.GuestMac))
                return Unavailable("La risposta non è attribuibile al MAC della AS simulata su "+nic.Name+".");
            var lamp=ClassifyReply(reply.AsSpan(0,count),request,target,nic.Name);
            if(readSerial.InstanceFor(target,lamp.State) is not int instance)return Result(lamp);
            // La lettura opzionale non decide mai il colore della spia.
            var serial=await ReadSerial(socket,instance,unchecked((byte)(request[8]+1)),cancel);
            if(serial!=null && target.GuestMac!=null && !MatchesGuest(index,ip,target.GuestMac))serial=null;
            return new(Environment.TickCount64,lamp,serial,SerialTried:true);
        }
        catch (OperationCanceledException) { return Result(Silent(target)); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or
                SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.HostUnreachable) { return Result(Silent(target)); }
        catch (Exception) { return Unavailable("Verifica BACnet non disponibile sull’interfaccia assegnata."); }
    }
#endif
}
