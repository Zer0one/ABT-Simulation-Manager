using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Channels;

namespace AbtSim;

// Vive con il processo di controllo della AS. QEMU può collegarsi soltanto
// sul loopback, prima di cont, e la socket viene attribuita al suo PID.
internal sealed class SwitchConnection : IDisposable
{
    readonly NamedPipeClientStream pipe;
    readonly TcpListener listener=new(IPAddress.Loopback,0);
    readonly CancellationTokenSource stop=new();
    TcpClient? client;
    Task? relay;
    readonly GuestAddress address;
    internal string? CurrentIp=>Issue==null ? address.Read(Environment.TickCount64) : null;
    internal string? PrimaryHint=>Issue==null ? address.PrimaryHint() : null;
    internal void ClearAddress()=>address.Clear();
    internal int Port=>((IPEndPoint)listener.LocalEndpoint).Port;
    internal string? Issue=>relay?.IsCompleted==true?"Collegamento Npcap interrotto. Fermare e riavviare la AS.":null;

    SwitchConnection(NamedPipeClientStream pipe,string mac)
    {
        this.pipe=pipe;
        address=new GuestAddress(mac);
        listener.Start(1);
    }

    internal static SwitchConnection Open(LanDevice adapter,string id)
    {
        var name=SwitchHost.Name(adapter.Id);
        var pipe=new NamedPipeClientStream(".",name,PipeDirection.InOut,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,TokenImpersonationLevel.Identification);
        try {
            try { pipe.Connect(200); }
            catch(TimeoutException){
                using var process=VmProcess.StartSwitch(adapter.Id);
                pipe.Connect(8000);
            }
            if(VmProcess.IsVm){
                using var peer=Channels.Peer(pipe,false);
                VmProcess.CheckSwitch(peer,adapter.Id);
            }else Channels.Check(pipe,false,Channels.HelperExe);
            using var timeout=new CancellationTokenSource(10000);
            Channels.Send(pipe,new SwitchHost.Join(id,adapter.Mac),timeout.Token).GetAwaiter().GetResult();
            var reply=Channels.Read<Answer>(pipe,timeout.Token).GetAwaiter().GetResult();
            Local.Require(reply.Ok,reply.Error??"Collegamento allo switch non riuscito.");
            return new SwitchConnection(pipe,Firmware.Mac(id));
        } catch { pipe.Dispose(); throw; }
    }

    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(byte[]? table,ref int length,
        bool ordered,int family,int type,uint reserved);

    static bool IsQemu(TcpClient accepted,int pid)
    {
        var remote=(IPEndPoint)accepted.Client.RemoteEndPoint!;
        var local=(IPEndPoint)accepted.Client.LocalEndPoint!;
        if(!remote.Address.Equals(IPAddress.Loopback)||!local.Address.Equals(IPAddress.Loopback))return false;
        int n=0;
        // AF_INET, TCP_TABLE_OWNER_PID_ALL. Le righe MIB_TCPROW_OWNER_PID
        // hanno 24 byte e riportano le porte in ordine di rete.
        GetExtendedTcpTable(null,ref n,false,2,5,0);
        for(int attempt=0;attempt<3&&n is >0 and <=16777216;attempt++){
            var bytes=new byte[n];
            uint rc=GetExtendedTcpTable(bytes,ref n,false,2,5,0);
            if(rc==122)continue;
            if(rc!=0||n<4)return false;
            for(int i=4;i<=n-24;i+=24){
                var row=bytes.AsSpan(i,24);
                if(BinaryPrimitives.ReadInt32LittleEndian(row[20..])==pid &&
                   BinaryPrimitives.ReadInt32LittleEndian(row)==5 &&
                   BinaryPrimitives.ReadUInt32BigEndian(row[4..])==0x7f000001 &&
                   BinaryPrimitives.ReadUInt32BigEndian(row[12..])==0x7f000001 &&
                   BinaryPrimitives.ReadUInt16BigEndian(row[8..])==remote.Port &&
                   BinaryPrimitives.ReadUInt16BigEndian(row[16..])==local.Port)return true;
            }
            break;
        }
        return false;
    }

    internal void Attach(int pid)
    {
        using var waiting=new CancellationTokenSource(5000);
        try { client=listener.AcceptTcpClientAsync(waiting.Token).AsTask().GetAwaiter().GetResult(); }
        finally {listener.Stop();}
        Local.Require(IsQemu(client,pid),"Connessione QEMU non confermata sullo switch locale.");
        client.NoDelay=true;
        relay=Relay(client.GetStream(),pipe,stop.Token);
    }

    async Task FromQemu(Stream stream,Stream pipe,CancellationToken cancel)
    {
        // Il prefisso e il frame passano inalterati. Il MAC va verificato
        // solo sul traffico uscente dalla VM, mai sulle risposte della LAN.
        var buffer=new byte[4+65535];
        while(true){
            await stream.ReadExactlyAsync(buffer.AsMemory(0,4),cancel);
            int n=BinaryPrimitives.ReadInt32BigEndian(buffer);
            if(n is <14 or >65535)throw new InvalidDataException();
            await stream.ReadExactlyAsync(buffer.AsMemory(4,n),cancel);
            address.Observe(buffer.AsSpan(4,n),Environment.TickCount64);
            await pipe.WriteAsync(buffer.AsMemory(0,4+n),cancel);
        }
    }

