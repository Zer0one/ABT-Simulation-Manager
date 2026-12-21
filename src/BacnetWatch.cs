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
#if !ABT_LINUX
    sealed record Sample(long At, Lamp Outcome,string? SerialNumber=null,bool SerialTried=false);
    sealed class Watch(Target target, long boot)
    {
        internal readonly Target Target = target;
        internal readonly long Boot = boot;
        internal readonly CancellationTokenSource Stop = new();
        internal Task<Sample>? Pending;
        internal Sample? Last;
        internal long Next, NextSerial;
        internal bool Answered;
    }

    readonly Dictionary<string,Watch> watches = new();
    const int PeriodMs = 5000, LifetimeMs = 12000;
    const int StartupSeconds = 300;
    static readonly Lamp Off = new("off","VM ferma. Verifica BACnet sospesa.");
    static readonly Lamp Paused = new("paused","VM in pausa. Verifica BACnet sospesa.");
    static Lamp Unknown(string detail) => new("unavailable", detail);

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

    internal Lamp Read(string id, string state, Session? vm, TapRow? tap, Station station,string? observedIp=null)
    {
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
        var address=observedIp??station.Ip;
        if (address == null || station.Instance is not (>=0 and <Wildcard) ||
            station.UdpPort is not (>0 and <=65535)) {
            Forget(id);
            return Unknown("Indirizzo IP, istanza o porta BACnet assenti.");
        }
        var target = new Target(vm.Token, vm.DeviceId,address,station.Instance.Value,station.UdpPort.Value,
            Firmware.Mac(id),Tap:!vm.Npcap,Observed:observedIp!=null);
        if (!watches.TryGetValue(id,out var item) || item.Target != target) {
            Forget(id);
            item = new Watch(target, vm.BootUtc > 0 ? vm.BootUtc : vm.Started);
            watches.Add(id,item);
        }
        long now = Environment.TickCount64;
        if (item.Pending is {IsCompleted:true} done) {
            item.Pending = null;
            item.Last = done.IsCompletedSuccessfully ? done.Result : null;
            if (item.Last?.Outcome.State == "online"){
                item.Answered = true;
                if(item.Last.SerialNumber!=null)vm.SerialNumber=item.Last.SerialNumber;
                else if(item.Last.SerialTried)item.NextSerial=now+60000;
            }
        }
        if (item.Pending == null && now >= item.Next) {
            item.Next = now + PeriodMs;
            var cancel = item.Stop.Token;
            bool readSerial=vm.SerialNumber==null&&now>=item.NextSerial;
            item.Pending = Task.Run(() => Probe(target,readSerial,cancel), cancel);
        }
        var last = item.Last;
        if (last == null || now - last.At > LifetimeMs)
            return new("starting","Verifica della risposta BACnet in corso.");
        if (last.Outcome.State != "offline") return last.Outcome;
        if (!item.Answered && DateTime.UtcNow.Ticks - item.Boot < TimeSpan.FromSeconds(StartupSeconds).Ticks)
            return new("starting","Avvio della AS. In attesa della risposta BACnet da " + target.Ip + ".");
        return last.Outcome;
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
    internal static bool MatchesGuest(int index, IPAddress ip, string mac)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork || index <= 0) return false;
        var row = new byte[88];
        BinaryPrimitives.WriteUInt16LittleEndian(row,(ushort)AddressFamily.InterNetwork);
        ip.GetAddressBytes().CopyTo(row,4);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(28),index);
        return GetIpNetEntry2(row)==0 && BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(72))==6 &&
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

#if !ABT_LINUX
    static async Task<string?> ReadSerial(Socket socket,Target target,int index,IPAddress ip,
        byte invoke,CancellationToken cancel)
    {
        try{
            var query=SerialRequest(target.Instance,invoke);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(900);
            await socket.SendAsync(query,SocketFlags.None,timeout.Token);
            var buffer=new byte[512];
            int length=await socket.ReceiveAsync(buffer,SocketFlags.None,timeout.Token);
            if(target.GuestMac!=null&&!MatchesGuest(index,ip,target.GuestMac))return null;
            return ParseSerial(buffer.AsSpan(0,length),query);
        }catch(Exception e) when(e is OperationCanceledException or SocketException or ObjectDisposedException){
            return null;
        }
    }

    static async Task<Sample> Probe(Target target, bool readSerial,CancellationToken cancel)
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
            if(!readSerial||lamp.State!="online")return Result(lamp);
            // La lettura opzionale non decide mai il colore della spia.
            var serial=await ReadSerial(socket,target,index,ip,unchecked((byte)(request[8]+1)),cancel);
            return new(Environment.TickCount64,lamp,serial,SerialTried:true);
        }
        catch (OperationCanceledException) { return Result(Silent(target)); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or
                SocketError.ConnectionRefused or SocketError.TimedOut or SocketError.HostUnreachable) { return Result(Silent(target)); }
        catch (Exception) { return Unavailable("Verifica BACnet non disponibile sull’interfaccia assegnata."); }
    }
#endif
}
