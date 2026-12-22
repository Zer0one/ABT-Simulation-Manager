// dotnet run --project Prove/SpiaBacnetLinux -c Release
// Solo dati sintetici e tempo simulato. Nessun accesso a TAP o servizi.
using System.Security.Cryptography;
using System.Text;
namespace AbtSim;

internal sealed record Station(string Id,string Code,string Model,int? Instance,string? Ip,string? Description=null,int? UdpPort=47808);
internal static class Projects { internal const int MaxDescription=512; }
internal static class Local
{
    internal static void Require(bool ok,string error){if(!ok)throw new InvalidOperationException(error);}
    internal static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    internal static string Root=>throw new NotSupportedException();
}
internal static class PrivateSettings
{
    internal static T? Load<T>(string file) where T:class=>throw new NotSupportedException();
    internal static void Save<T>(string file,T value)=>throw new NotSupportedException();
}

internal static class ProvaMonitor
{
    public static void Verifica()
    {
        const string tap="ABTSimTAP01",mac="02:00:00:00:00:0A",auto="169.254.2.3";
        Local.Require(BacnetObserver.ValidTap(tap)&&BacnetObserver.ValidTap("ABTSimTAP25")&&
            !BacnetObserver.ValidTap("ABTSimTAP00")&&BacnetObserver.ValidTap("ABTSimTAP26")&&
            BacnetObserver.ValidTap("ABTSimTAP100")&&BacnetObserver.ValidTap("ABTSimTAP9999")&&
            !BacnetObserver.ValidTap("ABTSimTAP0001")&&!BacnetObserver.ValidTap("ABTSimTAP10000")&&
            !BacnetObserver.ValidTap("eth0"),"Filtro TAP");
        Local.Require(TapPool.Next(Enumerable.Range(1,25),_=>false)==26 &&
            TapPool.Next([1,3,5],name=>name=="ABTSimTAP02")==4,"Numerazione TAP e riserve");
        var target=new BacnetMonitor.Target("sessione",tap,"br-abt",mac,900001,47808);
        var sample=new BacnetObserver.Observation("sessione",mac,auto,3,2000);
        Local.Require(BacnetMonitor.Observed(target,sample,3,2100)?.ToString()==auto,"Auto-IP assente");
        foreach(var wrong in new[]{sample with{Owner="vecchia"},sample with{Mac="02:00:00:00:00:0B"},
            sample with{Index=4},sample with{Ip="127.0.0.1"},sample with{Ip="0.0.0.0"},sample with{Ip="::1"},
            sample with{At=5000}})
            Local.Require(BacnetMonitor.Observed(target,wrong,3,2100)==null,"Indirizzo non attribuibile alla AS");
        Local.Require(BacnetMonitor.Observed(target,sample,3,15000)==null,"Rilevamento scaduto");
        var bytes=Convert.FromHexString("02000000000A");
        var discover=new byte[342];
        Convert.FromHexString("FFFFFFFFFFFF02000000000A080045000148000000004011000000000000FFFFFFFF0044004301340000")
            .CopyTo(discover,0);
        var none=sample with{Ip=null,Dhcp=true};
        Local.Require(BacnetObserver.DhcpRequest(discover,bytes)&&
            BacnetMonitor.WaitingDhcp(target,none,3,2100)&&BacnetMonitor.Observed(target,none,3,2100)==null&&
            !BacnetMonitor.WaitingDhcp(target,none,3,15000)&&!BacnetMonitor.WaitingDhcp(target,none,4,2100)&&
            !BacnetMonitor.WaitingDhcp(target,none with{Owner="vecchia"},3,2100),"Richiesta DHCP non attribuita alla TAP");
        foreach(int i in new[]{11,12,14,16,20,23,26,34,35,37,39}){
            var bad=(byte[])discover.Clone();bad[i]++;
            Local.Require(!BacnetObserver.DhcpRequest(bad,bytes),"DHCP accettato con campo errato "+i);
        }
        Local.Require(!BacnetObserver.DhcpRequest(discover[..41],bytes),"DHCP troncato");
        var noIp=new GuestAddress(mac);
        noIp.Observe(discover,100);
        Local.Require(noIp.Read(100)==null,"Indirizzo 0.0.0.0 attribuito alla AS");
        var table=new byte[16];
        bytes.CopyTo(table,0);table[6]=3;
        Local.Require(BacnetMonitor.MatchesPort(table,bytes,3)&&!BacnetMonitor.MatchesPort(table,bytes,4)&&
            !BacnetMonitor.MatchesPort(table[..15],bytes,3),"Tabella MAC bridge");
        table[7]=1;
        Local.Require(!BacnetMonitor.MatchesPort(table,bytes,3),"MAC bridge accettato come VM");
        var observation=new GuestAddress(mac);
        observation.Observe(Convert.FromHexString("FFFFFFFFFFFF02000000000A0806000108000604000102000000000AA9FE0203000000000000C0000201"),0);
        Local.Require(observation.Read(100)==auto,"Auto-IP in ARP");
        var frame=new byte[1500];
        Convert.FromHexString("FFFFFFFFFFFF02000000000A0800450005CE0000000040010000C000020BC0000201").CopyTo(frame,0);
        observation.Observe(frame,200);
        Local.Require(observation.Read(300)=="192.0.2.11"&&observation.Read(120200)==null,"IPv4 osservato o scadenza");
        const string primary="192.0.2.11",assigned="192.0.2.10";
        observation.Observe(Convert.FromHexString("FFFFFFFFFFFF02000000000A0806000108000604000102000000000AA9FE0203000000000000C0000201"),120250);
        Local.Require(observation.Read(120300)==auto && observation.PrimaryHint()==primary,
            "L'Auto-IP ha cancellato il primario o l'indirizzo scaduto è stato restituito come attuale");
        string? Hint(BacnetObserver.Observation? o,params string[] rows)=>
            BacnetMonitor.Candidate(target,o,3,121000,rows)?.ToString();
        var fallback=sample with{At=120500,PrimaryHint=observation.PrimaryHint()};
        var row=primary+" 0x1 0x2 "+mac.ToLowerInvariant()+" * br-abt";
        Local.Require(Hint(fallback)==primary && Hint(fallback with{Ip=null})==primary &&
            Hint(fallback with{Ip=assigned},row)==null,"Precedenza indirizzo DHCP, scadenza e Assign");
        foreach(var invalid in new[]{fallback with{Mac="02:00:00:00:00:0B"},fallback with{Index=5},
            fallback with{Owner="vecchia"},fallback with{At=100},fallback with{At=122000},fallback with{Dhcp=true,Ip=null}})
            Local.Require(Hint(invalid,row)==null,"Candidato di sessione diversa, scaduta o in attesa DHCP");
        foreach(var invalid in new[]{auto,"0.0.0.0","127.0.0.1","224.0.0.1","::1","not-an-ip"})
            Local.Require(Hint(fallback with{PrimaryHint=invalid})==null,"Candidato non valido "+invalid);
        Local.Require(Hint(null,row)==primary && Hint(fallback with{PrimaryHint=null},row.Replace(primary,auto),row)==primary,
            "Riavvio Helper senza IP recente");
        Local.Require(Hint(null,row.Replace("br-abt","br-other"))==null && Hint(null,row.Replace("0x2","0x0"))==null &&
            Hint(null,row.Replace(":0a",":0b"))==null && Hint(null,row,row.Replace(primary,assigned))==null,
            "Candidato ARP ambiguo, incompleto o appartenente a un altro dispositivo");
        frame[29]=10;
        observation.Observe(frame,121001);
        Local.Require(observation.PrimaryHint()==assigned && observation.Read(121002)==assigned,"Nuovo primario dopo Assign");
        observation.Clear();
        Local.Require(observation.PrimaryHint()==null && observation.Read(121003)==null,"Candidato sopravvissuto alla sessione");
        Console.WriteLine("OK  Linux, primario scaduto, Auto-IP simultaneo, verifica ARP, riavvio e cambio IP");

        long now=0;
        var pending=new TaskCompletionSource<BacnetMonitor.Sample>(TaskCreationOptions.RunContinuationsAsynchronously);
        string reply="offline";
        using var monitor=new BacnetMonitor(()=>now,(_,_,cancel)=>now==0?pending.Task.WaitAsync(cancel):
            Task.FromResult(new BacnetMonitor.Sample(now,new(reply,reply,"192.0.2.11",
                reply switch {"online"=>"test","unassigned"=>"pre",_=>null}),reply is "online" or "unassigned")));
        var station=new Station("Dev_QA","AS900001","PXC7.E400L",900001,"192.0.2.10");
        BacnetMonitor.Indicator Read(string state="running")=>monitor.Read(Local.Hash("QA"),state,"token",tap,"br-abt",station);
        Local.Require(Read("stopped").State=="off"&&Read().State=="starting","Read bloccante o stato iniziale errato");
        pending.SetResult(new(0,new("offline","nessuna risposta",auto)));
        Local.Require(SpinWait.SpinUntil(()=>Read().CurrentIp==auto,2000)&&Read().State=="starting","Tempo d'avvio");
        void WaitFor(string expected){
            Read();
            Local.Require(SpinWait.SpinUntil(()=>Read().State==expected,2000),"Stato atteso "+expected);
        }
        now=300001;WaitFor("offline");
        reply="unassigned";now+=5000;WaitFor("unassigned");
        Local.Require(Read().SerialNumber=="pre","Manca il seriale BACnet prima di Assign");
        reply="busy";now+=5000;WaitFor("busy");
        Local.Require(Read().SerialNumber=="pre","Seriale perso dopo Device Busy");
        reply="online";now+=5000;WaitFor("online");
        Local.Require(Read().SerialNumber=="test"&&Read().CurrentIp!=station.Ip,"Seriale o IP della AS");
        reply="offline";now+=5000;WaitFor("offline");
        monitor.Suspend(Local.Hash("QA"));
        Local.Require(Read("paused") is { State:"paused", SerialNumber:"test", CurrentIp:null } &&
            Read().SerialNumber=="test","Seriale BACnet perso durante pausa e ripresa");
        Local.Require(monitor.Read(Local.Hash("QA"),"running","token2",tap,"br-abt",station).SerialNumber==null,
            "Seriale BACnet ereditato da un'altra sessione");
        reply="online";now+=5000;WaitFor("online");
        monitor.Forget(Local.Hash("QA"));
        Local.Require(Read().SerialNumber==null,"Seriale BACnet ancora presente dopo il riavvio");
        now+=5000;WaitFor("online");
        Local.Require(Read("stopped") is { CurrentIp:null, SerialNumber:null } && Read().SerialNumber==null,
            "Seriale BACnet rimasto dopo l'arresto");
        Console.WriteLine("OK  Linux, identità TAP/MAC, DHCP, Auto-IP, scadenze, avvio, busy, online e arresto");
    }
}
