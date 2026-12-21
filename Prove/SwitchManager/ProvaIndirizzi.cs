using System.Net;

namespace AbtSim;

internal static partial class ProvaSwitch
{
    static byte[] Arp(string mac,string ip)
    {
        var frame=Convert.FromHexString(Tutti+mac+"08060001080006040001"+mac+"00000000000000000000C0000201");
        IPAddress.Parse(ip).GetAddressBytes().CopyTo(frame,28);
        return frame;
    }

    static byte[] Ipv4(string mac,string dest,string ip)
    {
        var frame=Convert.FromHexString(dest+mac+"080045000014000000004001000000000000C0000201");
        IPAddress.Parse(ip).GetAddressBytes().CopyTo(frame,26);
        return frame;
    }

    static void ProvaIndirizzi()
    {
        var address=new GuestAddress("02:00:00:00:00:0A");
        var arp=Arp(A,"192.0.2.10");
        for(int i=0;i<arp.Length;i++)address.Observe(arp.AsSpan(0,i),0);
        address.Observe(Arp(A,"0.0.0.0"),0);
        address.Observe(Arp(B,"192.0.2.99"),0);
        var foreign=Arp(A,"192.0.2.80");foreign[27]=11;address.Observe(foreign,0);
        foreach(var ip in new[]{"0.0.0.0","127.0.0.1","224.0.0.1","255.255.255.255"})
            address.Observe(Ipv4(A,B,ip),0);
        Verifica(address.Read(0)==null,"Accettato IP non valido");
        address.Observe(Arp(A,"169.254.2.3"),10);
        Verifica(address.Read(10)=="169.254.2.3","Auto-IP assente");
        address.Observe(arp,100);
        address.Observe(Ipv4(A,B,"169.254.2.3"),200);
        Verifica(address.Read(200)=="192.0.2.10","Priorità Auto-IP errata");
        address.Observe(Ipv4(A,B,"192.0.2.14"),300);
        Verifica(address.Read(300)=="192.0.2.14","IP non aggiornato");
        Verifica(address.Read(120300)==null,"Indirizzo scaduto");
        arp[21]=2;address.Observe(arp,130000);
        Verifica(address.Read(130000)=="192.0.2.10","Risposta ARP ignorata");
        address.Clear();
        Verifica(address.Read(130001)==null,"Indirizzo precedente al riavvio");

        const string mac="02:00:00:00:00:0A";
        var good=(3,mac,IPAddress.Parse("192.0.2.25"),5);
        var other=IPAddress.Parse("192.0.2.26");
        Verifica(TapAddress.Select(3,mac,[(4,mac,other,5),(3,"02:00:00:00:00:0B",other,5),
            (3,mac,other,4),(3,mac,IPAddress.Parse("169.254.2.3"),5),good,good])=="192.0.2.25","Selezione TAP errata");
        Verifica(TapAddress.Select(3,mac,[good,(3,mac,other,5)])==null,"Indirizzo TAP ambiguo");
        Verifica(TapAddress.Select(3,mac,[(3,mac,other,4)])==null,"Indirizzo TAP obsoleto");
        Console.WriteLine("OK  IP attuale, MAC, Auto-IP, cambio, scadenza, riavvio e cache TAP");

        var vm=new Session{DeviceId=Scheda.Id,Npcap=true,Ip="192.0.2.10",CurrentIp="169.254.2.3"};
        var tap=new TapRow(1,"ABTSimTAP01","used",null,null,null,false,"");
        int letture=0;
        string? LeggiTap(string device,string atteso){
            letture++;
            Verifica(device==Scheda.Id && atteso==mac,"Scheda o MAC errati");
            return TapAddress.Select(3,atteso,[good]);
        }
        string? Osservato(string stato,TapRow? porta=null)=>Manager.ObservedIp(stato,vm,porta,mac,LeggiTap);
        Verifica(Osservato("running")=="169.254.2.3","Auto-IP Npcap ignorato prima di Assign");
        vm.CurrentIp=vm.Ip;
        Verifica(Osservato("running")==vm.Ip,"Cambio IP Npcap ignorato dopo Assign");
        vm.CurrentIp=null;
        Verifica(Osservato("running")==null,"IP di progetto preso per IP osservato");
        vm.CurrentIp="192.0.2.14";
        vm.LinkIssue="Ethernet non disponibile";
        Verifica(Osservato("running")==null,"IPv4 Npcap senza collegamento");
        vm.LinkIssue=null;
        foreach(var stato in new[]{"paused","fault","unknown","stopped"})
            Verifica(Osservato(stato)==null,"IPv4 obsoleto con VM "+stato);
        vm.Npcap=false;
        vm.Tap=1;
        Verifica(Osservato("running")==null && Osservato("running",tap with{Number=2})==null &&
            Osservato("running",tap with{Status="blocked"})==null && Osservato("paused",tap)==null &&
            letture==0,"Usata TAP estranea o non disponibile");
        Verifica(Osservato("running",tap)=="192.0.2.25" && letture==1,"Ignorato IP della TAP attiva");
        Console.WriteLine("OK  IP della sessione per BACnet prima e dopo Assign, Npcap e TAP");
    }
}
