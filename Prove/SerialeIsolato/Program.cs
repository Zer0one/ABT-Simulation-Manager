using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace AbtSim;

// Un solo guest e un peer in memoria. Nessuna TAP, Npcap, rotta o socket UDP.
internal sealed class SerialeIsolato(string mac)
{
    const string Model="PXC7.E400L";
    const string MacB="02:62:af:37:49:bd";
    const int Wildcard=4194303;
    static readonly string Id="62AF3749BC".PadRight(64,'0');
    readonly byte[] GuestMac=Convert.FromHexString(mac.Replace(":",""));
    static readonly byte[] HostMac=[0x02,0x71,0x66,0x44,0x22,0x11];
    readonly byte[] host=[169,254,23,200];
    byte[]? guest;
    byte[]? serialRequest;
    int instance=Wildcard;
    byte invoke;
    string? serial;

    static int U16(ReadOnlySpan<byte> bytes,int index)=>BinaryPrimitives.ReadUInt16BigEndian(bytes[index..]);
    static void Set16(byte[] bytes,int index,int value)=>BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(index),checked((ushort)value));

    void Learn(ReadOnlySpan<byte> source)
    {
        if(!source.StartsWith(new byte[]{169,254})||source[2] is 0 or 255||source.SequenceEqual(guest))return;
        if(source.SequenceEqual(host))host[3]=(byte)(host[3]==200?201:200);
        guest=source.ToArray();
        serialRequest=null;
        instance=Wildcard;
        Console.WriteLine("Auto-IP rilevato sulla rete isolata.");
    }

    // Riconoscere sia I-Am locale che I-Am con destinazione globale.
    void ReadBacnet(ReadOnlySpan<byte> data)
    {
        if(data.Length<10||data[0]!=0x81||data[1] is not (10 or 11)||U16(data,2)!=data.Length||data[4]!=1)return;
        int offset=data[5]==0?6:data[5]==0x20&&data[8]==0?10:-1;
        if(offset<0||data.Length<offset+7)return;
        var apdu=data[offset..];
        if(apdu is [0x10,0,0xC4,..]){
            uint oid=BinaryPrimitives.ReadUInt32BigEndian(apdu[3..]);
            if(oid>>22==8)instance=(int)(oid & Wildcard);
        }
        if(serialRequest==null||apdu[0]!=0x30||apdu[1]!=serialRequest[8])return;
        serial=BacnetWatch.ParseSerial(data,serialRequest);
        // Alcune AS rispondono alla richiesta wildcard con l'istanza effettiva.
        // In tal caso ripetere la lettura con l'identità esplicita.
        if(serial==null&&instance==Wildcard&&apdu is [0x30,_,12,12,_,_,_,_,0x1a,1,0x74,..]){
            uint oid=BinaryPrimitives.ReadUInt32BigEndian(apdu[4..]);
            if(oid>>22==8)instance=(int)(oid & Wildcard);
        }
    }

    byte[]? Receive(ReadOnlySpan<byte> frame)
    {
        if(frame.Length<42||!frame[6..12].SequenceEqual(GuestMac))return null;
        if(U16(frame,12)==0x0806){
            if(U16(frame,14)!=1||U16(frame,16)!=0x0800||U16(frame,18)!=0x0604||
                !frame[22..28].SequenceEqual(GuestMac))return null;
            Learn(frame[28..32]);
            if(guest!=null&&U16(frame,20)==1&&frame[38..42].SequenceEqual(host)&&frame[28..32].SequenceEqual(guest))
                return [..GuestMac,..HostMac,8,6,0,1,8,0,6,4,0,2,..HostMac,..host,..GuestMac,..guest];
            return null;
        }
        if(U16(frame,12)!=0x0800||frame[14]!=0x45)return null;
        Learn(frame[26..30]);
        if(guest==null||!frame[26..30].SequenceEqual(guest)||frame[23]!=17||(U16(frame,20)&0x3fff)!=0||
            U16(frame,34)!=47808||U16(frame,36)!=47808)return null;
        int n=U16(frame,38);
        if(n<8||34+n>frame.Length||20+n!=U16(frame,16))return null;
        ReadBacnet(frame.Slice(42,n-8));
        return null;
    }

    byte[] Query()
    {
        serialRequest=BacnetWatch.SerialRequest(instance,++invoke);
        byte[] frame=new byte[42+serialRequest.Length];
        GuestMac.CopyTo(frame,0);
        HostMac.CopyTo(frame,6);
        Set16(frame,12,0x0800);
        frame[14]=0x45;
        Set16(frame,16,frame.Length-14);
        Set16(frame,18,invoke);
        frame[22]=64;
        frame[23]=17;
        host.CopyTo(frame,26);
        guest!.CopyTo(frame,30);
        int sum=0;
        for(int i=14;i<34;i+=2)sum+=U16(frame,i);
        while(sum>65535)sum=(sum&65535)+(sum>>16);
        Set16(frame,24,65535-sum);
        Set16(frame,34,47808);
        Set16(frame,36,47808);
        Set16(frame,38,frame.Length-34);
        // Datagramma UDP su IPv4, checksum UDP facoltativo.
        serialRequest.CopyTo(frame,42);
        return frame;
    }

    static async Task<byte[]> Read(NetworkStream stream,CancellationToken cancel)
    {
        var prefix=new byte[4];
        await stream.ReadExactlyAsync(prefix,cancel);
        int length=BinaryPrimitives.ReadInt32BigEndian(prefix);
        if(length is <14 or >65535)throw new InvalidDataException();
        var frame=new byte[length];
        await stream.ReadExactlyAsync(frame,cancel);
        return frame;
    }

    static async Task Write(NetworkStream stream,byte[] frame,CancellationToken cancel)
    {
        var packet=new byte[4+Math.Max(60,frame.Length)];
        BinaryPrimitives.WriteInt32BigEndian(packet,packet.Length-4);
        frame.CopyTo(packet,4);
        await stream.WriteAsync(packet,cancel);
    }

    async Task<string> Probe(string layer,CancellationToken cancel)
    {
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start(1);
        using var vm=new Guest(layer,mac,null,Model,networkPort:((IPEndPoint)listener.LocalEndpoint).Port);
        using var peer=await listener.AcceptTcpClientAsync(cancel);
        listener.Stop();
        using var stream=peer.GetStream();
        vm.Act("start");
        Console.WriteLine("QEMU avviato, collegamento esclusivo su loopback.");
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
        Task<bool> tick=timer.WaitForNextTickAsync(cancel).AsTask();
        var input=Read(stream,cancel);
        while(true){
            await Task.WhenAny(input,tick);
            if(input.IsCompleted){
                var reply=Receive(await input);
                if(serial!=null)return serial;
                if(reply!=null)await Write(stream,reply,cancel);
                input=Read(stream,cancel);
            }
            if(tick.IsCompleted){
                if(!await tick)throw new OperationCanceledException();
                if(guest!=null)await Write(stream,Query(),cancel);
                tick=timer.WaitForNextTickAsync(cancel).AsTask();
            }
        }
    }

    static async Task<int> Main(string[] args)
    {
        if(args is not (["--isolated"] or ["--isolated-b"] or ["--compare-mac"])){
            Console.WriteLine("Prova non avviata. Specificare --isolated, --isolated-b oppure --compare-mac.");
            return 2;
        }
        string generation=Guid.NewGuid().ToString("N");
        string root=Directory.CreateTempSubdirectory("ABTSimSerial-").FullName;
        try{
            try{
                Firmware.CreateLayer(Id,generation,Model,root);
                string layer=Firmware.Layer(Id,generation,root);
                async Task<string> ReadGuest(string testMac){
                    using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(350));
                    string actual=await new SerialeIsolato(testMac).Probe(layer,limit.Token);
                    Console.WriteLine($"MAC di prova {testMac.ToUpperInvariant()} · seriale BACnet {actual}");
                    return actual;
                }
                var first=await ReadGuest(args[0]=="--isolated-b"?MacB:Firmware.Mac(Id));
                if(args[0]=="--compare-mac"){
                    // Stesso modello e identico percorso, senza creazione di un secondo disco.
                    Firmware.CheckLayer(Id,generation,root);
                    var second=await ReadGuest(MacB);
                    Console.WriteLine(first==second?"Seriale invariato al secondo avvio.":"Seriale cambiato al secondo avvio.");
                }
                return 0;
            }finally{
                Firmware.DeleteLayer(Id,generation,root);
                string child=Path.Combine(root,Id);
                if(Directory.Exists(child))Directory.Delete(child);
                Directory.Delete(root);
                Console.WriteLine("Cartella e disco temporanei rimossi.");
            }
        }catch(OperationCanceledException){Console.Error.WriteLine("Tempo scaduto, seriale non verificato.");}
        catch(Exception e){Console.Error.WriteLine("Prova interrotta. "+Local.Error(e));}
        return 1;
    }
}