    async Task Relay(NetworkStream stream,NamedPipeClientStream pipe,CancellationToken cancel)
    {
        // La pipe trasporta gli stessi frame con prefisso a quattro byte di QEMU.
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var tx=FromQemu(stream,pipe,lifetime.Token);
        var rx=pipe.CopyToAsync(stream,32768,lifetime.Token);
        try {await Task.WhenAny(tx,rx);}
        finally {
            lifetime.Cancel();
            pipe.Dispose();
            stream.Dispose();
            try { await Task.WhenAll(tx,rx); } catch(Exception) { /* Issue è visibile al Manager */ }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        client?.Dispose();
        pipe.Dispose();
        stop.Dispose();
    }
}

// Un processo di simulazione per interfaccia. Nessuna dipendenza dalla
// finestra della GUI o dall'icona della SysTray. Si chiude dopo l'ultima AS.
internal sealed class SwitchHost
{
    // La prova offline sostituisce unicamente il collegamento al banco.
    readonly Func<string,string,(ISwitchWire Wire,string Mac)> open;
    internal SwitchHost(Func<string,string,(ISwitchWire Wire,string Mac)>? factory=null)
    {
        open=factory??OpenAdapter;
    }
    static (ISwitchWire,string) OpenAdapter(string id,string expected){
        var nic=NetworkOptions.RequireOnline(id);
        Local.Require(nic.Mac==expected,"Identità della scheda cambiata.");
        return (new WindowsPcap(nic),nic.Mac);
    }
    internal sealed record Join(string Id,string AdapterMac);
    internal static string Name(string id)=>Channels.Main+".Switch."+id;
    readonly CancellationTokenSource stop=new();
    readonly object gate=new();
    EthernetSwitch? hub;
    string? adapterMac;
    Task? receive;
    int clients;

    internal static int Run(string id)
    {
        if(!Guid.TryParseExact(id,"D",out var guid)||guid.ToString("D")!=id)return 2;
        using var mutex=new Mutex(true,@"Local\"+Name(id),out bool first);
        if(!first)return 0;
        return new SwitchHost().Listen(id).GetAwaiter().GetResult();
    }

    internal async Task<int> Listen(string id)
    {
        long idle=Environment.TickCount64;
        int grace=12000;
        try {
            while(!stop.IsCancellationRequested){
                if(Volatile.Read(ref clients)>0)idle=Environment.TickCount64;
                else if(Environment.TickCount64-idle>grace)break;
                var next=Channels.Server(Name(id));
                using var wait=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                wait.CancelAfter(600);
                try {await next.WaitForConnectionAsync(wait.Token);}
                catch(OperationCanceledException){next.Dispose();continue;}
                idle=Environment.TickCount64;
                grace=1800;
                Interlocked.Increment(ref clients);
                _=Task.Run(()=>Serve(next,id));
            }
        }finally{
            stop.Cancel();
            if(receive!=null)await receive;
            lock(gate)hub?.Dispose();
        }
        return 0;
    }

    EthernetSwitch Connect(string id,Join request)
    {
        lock(gate){
            stop.Token.ThrowIfCancellationRequested();
            if(hub!=null){
                Local.Require(adapterMac==request.AdapterMac,"MAC della scheda cambiato. Riavviare il gruppo Npcap.");
                return hub;
            }
            var (wire,mac)=open(id,request.AdapterMac);
            adapterMac=mac;
            hub=new EthernetSwitch(wire,mac);
            receive=Task.Run(async()=>{
                try {
                    while(!stop.IsCancellationRequested){
                        var frame=wire.Receive();
                        if(frame==null)await Task.Delay(4,stop.Token);
                        else hub.Forward(null,frame);
                    }
                }catch(Exception){stop.Cancel();}
            });
            return hub;
        }
    }

    async Task Serve(NamedPipeServerStream stream,string id)
    {
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        using var timeout=new CancellationTokenSource(10000);
        EthernetSwitch? current=null;
        string? assigned=null;
        bool verified=false;
        try {
            if(VmProcess.IsVm){
                using var peer=Channels.Peer(stream,true);
                VmProcess.CheckMonitor(peer);
            }else Channels.Check(stream,true,Channels.HelperExe);
            verified=true;
            var request=await Channels.Read<Join>(stream,timeout.Token);
            Local.Require(request.Id is {Length:64} && request.Id.All(Uri.IsHexDigit),"Identità AS non valida.");
            string mac=Firmware.Mac(request.Id).Replace(":","").ToUpperInvariant();
            current=Connect(id,request);
            var frames=current.Join(mac);
            assigned=mac;
            await Channels.Send(stream,new Answer(true),timeout.Token);
            var input=FromGuest(stream,current,mac,lifetime.Token);
            var output=ToGuest(stream,frames,lifetime.Token);
            await Task.WhenAny(input,output);
            lifetime.Cancel();
            stream.Dispose();
            await Task.WhenAll(input,output);
        }catch(Exception e){
            if(verified&&assigned==null){
                try {await Channels.Send(stream,new Answer(false,null,Local.Error(e)),timeout.Token);}catch{}
            }
        }finally{
            stream.Dispose();
            if(assigned!=null){
                try {current!.Leave(assigned);}catch{stop.Cancel();}
            }
            Interlocked.Decrement(ref clients);
        }
    }

    static async Task FromGuest(Stream stream,EthernetSwitch hub,string mac,CancellationToken token)
    {
        var prefix=new byte[4];
        while(true){
            await stream.ReadExactlyAsync(prefix,token);
            var n=BinaryPrimitives.ReadInt32BigEndian(prefix);
            if(n is <14 or >65535)throw new InvalidDataException();
            byte[] frame=new byte[n];
            await stream.ReadExactlyAsync(frame,token);
            hub.Forward(mac,frame);
        }
    }

    static async Task ToGuest(Stream stream,ChannelReader<byte[]> frames,CancellationToken token)
    {
        await foreach(var frame in frames.ReadAllAsync(token)){
            var output=new byte[frame.Length+4];
            BinaryPrimitives.WriteInt32BigEndian(output,frame.Length);
            frame.CopyTo(output,4);
            await stream.WriteAsync(output,token);
        }
    }
}
