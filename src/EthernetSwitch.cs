using System.Buffers.Binary;
using System.Threading.Channels;

namespace AbtSim;

internal interface ISwitchWire : IDisposable
{
    int Ipv4Mtu => 1500;
    void SetStations(IEnumerable<string> macs);
    byte[]? Receive();
    void Send(byte[] frame,bool toHost);
}

// Una porta per AS. I MAC delle AS sono già noti al Manager. Nessun
// apprendimento da traffico esterno e nessun inoltro Ethernet -> Ethernet.
internal sealed class EthernetSwitch(ISwitchWire wire, string host) : IDisposable
{
    // Il guest virtio è configurato per Ethernet standard, anche su una NIC jumbo.
    readonly int mtu=Math.Clamp(wire.Ipv4Mtu,128,1500);
    internal const int MaxCapture=14+60+60+65536;
    readonly Dictionary<string,Channel<byte[]>> stations = new();
    readonly object gate=new();
    bool closed;

    internal ChannelReader<byte[]> Join(string mac)
    {
        lock(gate){
            Local.Require(!closed && mac.Length==12 && mac.StartsWith("02") && mac!=host &&
                !stations.ContainsKey(mac),"MAC della AS già in uso o switch non disponibile.");
            var port=Channel.CreateBounded<byte[]>(new BoundedChannelOptions(512){
                SingleReader=true,FullMode=BoundedChannelFullMode.DropOldest
            });
            wire.SetStations(stations.Keys.Append(mac));
            stations.Add(mac,port);
            return port.Reader;
        }
    }

    internal void Leave(string mac)
    {
        lock(gate){
            if(closed||!stations.Remove(mac,out var removed))return;
            removed.Writer.TryComplete();
            wire.SetStations(stations.Keys);
        }
    }

    internal void Forward(string? guest,byte[] frame)
    {
        if(frame.Length is <14 or >MaxCapture || guest!=null && frame.Length>65535)return;
        var dest=Convert.ToHexString(frame,0,6);
        var source=Convert.ToHexString(frame,6,6);
        bool group=(frame[0]&1)!=0;
        lock(gate){
            if(closed)return;
            if(guest==null){
                // Scarta le copie di trame appena trasmesse dai due handle Npcap.
                if(stations.ContainsKey(source))return;
                if(source==host && !group && stations.TryGetValue(dest,out var targetPort) &&
                    ForwardLocalTcp(frame,targetPort.Writer))return;
                if(frame.Length>65535)return;
                if(source==host)FixLocalChecksums(frame);
            }else if(guest!=source || !stations.ContainsKey(guest))return;
            if(group){
                foreach(var (mac,port) in stations)
                    if(mac!=source)port.Writer.TryWrite(frame);
                if(guest!=null){wire.Send(frame,true);wire.Send(frame,false);}
            }else if(dest!=source){
                if(stations.TryGetValue(dest,out var target))target.Writer.TryWrite(frame);
                else if(guest!=null)wire.Send(frame,dest==host);
            }
        }
    }

    // Prima di LSO Windows può mostrare a Npcap un intero blocco TCP con
    // Total Length a zero (LSOv2) o oltre la MTU (LSOv1). La porta socket
    // di QEMU riceve solo Ethernet, senza metadati di offload della NIC.
    // Eseguire la segmentazione soltanto per Windows -> MAC di una nostra AS.
    bool ForwardLocalTcp(ReadOnlySpan<byte> f,ChannelWriter<byte[]> port)
    {
        if(f.Length<54||BinaryPrimitives.ReadUInt16BigEndian(f[12..])!=0x0800||
           f[14]>>4!=4||f[23]!=6)return false;
        var ip=f[14..];
        int length=BinaryPrimitives.ReadUInt16BigEndian(ip[2..]);
        if(length!=0 && length<=mtu)return false;
        if(length==0)length=ip.Length;
        int ihl=4*(ip[0]&15);
        if(ihl<20||length>ip.Length||length<ihl+20||
            (BinaryPrimitives.ReadUInt16BigEndian(ip[6..])&0x3fff)!=0)return true;
        var tcp=ip[ihl..length];
        int thl=4*(tcp[12]>>4);
        // SYN, RST e dati urgenti non sono richieste di segmentazione valide.
        if(thl<20||thl>tcp.Length||(tcp[13]&0x26)!=0)return true;
        var payload=tcp[thl..];
        int headers=ihl+thl,limit=mtu-headers;
        uint seq=BinaryPrimitives.ReadUInt32BigEndian(tcp[4..]);
        int id=BinaryPrimitives.ReadUInt16BigEndian(ip[4..]);
        int offset=0;
        do {
            int count=Math.Min(limit,payload.Length-offset);
            var part=new byte[14+headers+count];
            f[..(14+headers)].CopyTo(part);
            payload.Slice(offset,count).CopyTo(part.AsSpan(14+headers));
            var partIp=part.AsSpan(14);
            var partTcp=partIp[ihl..];
            BinaryPrimitives.WriteUInt16BigEndian(partIp[2..],(ushort)(headers+count));
            BinaryPrimitives.WriteUInt16BigEndian(partIp[4..],unchecked((ushort)id++));
            BinaryPrimitives.WriteUInt32BigEndian(partTcp[4..],unchecked(seq+(uint)offset));
            if(offset!=0)partTcp[13]&=0x7f; // CWR solo sul primo
            offset+=count;
            if(offset<payload.Length)partTcp[13]&=0xf6; // PSH e FIN solo sull'ultimo
            FixLocalChecksums(part);
            port.TryWrite(part);
        }while(offset<payload.Length);
        return true;
    }

    // Le copie delle trame Windows dirette solo alla VM possono precedere
    // il calcolo dei checksum IPv4/TCP/UDP da parte della scheda.
    static void FixLocalChecksums(Span<byte> f)
    {
        if(f.Length<34||BinaryPrimitives.ReadUInt16BigEndian(f[12..])!=0x0800||f[14]>>4!=4)return;
        var ip=f[14..];
        int header=4*(ip[0]&15),length=BinaryPrimitives.ReadUInt16BigEndian(ip[2..]);
        if(header<20||length<header||length>ip.Length)return;
        static uint Sum(ReadOnlySpan<byte> data,uint seed=0){
            int i=0;
            for(;i+1<data.Length;i+=2)seed+=BinaryPrimitives.ReadUInt16BigEndian(data[i..]);
            return i==data.Length?seed:seed+((uint)data[i]<<8);
        }
        static void Set(Span<byte> span,int offset,uint seed,bool udp=false){
            span[offset]=span[offset+1]=0;
            uint s=Sum(span,seed);
            while(s>65535)s=(s&65535)+(s>>16);
            ushort c=unchecked((ushort)~s);
            BinaryPrimitives.WriteUInt16BigEndian(span[offset..],udp&&c==0?ushort.MaxValue:c);
        }
        Set(ip[..header],10,0);
        if((BinaryPrimitives.ReadUInt16BigEndian(ip[6..])&0x3fff)!=0)return;
        var body=ip[header..length];
        bool udp=ip[9]==17;
        if(udp ? body.Length<8||BinaryPrimitives.ReadUInt16BigEndian(body[4..])!=body.Length :
            ip[9]!=6||body.Length<20)return;
        Set(body,udp?6:16,Sum(ip[12..20])+(uint)(ip[9]+body.Length),udp);
    }

    public void Dispose()
    {
        lock(gate){
            if(closed)return;
            closed=true;
            foreach(var port in stations.Values)port.Writer.TryComplete();
            stations.Clear();
            wire.Dispose();
        }
    }
}
