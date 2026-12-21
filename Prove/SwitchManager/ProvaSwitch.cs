// Due QEMU Siemens senza dischi, CPU e TAP. Solo la porta verso Npcap
// viene sostituita da code in memoria. Nessuna interfaccia Windows aperta.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace AbtSim;
internal static partial class ProvaSwitch
{
    const string A="02000000000A", B="02000000000B", Windows="02000000000C", Banco="02000000000D";
    const string Tutti="FFFFFFFFFFFF", Multicast="01005E0000FA";
    static readonly LanDevice Scheda=new(Guid.NewGuid().ToString("D"),"Prova","",true,Windows);
    sealed class BancoFittizio : ISwitchWire
    {
        public int Ipv4Mtu { get; init; }=1500;
        internal readonly ConcurrentQueue<byte[]> Input=new();
        internal readonly BlockingCollection<(byte[] Dati,bool Locale)> Output=new();
        internal string[] Mac=[];
        public byte[]? Receive()=>Input.TryDequeue(out var frame)?frame:null;
        public void Send(byte[] frame,bool toHost)=>Output.Add((frame,toHost));
        public void SetStations(IEnumerable<string> macs)=>Volatile.Write(ref Mac,macs.ToArray());
        public void Dispose(){}
        internal void Ricevuto(byte[] frame,bool locale)
        {
            Verifica(Output.TryTake(out var r,3000)&&r.Locale==locale&&frame.SequenceEqual(r.Dati),"Uscita errata o mancante");
        }
    }

    static void Verifica(bool ok,string errore){if(!ok)throw new InvalidOperationException(errore);}
    static byte[] Frame(string src,string dst)=>Convert.FromHexString(dst+src+"88B5"+new string('1',92));

