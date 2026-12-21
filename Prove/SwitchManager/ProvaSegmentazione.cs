using static System.Buffers.Binary.BinaryPrimitives;

namespace AbtSim;

internal static partial class ProvaSwitch
{
    // Solo dati sintetici. Con --solo-lso non si aprono né QEMU né socket.
    static void ProvaSegmentazione()
    {
        var banco=new BancoFittizio();
        using var hub=new EthernetSwitch(banco,Windows);
        var porta=hub.Join(A);
        var altra=hub.Join(B);

        void Prova(string nome,int dati,bool lunghezzaZero,bool timestamp,byte flag)
        {
            var originale=FrameTcp(Windows,dati,lunghezzaZero,timestamp,flag);
            hub.Forward(null,(byte[])originale.Clone());
            int intestazioneTcp=timestamp?32:20;
            int mss=timestamp?1448:1460;
            int offset=0;
            do {
                int dimensione=Math.Min(mss,dati-offset);
                bool ultimo=offset+dimensione==dati;
                string caso=$"{nome} a offset {offset}, ";
                if(!porta.TryRead(out var segmento))throw new InvalidOperationException(caso+"segmento mancante");
                Verifica(segmento.Length==34+intestazioneTcp+dimensione,caso+"dimensione Ethernet errata");
                var ip=segmento.AsSpan(14,20);
                var tcp=segmento.AsSpan(34);
                Verifica(segmento.AsSpan(0,16).SequenceEqual(originale.AsSpan(0,16)) &&
                    ip[6..10].SequenceEqual(originale.AsSpan(20,4)) &&
                    ip[12..].SequenceEqual(originale.AsSpan(26,8)),caso+"MAC o intestazione IPv4 alterati");
                Verifica(ReadUInt16BigEndian(ip[2..])==20+tcp.Length,caso+"lunghezza IPv4 errata");
                Verifica(tcp[..4].SequenceEqual(originale.AsSpan(34,4)) &&
                    tcp[8..13].SequenceEqual(originale.AsSpan(42,5)) &&
                    tcp[14..16].SequenceEqual(originale.AsSpan(48,2)) &&
                    tcp[18..intestazioneTcp].SequenceEqual(originale.AsSpan(52,intestazioneTcp-18)),
                    caso+"intestazione o opzioni TCP alterate");
                Verifica(ReadUInt32BigEndian(tcp[4..])==unchecked(0xfffffe00u+(uint)offset),caso+"sequenza TCP errata");
                Verifica(tcp[13]==(ultimo?flag:0x10),caso+"flag TCP errati");
                Verifica(SommaInternet(ip)==0xffff,caso+"checksum IPv4 errato");
                int pseudo=SommaInternet(ip[12..])+6+tcp.Length;
                Verifica(SommaInternet(tcp,pseudo)==0xffff,caso+"checksum TCP errato");
                Verifica(tcp[intestazioneTcp..].SequenceEqual(originale.AsSpan(34+intestazioneTcp+offset,dimensione)),
                    caso+"dati TCP persi, duplicati o alterati");
                offset+=dimensione;
            }while(offset<dati);
            Verifica(!porta.TryRead(out _)&&!altra.TryRead(out _)&&banco.Output.Count==0,nome+", copia inattesa");
        }

        // Il primo caso riproduce il formato osservato, 13 194 byte inclusa Ethernet.
        Prova("LSOv2",9*1460,true,false,0x18);
        Prova("LSOv2 da 64 KiB",65536,true,false,0x18);
        Prova("LSO con timestamp e FIN",2*1448+37,true,true,0x19);
        Prova("Lunghezza IPv4 esplicita",1461,false,false,0x10);
        Prova("MTU esatta",1460,false,false,0x18);
        Prova("TCP breve",43,false,true,0x18);
        Prova("ACK senza dati",0,false,false,0x10);

        // Lo switch non deve correggere i checksum delle copie provenienti dal banco.
        var esterno=FrameTcp(Banco,131,false,false,0x18);
        hub.Forward(null,(byte[])esterno.Clone());
        Verifica(porta.TryRead(out var copia)&&copia.SequenceEqual(esterno)&&!porta.TryRead(out _)&&
            !altra.TryRead(out _)&&banco.Output.Count==0,"Trama esterna modificata, smarrita o duplicata");
        // Per una scheda con MTU ridotta adattare ogni segmento, opzioni incluse.
        using var ridotta=new EthernetSwitch(new BancoFittizio{Ipv4Mtu=1400},Windows);
        var uscita=ridotta.Join(A);
        ridotta.Forward(null,FrameTcp(Windows,1350,true,true,0x18));
        Verifica(uscita.TryRead(out var primo)&&primo.Length==1414&&
            uscita.TryRead(out var ultimo)&&ultimo.Length==68&&!uscita.TryRead(out _),"MTU della scheda ignorata");

        var tronco=FrameTcp(Windows,3000,false,false,0x18);
        hub.Forward(null,tronco[..^1]);
        var invalido=FrameTcp(Windows,3000,true,false,0x18);
        invalido[46]=0; // Data Offset TCP inferiore a cinque parole
        hub.Forward(null,invalido);
        Verifica(!porta.TryRead(out _)&&!altra.TryRead(out _)&&banco.Output.Count==0,"Blocco TCP non valido inoltrato");
        Console.WriteLine("OK  Segmentazione TCP/IPv4, sequenza, opzioni, flag, checksum e isolamento del banco");
    }

    static byte[] FrameTcp(string origine,int dati,bool lunghezzaZero,bool timestamp,byte flag)
    {
        int intestazione=timestamp?32:20;
        var frame=new byte[34+intestazione+dati];
        Convert.FromHexString(A+origine+"0800").CopyTo(frame,0);
        // Indirizzi di documentazione e checksum incompleti come prima dell'offload.
        Convert.FromHexString("45000000005B400080060000C0000201C0000202").CopyTo(frame,14);
        if(!lunghezzaZero)WriteUInt16BigEndian(frame.AsSpan(16),(ushort)(frame.Length-14));
        Convert.FromHexString("C00101BBFFFFFE00123456785010FA0055AA0000").CopyTo(frame,34);
        if(timestamp)Convert.FromHexString("0101080A1020304050607080").CopyTo(frame,54);
        frame[46]=(byte)(intestazione<<2);
        frame[47]=flag;
        new Random(2718).NextBytes(frame.AsSpan(34+intestazione));
        return frame;
    }

    // Verifica il complemento a uno includendo il checksum ricevuto.
    static int SommaInternet(ReadOnlySpan<byte> bytes,int somma=0)
    {
        for(int i=0;i<bytes.Length;i++)somma+=bytes[i]<<((i&1)==0?8:0);
        while(somma>65535)somma=(somma&65535)+(somma>>16);
        return somma;
    }
}
