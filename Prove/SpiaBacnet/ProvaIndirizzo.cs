using System.Collections.Concurrent;
using System.Net;

namespace AbtSim;

// Nessuna scheda di rete. Sia le risposte sia la cache dei vicini sono simulate.
internal static class ProvaIndirizzo
{
    const string Dhcp="192.0.2.25", Auto="169.254.2.3", Assigned="198.51.100.15";
    static readonly string Id=new('A',64), Mac=Firmware.Mac(Id);
    static void Check(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException(detail);
    }

    internal static void Verifica()
    {
        var old=(7,Mac,IPAddress.Parse(Dhcp),4);
        var auto=(7,Mac,IPAddress.Parse(Auto),5);
        var next=(7,Mac,IPAddress.Parse(Assigned),5);
        Check(TapAddress.Select(7,Mac,[auto,old])==Auto,"Il vicino scaduto è stato dato per attuale");
        Check(TapAddress.Select(7,Mac,[auto,old],true)==Dhcp,"Manca il candidato DHCP");
        Check(TapAddress.Select(7,Mac,[auto,old,next],true)==Assigned,"Nuovo IP raggiungibile trascurato");
        Check(TapAddress.Select(7,Mac,[old,(7,Mac,next.Item3,4)],true)==null,"IP obsoleto ambiguo");
        Check(TapAddress.Select(7,Mac,[auto,(8,Mac,old.Item3,4),(7,"02:00:00:00:00:01",old.Item3,4),
            (7,Mac,old.Item3,1),(7,Mac,old.Item3,0)],true)==null,"Vicino non ammissibile");

        var guest=new GuestAddress(Mac);
        void Observe(string ip,long at)
        {
            var frame=new byte[34];
            Convert.FromHexString(Mac.Replace(":","")).CopyTo(frame,6);
            frame[12]=8;frame[14]=0x45;frame[17]=20;
            IPAddress.Parse(ip).GetAddressBytes().CopyTo(frame,26);
            guest.Observe(frame,at);
        }
        Observe(Dhcp,0);Observe(Auto,120001);
        Check(guest.Read(120002)==Auto && guest.PrimaryHint()==Dhcp,"Perdita dell'IP Npcap dopo 120 s");
        Observe(Assigned,120003);
        Check(guest.PrimaryHint()==Assigned,"IP del worker rimasto al DHCP dopo Assign");
        guest.Clear();
        Check(guest.PrimaryHint()==null,"Il suggerimento del worker ha superato un riavvio");

        Run(false);Run(true);
        Console.WriteLine("OK  Spia Windows TAP e Npcap, DHCP, Auto-IP, cache, nuova sessione, Assign e MAC");
    }

    static void Run(bool npcap)
    {
        var vm=new Session{Npcap=npcap,DeviceId=Guid.NewGuid().ToString(),Tap=npcap?null:1};
        TapRow? link=npcap?null:new TapRow(1,"ABTSimTAP01","used",null,null,null,false,"");
        var station=new Station("Test","Test","Test",900001,Assigned);
        var calls=new ConcurrentQueue<BacnetWatch.Target>();
        var reads=new ConcurrentQueue<int>();
        long now=0;
        string? hint=null;
        string? responds=Dhcp;
        string reply="unassigned";
        Task<BacnetWatch.Sample> Probe(BacnetWatch.Target target,BacnetWatch.SerialCheck serial,CancellationToken cancel)
        {
            calls.Enqueue(target);
            var state=target.Ip==responds?reply:"offline";
            int? instance=serial.InstanceFor(target,state);
            if(instance.HasValue)reads.Enqueue(instance.Value);
            return Task.FromResult(new BacnetWatch.Sample(now,new(state,state+" "+target.Ip),
                instance==null?null:"QA-"+instance,instance!=null));
        }
        using var watch=new BacnetWatch(()=>now,Probe,(_,_)=>hint);
        string? current=null;
        BacnetWatch.Lamp Read(string? ip,string state="running")=>watch.Read(Id,state,vm,link,station,ip,out current);
        void Expect(string? ip,string state,string? currentIp,params string[] targets)
        {
            now+=130000;
            Check(SpinWait.SpinUntil(()=>Read(ip).State==state,2500),"Manca lo stato "+state+" su "+ip);
            Check(current==currentIp,"IP visualizzato "+current+" atteso "+currentIp);
            Check(calls.Select(x=>x.Ip).SequenceEqual(targets),
                $"Npcap {npcap} passo {now/130000} destinazioni attese {string.Join(", ",targets)} ricevute {string.Join(", ",calls.Select(x=>x.Ip))}");
            Check(calls.All(x=>x.Session==vm.Token&&x.Tap!=npcap&&x.GuestMac==Mac&&
                x.Device==vm.DeviceId&&x.RequestInstance==BacnetWatch.Wildcard),"Controllo identità errato");
            calls.Clear();
        }

        Expect(Dhcp,"unassigned",Dhcp,Dhcp);
        Check(vm.SerialNumber=="QA-4194303","Seriale pre-Assign non memorizzato");
        Expect(Auto,"unassigned",Dhcp,Dhcp);
        Expect(null,"unassigned",Dhcp,Dhcp);
        Check(reads.SequenceEqual([BacnetWatch.Wildcard]),"Seriale riletto a ogni verifica");
        reply="online";
        Expect(Dhcp,"online",Dhcp,Dhcp);
        Check(vm.SerialNumber=="QA-900001"&&reads.SequenceEqual([BacnetWatch.Wildcard,900001]),
            "Mancata rilettura dopo Assign a IP invariato");
        reply="unassigned";
        Expect(Dhcp,"unassigned",Dhcp,Dhcp);
        Check(vm.SerialNumber=="QA-4194303","Mancata rilettura dopo Clear Device");
        responds=Assigned;reply="online";
        Expect(Assigned,"online",Assigned,Assigned);
        Expect(Auto,"online",Assigned,Assigned);
        responds=null;
        Expect(Auto,"offline",Auto,Assigned,Auto);
        vm.Token=Guid.NewGuid().ToString("N");
        Expect(Auto,"offline",Auto,Auto);

        // Riavvio dell'Helper, anche con worker precedente senza suggerimento.
        watch.Forget(Id);
        hint=Dhcp;responds=Dhcp;reply="unassigned";
        Expect(Auto,"unassigned",Dhcp,Dhcp);
        hint=null;
        if(npcap){
            watch.Forget(Id);
            vm.PrimaryHint=Dhcp;
            Expect(Auto,"unassigned",Dhcp,Dhcp);
            vm.PrimaryHint=null;
        }
        responds=Auto;
        Expect(Auto,"unassigned",Auto,Dhcp,Auto);
        Check(Read(Auto,"paused").State=="paused"&&current==null,"VM in pausa");
        Expect(Auto,"unassigned",Auto,Auto);
        Check(Read(Auto,"stopped").State=="off"&&current==null,"VM ferma");

        foreach(var first in new[]{"unassigned","busy"}){
            vm.BootUtc=DateTime.UtcNow.Ticks;
            responds=Dhcp;reply=first;
            Expect(Dhcp,first,Dhcp,Dhcp);
            responds=null;
            Expect(Dhcp,"offline",Dhcp,Dhcp);
            Expect(Assigned,"offline",Assigned,Assigned);
            watch.Forget(Id);
        }
    }
}
