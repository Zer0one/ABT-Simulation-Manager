using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AbtSim;

// L'osservatore separato usa CAP_NET_RAW solo per ricevere dalle TAP delle
// sessioni attive. Non apre la scheda di gestione, il bridge o la LAN fisica.
// In /run restano l'osservazione e un candidato per TAP, senza trame né token di controllo.
internal static class BacnetObserver
{
    const string DirectoryName = "/run/abt-observer";
    sealed record Slot(Lease? Lease);
    sealed record Lease(int Tap, string Token);
    sealed record Identity(string Owner, string Mac);
    internal sealed record Observation(string Owner, string Mac, string? Ip, int Index, long At, bool Dhcp=false,
        string? PrimaryHint=null);

    internal static string Owner(string id,string token) => Local.Hash(id+"/"+token);
    internal static string PathFor(string tap) => Path.Combine(DirectoryName,tap+".json");
    internal static bool ValidTap(string tap) => TapPool.Number(tap)>0;

    internal static int TapIndex(string tap)
    {
        if(!ValidTap(tap))return 0;
        var path="/sys/class/net/"+tap+"/";
        if(File.ReadAllText(path+"ifalias").Trim()!="abt-sim" ||
            (Convert.ToInt32(File.ReadAllText(path+"tun_flags").Trim(),16)&2)==0)return 0;
        return int.Parse(File.ReadAllText(path+"ifindex"));
    }

    // Solo intestazioni complete Ethernet, IPv4 senza opzioni e UDP.
    // Non leggere né salvare il contenuto o gli identificativi della richiesta.
    internal static bool DhcpRequest(ReadOnlySpan<byte> frame,ReadOnlySpan<byte> mac)
    {
        if(frame.Length<42||!frame.Slice(6,6).SequenceEqual(mac)||frame[12..15] is not [8,0,0x45] ||
            frame[23]!=17 || (BinaryPrimitives.ReadUInt16BigEndian(frame[20..])&0x3fff)!=0 ||
            frame[26..30] is not [0,0,0,0] || frame[34..38] is not [0,68,0,67])return false;
        int length=BinaryPrimitives.ReadUInt16BigEndian(frame[16..]);
        int udp=BinaryPrimitives.ReadUInt16BigEndian(frame[38..]);
        return udp>8 && 20+udp==length && 14+length<=frame.Length;
    }

    static Dictionary<string,Identity> Active()
    {
        var result=new Dictionary<string,Identity>();
        var registry=PrivateSettings.Load<Dictionary<string,Slot>>(Path.Combine(Local.Root,"stations.json"));
        if(registry==null)return result;
        foreach(var (id,slot) in registry){
            if(slot?.Lease is not {Tap:>=1 and <=TapPool.Maximum} lease || id.Length!=64 || !id.All(char.IsAsciiHexDigit) ||
                !Guid.TryParseExact(lease.Token,"N",out _))continue;
            result.Add(TapPool.Name(lease.Tap),new(Owner(id,lease.Token),SimulationProject.VmMac(id)));
        }
        return result;
    }

    [DllImport("libc",SetLastError=true)] static extern int socket(int family,int type,int protocol);
    [DllImport("libc",SetLastError=true)] static extern int bind(SafeFileHandle fd,byte[] address,int length);
    [DllImport("libc",SetLastError=true)] static extern int setsockopt(SafeFileHandle fd,int level,int option,ref int value,int length);
    [DllImport("libc",SetLastError=true)] static extern nint recv(SafeFileHandle fd,[Out] byte[] buffer,nuint length,int flags);

    static SafeFileHandle Open(int index)
    {
        // Protocollo 0 fino al bind su un singolo ifindex. PACKET_IGNORE_OUTGOING
        // esclude le copie inoltrate dal bridge verso il guest.
        const int AF_PACKET=17, SOCK_RAW=3, SOCK_CLOEXEC=0x80000, SOCK_NONBLOCK=0x800;
        const int SOL_PACKET=263, PACKET_IGNORE_OUTGOING=23, ETH_P_ALL=3;
        if(index<=0)throw new IOException();
        var address=new byte[20]; // sockaddr_ll
        BinaryPrimitives.WriteUInt16LittleEndian(address,AF_PACKET);
        BinaryPrimitives.WriteUInt16BigEndian(address.AsSpan(2),ETH_P_ALL);
        BinaryPrimitives.WriteInt32LittleEndian(address.AsSpan(4),index);
        var fd=new SafeFileHandle(socket(AF_PACKET,SOCK_RAW|SOCK_CLOEXEC|SOCK_NONBLOCK,0),true);
        int yes=1;
        if(!fd.IsInvalid && setsockopt(fd,SOL_PACKET,PACKET_IGNORE_OUTGOING,ref yes,4)==0 &&
            bind(fd,address,address.Length)==0)return fd;
        fd.Dispose();
        throw new IOException("Impossibile osservare la TAP.");
    }

