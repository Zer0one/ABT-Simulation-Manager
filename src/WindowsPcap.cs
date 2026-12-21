using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using System.Threading.Channels;

namespace AbtSim;

// Adattatore Ethernet di uno switch di simulazione. Handle distinti per la
// ricezione filtrata, l'invio sul banco e la consegna locale a Windows.
internal sealed class WindowsPcap : ISwitchWire
{
    const string Lib = "ABTSim.Npcap";
    const int SendToRx = 0x100, ClearSendToRx = 0x200;
    static readonly string LibraryPath = Path.Combine(Environment.SystemDirectory,"Npcap","wpcap.dll");
    static WindowsPcap()
    {
        NativeLibrary.SetDllImportResolver(typeof(WindowsPcap).Assembly, (name,assembly,_) =>
            name == Lib ? NativeLibrary.Load(LibraryPath,assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32) : IntPtr.Zero);
    }
    [StructLayout(LayoutKind.Sequential)] struct ProgramBpf { public uint Count; public IntPtr Instructions; }
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr pcap_lib_version();
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern IntPtr pcap_open_live(string name,int size,int promisc,int timeout,byte[] error);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_setmode(IntPtr h,int mode);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_datalink(IntPtr h);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_compile(IntPtr h,out ProgramBpf program,string filter,int optimize,uint mask);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_setfilter(IntPtr h,ref ProgramBpf program);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern void pcap_freecode(ref ProgramBpf program);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_setnonblock(IntPtr h,int enable,byte[] error);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_next_ex(IntPtr h,out IntPtr header,out IntPtr packet);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern int pcap_sendpacket(IntPtr h,byte[] packet,int len);
    [DllImport(Lib, CallingConvention=CallingConvention.Cdecl)] static extern void pcap_close(IntPtr h);

    internal static string? Availability(string? deviceId)
    {
        if (!File.Exists(LibraryPath)) return "Npcap non installato.";
        try {
            var text = Marshal.PtrToStringAnsi(pcap_lib_version()) ?? "";
            var m = Regex.Match(text, @"Npcap version (\d+\.\d+)", RegexOptions.IgnoreCase);
            if (!Version.TryParse(m.Groups[1].Value, out var version) || version < new Version(1,83))
                return "Serve Npcap 1.83 o successivo con SendToRx per singola connessione.";
            using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\npcap");
            if (service == null) return "Driver Npcap non disponibile.";
            if (deviceId != null) {
                using var settings = service.OpenSubKey("Parameters");
                var value = settings?.GetValue("SendToRxAdapters");
                var configured = value is string[] names ? string.Join(",",names) : value as string;
                if (configured?.Contains(deviceId,StringComparison.OrdinalIgnoreCase) == true)
                    return "SendToRx è già configurato nel driver per questa scheda. Verificare Npcap.";
            }
            return null;
        } catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or
            EntryPointNotFoundException or UnauthorizedAccessException or IOException or System.Security.SecurityException) {
            return "Npcap non accessibile. Verificare installazione x64 e autorizzazioni.";
        }
    }

    readonly object reader = new();
    // La scrittura sul driver non deve trattenere il lock delle porte QEMU.
    readonly Channel<(byte[] Frame,bool ToHost)> outbound =
        Channel.CreateBounded<(byte[],bool)>(new BoundedChannelOptions(256){
            SingleReader=true,FullMode=BoundedChannelFullMode.DropOldest
        });
    Task? sender;
    IntPtr input, wire, local;
    public int Ipv4Mtu { get; }
    internal WindowsPcap(LanDevice nic)
    {
        try {
            var adapterId=Guid.Parse(nic.Id);
            var adapter=System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SingleOrDefault(n=>Guid.TryParse(n.Id,out var id)&&id==adapterId);
            Ipv4Mtu=adapter?.GetIPProperties().GetIPv4Properties()?.Mtu??1500;
            string name=@"\Device\NPF_"+adapterId.ToString("B").ToUpperInvariant();
            input=Open(name,true);
            wire=Open(name,false);
            local=Open(name,false);
            Local.Require(pcap_setmode(wire,ClearSendToRx)==0 && pcap_setmode(local,SendToRx)==0,
                "Il driver Npcap non supporta la consegna separata a Windows e alla rete di simulazione.");
            Local.Require(pcap_setnonblock(input,1,new byte[256])==0,
                "Impossibile inizializzare la lettura Npcap.");
            sender=Task.Run(async()=>{
                await foreach(var (frame,toHost) in outbound.Reader.ReadAllAsync())
                    if(pcap_sendpacket(toHost?local:wire,frame,frame.Length)!=0)return;
            });
        } catch { Dispose(); throw; }
    }

    static IntPtr Open(string name,bool read)
    {
        var handle=pcap_open_live(name,read?EthernetSwitch.MaxCapture:64,read?1:0,10,new byte[256]);
        Local.Require(handle!=IntPtr.Zero,"Npcap non riesce ad aprire la scheda. Verificare driver, scheda e permessi.");
        try {
            Local.Require(pcap_datalink(handle)==1,"Npcap richiede una scheda Ethernet.");
            Filter(handle,"len < 1");
            return handle;
        } catch { pcap_close(handle); throw; }
    }

    static void Filter(IntPtr handle,string expression)
    {
        const string error="Impossibile impostare il filtro dello switch Npcap.";
        Local.Require(pcap_compile(handle,out var code,expression,1,uint.MaxValue)==0,error);
        try { Local.Require(pcap_setfilter(handle,ref code)==0,error); }
        finally { pcap_freecode(ref code); }
    }

    public void SetStations(IEnumerable<string> stations)
    {
        // Solo MAC derivati dal Manager. Nessun filtro arbitrario dal browser.
        var macs=stations.Select(s=>string.Join(":",Convert.FromHexString(s).Select(b=>b.ToString("x2")))).ToArray();
        string dest=string.Join(" or ",macs.Select(x=>"ether dst "+x));
        string src=string.Join(" or ",macs.Select(x=>"ether src "+x));
        lock(reader) Filter(input,macs.Length==0 ? "len < 1" :
            $"(ether multicast or {dest}) and not ({src})");
    }

    public byte[]? Receive()
    {
        lock(reader) {
            Local.Require(sender?.IsCompleted==false,"Trasmissione Npcap interrotta.");
            int rc=pcap_next_ex(input,out var header,out var ptr);
            if(rc==0)return null;
            Local.Require(rc==1,"Lettura Npcap interrotta.");
            // timeval di Windows usa due LONG anche nel processo a 64 bit.
            int length=Marshal.ReadInt32(header,8);
            if(length<14||length>EthernetSwitch.MaxCapture||length!=Marshal.ReadInt32(header,12))return null;
            var bytes=new byte[length];
            Marshal.Copy(ptr,bytes,0,length);
            return bytes;
        }
    }

    public void Send(byte[] frame,bool toHost)
    {
        Local.Require(outbound.Writer.TryWrite((frame,toHost)),"Switch Npcap in chiusura.");
    }

    public void Dispose()
    {
        outbound.Writer.TryComplete();
        // Non chiudere un handle coinvolto in una chiamata nativa bloccata.
        // In tal caso il processo dello switch rilascia gli handle all’uscita.
        if(sender!=null && !sender.IsCompleted && Task.WaitAny([sender],2000)<0)return;
        foreach(var handle in new[]{input,wire,local})if(handle!=IntPtr.Zero)pcap_close(handle);
        input=wire=local=IntPtr.Zero;
    }
}