    public static int Main(string[] args)
    {
        if(args.Length!=0 && args is not ["--solo-lso"] and not ["--solo-indirizzi"])return 2;
        try {
            if(args is ["--solo-indirizzi"]){ProvaIndirizzi();return 0;}
            ProvaSegmentazione();
            if(args.Length!=0)return 0;
            ProvaIndirizzi();
            var banco=new BancoFittizio();
            var server=new SwitchHost((id,mac)=>{
                Verifica(id==Scheda.Id&&mac==Windows,"Interfaccia errata");
                return (banco,Windows);
            });
            var fine=server.Listen(Scheda.Id);
            using(var a=new CollegamentoQemu(A)){
                using(var b=new CollegamentoQemu(B)){
                    void NessunaCopia()=>Verifica(!a.AltriDati()&&!b.AltriDati()&&banco.Output.Count==0,"Copia aggiuntiva o disconnessione");
                    Verifica(Volatile.Read(ref banco.Mac).Order().SequenceEqual(new[]{A,B}),"Filtro MAC inatteso");
                    var ab=Frame(A,B);a.Invia(ab);b.Ricevuto(ab);NessunaCopia();
                    var annuncio=Arp(A,"192.0.2.10");a.Invia(annuncio);
                    b.Ricevuto(annuncio);banco.Ricevuto(annuncio,true);banco.Ricevuto(annuncio,false);
                    Verifica(a.Ip=="192.0.2.10"&&b.Ip==null,"Indirizzo ARP non isolato per AS");
                    var ipB=Ipv4(B,A,"192.0.2.11");b.Invia(ipB);a.Ricevuto(ipB);NessunaCopia();
                    Verifica(a.Ip=="192.0.2.10"&&b.Ip=="192.0.2.11","Indirizzo del destinatario alterato");
                    a.Invia(Ipv4(B,A,"192.0.2.99"));NessunaCopia();
                    Verifica(a.Ip=="192.0.2.10"&&b.Ip=="192.0.2.11","Accettato MAC di altra AS");
                    Console.WriteLine("OK  IP attuale separato per porta QEMU e frame inalterati");
                    var win=Frame(Windows,B);banco.Input.Enqueue(win);b.Ricevuto(win);NessunaCopia();
                    var locale=Frame(B,Windows);b.Invia(locale);banco.Ricevuto(locale,true);NessunaCopia();
                    var esterno=Frame(A,Banco);a.Invia(esterno);banco.Ricevuto(esterno,false);NessunaCopia();
                    var versoA=Frame(Banco,A);banco.Input.Enqueue(versoA);a.Ricevuto(versoA);NessunaCopia();
                    Console.WriteLine("OK  QEMU A e B, unicast tra VM, Windows locale e banco fittizio");
                    var gruppo=Frame(A,Tutti);a.Invia(gruppo);b.Ricevuto(gruppo);
                    banco.Ricevuto(gruppo,true);banco.Ricevuto(gruppo,false);
                    banco.Input.Enqueue(gruppo);banco.Input.Enqueue(gruppo);NessunaCopia();
                    var m=Frame(Banco,Multicast);banco.Input.Enqueue(m);a.Ricevuto(m);b.Ricevuto(m);
                    banco.Input.Enqueue(Frame(Banco,Windows));a.Invia(Frame(B,Tutti));NessunaCopia();
                    Console.WriteLine("OK  Broadcast, multicast, esclusione delle copie e rifiuto MAC sorgente estraneo");
                }
                Verifica(SpinWait.SpinUntil(()=>Volatile.Read(ref banco.Mac).SequenceEqual(new[]{A}),3000),"Porta B non rilasciata");
                var f=Frame(A,Windows);a.Invia(f);banco.Ricevuto(f,true);
                Console.WriteLine("OK  Chiusura della seconda VM con la prima ancora collegata");
            }
            Verifica(fine.Wait(6000)&&fine.Result==0&&banco.Mac.Length==0,"Switch ancora attivo");
            Console.WriteLine("OK  Rilascio dell’ultima porta e arresto dello switch");
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e.GetType().Name+" · "+e.Message);return 1;}
    }
    sealed class CollegamentoQemu : IDisposable
    {
        readonly Process processo;
        readonly SwitchConnection porta;
        readonly TcpClient latoTerminale;
    
        public CollegamentoQemu(string mac)
        {
            porta=SwitchConnection.Open(Scheda,mac[2..].PadRight(64,'0'));
            using var t = new TcpListener(IPAddress.Loopback, 0);
    
            t.Start(1);
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"Siemens\Desigo\ABT\VirtualDevice\qemu\qemu-system-arm.exe");
            var avvio = new ProcessStartInfo(exe) {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = {
                    "-machine", "none", "-display", "none", "-nodefaults", "-no-user-config", "-monitor", "stdio",
                    "-netdev", $"socket,id=n0,connect=127.0.0.1:{porta.Port}",
                    "-netdev", "hubport,id=h0,hubid=0,netdev=n0",
                    "-netdev", $"socket,id=n1,connect={t.LocalEndpoint}",
                    "-netdev", "hubport,id=h1,hubid=0,netdev=n1"
                }
            };
            processo = Process.Start(avvio) ?? throw new InvalidOperationException("Avvio QEMU fallito");
            try {
                porta.Attach(processo.Id);
                latoTerminale = Accetta(t);
            }
            catch { Dispose(); throw; }
        }
    
        static TcpClient Accetta(TcpListener listener)
        {
            using var attesa = new CancellationTokenSource(5000);
            var client = listener.AcceptTcpClientAsync(attesa.Token).AsTask().GetAwaiter().GetResult();
            listener.Stop();
            client.NoDelay = true;
            client.ReceiveTimeout = client.SendTimeout = 3000;
            return client;
        }
    
        static void Scrivi(TcpClient porta, byte[] dati)
        {
            Span<byte> prefisso = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(prefisso, dati.Length);
            porta.GetStream().Write(prefisso[..2]); porta.GetStream().Write(prefisso[2..]);
            porta.GetStream().Write(dati);
        }
    
        static byte[] Leggi(TcpClient porta)
        {
            Span<byte> prefisso = stackalloc byte[4];
            porta.GetStream().ReadExactly(prefisso);
            var n = BinaryPrimitives.ReadInt32BigEndian(prefisso);
            if (n is < 14 or > 1518) throw new InvalidDataException("Lunghezza errata");
            var dati = new byte[n];
            porta.GetStream().ReadExactly(dati);
            return dati;
        }
    
        public string? Ip=>porta.CurrentIp;
        public void Invia(byte[] dati) => Scrivi(latoTerminale, dati);
        public void Ricevuto(byte[] atteso) => Verifica(Leggi(latoTerminale).SequenceEqual(atteso),"Frame alterato");
        public bool AltriDati() => latoTerminale.Client.Poll(80000, SelectMode.SelectRead);
    
        public void Dispose()
        {
            porta.Dispose();
            latoTerminale?.Dispose();
            try {
                if (!processo.HasExited) processo.StandardInput.WriteLine("quit");
            } catch (IOException) { }
            finally {
                if (!processo.WaitForExit(3000)) {
                    processo.Kill();
                    processo.WaitForExit(3000);
                }
                processo.Dispose();
            }
        }
    }
}