    sealed class Port(string tap, Identity guest, int index) : IDisposable
    {
        readonly SafeFileHandle fd=Open(index);
        readonly GuestAddress ip=new(guest.Mac);
        readonly byte[] mac=Convert.FromHexString(guest.Mac.Replace(":",""));
        string? published,prior;
        bool publishedDhcp;
        long next,dhcpUntil;

        internal bool Matches(Identity other,int current) => guest==other && index==current;
        internal void Restore()
        {
            // Il processo QEMU può sopravvivere all'aggiornamento dei servizi.
            // Un campione precedente non viene mai ripubblicato come IP attuale.
            try{
                var saved=PrivateSettings.Load<Observation>(PathFor(tap));
                if(saved!=null && saved.Owner==guest.Owner && saved.Index==index &&
                    saved.Mac==guest.Mac && saved.At<=Environment.TickCount64)
                    prior=saved.PrimaryHint;
            }catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException){}
        }
        internal void Poll(byte[] buffer,long now)
        {
            // MSG_TRUNC restituisce la dimensione originale per verificare la
            // lunghezza IPv4. Copiare soltanto l'intestazione Ethernet + ARP
            // oppure Ethernet + IPv4 e le prime porte, mai i dati BACnet.
            const int MSG_TRUNC=0x20;
            for(int i=0;i<64;i++){
                int n=(int)recv(fd,buffer,42,MSG_TRUNC);
                if(n<0){
                    if(Marshal.GetLastPInvokeError() is 11 or 4)break; // EAGAIN / EINTR
                    throw new IOException();
                }
                // Oltre il byte 42 il buffer resta a zero. GuestAddress legge
                // solo MAC sorgente, indirizzo e campi di validazione.
                if(n<14||n>buffer.Length)continue;
                var frame=buffer.AsSpan(0,n);
                if(DhcpRequest(frame,mac)){
                    dhcpUntil=now+120000;
                    prior=null;
                    ip.Clear();
                }
                ip.Observe(frame,now);
            }
            var value=ip.Read(now);
            bool dhcp=value==null&&now<dhcpUntil;
            if(value==published && dhcp==publishedDhcp && now<next)return;
            prior=ip.PrimaryHint()??prior;
            if(value==null&&!dhcp&&prior==null)File.Delete(PathFor(tap));
            else PrivateSettings.Save(PathFor(tap),new Observation(guest.Owner,guest.Mac,value,index,now,dhcp,prior));
            published=value;
            publishedDhcp=dhcp;
            next=now+5000;
        }
        internal void Close() => fd.Dispose();
        public void Dispose()
        {
            Close();
            try{File.Delete(PathFor(tap));}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }

    public static async Task RunAsync(CancellationToken cancel)
    {
        var ports=new Dictionary<string,Port>();
        var buffer=new byte[65536];
        long reload=0;
        var errors=new HashSet<string>();
        try{
            while(!cancel.IsCancellationRequested){
                long now=Environment.TickCount64;
                if(now>=reload){
                    reload=now+1000;
                    Dictionary<string,Identity> wanted;
                    try{wanted=Active();}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException or ArgumentException){
                        wanted=new();
                    }
                    foreach(var name in ports.Keys.Except(wanted.Keys).ToArray()){
                        ports[name].Dispose();
                        ports.Remove(name);
                    }
                    foreach(var (name,guest) in wanted){
                        try{
                            int index=TapIndex(name);
                            if(ports.TryGetValue(name,out var old)){
                                if(old.Matches(guest,index))continue;
                                old.Dispose();ports.Remove(name);
                            }
                            var port=new Port(name,guest,index);
                            ports.Add(name,port);
                            port.Restore();
                            errors.Remove(name);
                        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or FormatException){
                            if(ports.Remove(name,out var old))old.Dispose();
                            if(errors.Add(name))Console.Error.WriteLine($"Osservazione non disponibile su {name}.");
                        }
                    }
                }
                foreach(var (name,port) in ports.ToArray()){
                    try{port.Poll(buffer,now);}
                    catch(Exception e) when(e is IOException or UnauthorizedAccessException){port.Dispose();ports.Remove(name);}
                }
                await Task.Delay(ports.Count==0?500:100,cancel);
            }
        }catch(OperationCanceledException) when(cancel.IsCancellationRequested){}
        // All'arresto del solo servizio lascia il candidato alla medesima VM.
        // Alla rimozione o riassegnazione della TAP Dispose elimina il file.
        finally{foreach(var port in ports.Values)port.Close();}
    }
}
