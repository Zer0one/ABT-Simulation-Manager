using System.Buffers.Binary;
using System.Net;

namespace AbtSim;

// Una sola porta QEMU. Memorizza soltanto gli IPv4 sorgente osservati in
// questa sessione. L'Auto-IP può convivere con l'indirizzo DHCP o assegnato.
internal sealed class GuestAddress(string mac)
{
    readonly byte[] expected=Convert.FromHexString(mac.Replace(":",""));
    readonly object gate=new();
    const long LifetimeMs=120000;
    (uint Ip,long At) primary,linkLocal;

    internal void Clear(){lock(gate){primary=linkLocal=default;}}

    internal void Observe(ReadOnlySpan<byte> frame,long now)
    {
        if(frame.Length<14 || !frame.Slice(6,6).SequenceEqual(expected))return;
        var type=BinaryPrimitives.ReadUInt16BigEndian(frame[12..]);
        var packet=frame[14..];
        uint ip;
        if(type==0x0800){
            // IPv4. Il DHCP iniziale usa 0.0.0.0 e non identifica la AS.
            if(packet.Length<20 || packet[0]>>4!=4)return;
            int header=(packet[0]&15)*4, length=BinaryPrimitives.ReadUInt16BigEndian(packet[2..]);
            if(header<20 || length<header || length>packet.Length)return;
            ip=BinaryPrimitives.ReadUInt32BigEndian(packet[12..]);
        }else if(type==0x0806){
            // ARP Ethernet/IPv4. Mai usare l'indirizzo cercato o in prova.
            if(packet.Length<28 || packet[..8] is not [0,1,8,0,6,4,0,1 or 2] ||
                !packet.Slice(8,6).SequenceEqual(expected))return;
            ip=BinaryPrimitives.ReadUInt32BigEndian(packet[14..]);
        }else return;
        if(ip>>24 is 0 or 127 or >=224)return;
        lock(gate){
            if(ip>>16==0xa9fe)linkLocal=(ip,now);
            else primary=(ip,now);
        }
    }

    // Anche dopo la scadenza, il primario della stessa sessione è un
    // candidato per una nuova lettura. Non è un IP attuale confermato.
    internal string? PrimaryHint()
    {
        lock(gate)return primary.Ip==0 ? null : Format(primary.Ip);
    }

    static string Format(uint ip)
    {
        Span<byte> bytes=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes,ip);
        return new IPAddress(bytes).ToString();
    }

    internal string? Read(long now)
    {
        lock(gate){
            var sample=primary.Ip!=0 && now-primary.At<LifetimeMs ? primary : linkLocal;
            if(sample.Ip==0 || now-sample.At>=LifetimeMs)return null;
            return Format(sample.Ip);
        }
    }
}
