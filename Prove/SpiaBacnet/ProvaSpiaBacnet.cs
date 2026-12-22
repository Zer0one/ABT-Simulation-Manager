namespace AbtSim;

// Prova del classificatore sui soli datagrammi in memoria. Nessuna sonda di rete.
internal static class ProvaSpiaBacnet
{
    static int Main()
    {
        try {
            var target=new BacnetWatch.Target("prova","scheda","192.0.2.10",900001,47808);
            var richiesta=BacnetWatch.Request(target.Instance,1);
            if(!richiesta.SequenceEqual(Convert.FromHexString("810A001101040005010C0C020DBBA1194B")))
                throw new InvalidOperationException("ReadProperty per AS900001 non conforme");

            var occupata=Convert.FromHexString("810A000D010050010C91009103");
            // Il ComplexACK riferisce lo stesso identificativo sia nell'oggetto sia nel valore.
            var conferma=Convert.FromHexString("810A0017010030010C0C020DBBA1194B3EC4020DBBA13F");
            int verifiche=0;
            void Verifica(string caso,ReadOnlySpan<byte> risposta,string atteso)
            {
                var spia=BacnetWatch.ClassifyReply(risposta,richiesta,target,"Ethernet");
                if(spia.State!=atteso)
                    throw new InvalidOperationException($"{caso} richiede {atteso}, ricevuto {spia.State}");
                if(atteso=="busy"&&!spia.Detail.Contains("Device Busy",StringComparison.Ordinal))
                    throw new InvalidOperationException("Manca Device Busy nel tooltip");
                verifiche++;
            }

            Verifica("Prima lettura",conferma,"online");
            Verifica("Errore Device Busy",occupata,"busy");
            Verifica("Ripresa della lettura",conferma,"online");

            void Altera(string caso,byte[] originale,int indice,byte valore)
            {
                var copia=(byte[])originale.Clone();
                copia[indice]=valore;
                Verifica(caso,copia,"offline");
            }
            Altera("Errore diverso",occupata,12,4);
            Altera("Classe diversa",occupata,10,1);
            Altera("Altro servizio",occupata,8,15);
            Altera("Altro invoke ID",occupata,7,2);
            Altera("PDU diversa",occupata,6,0x60);
            Altera("Lunghezza BVLC errata",occupata,3,12);
            Altera("Tag della classe errato",occupata,9,0x21);
            Altera("Tag del codice errato",occupata,11,0x21);
            Altera("ACK per altro invoke ID",conferma,7,2);
            Altera("ACK di altro servizio",conferma,8,15);
            Altera("ACK con oggetto diverso",conferma,13,0xa2);
            Altera("ACK con valore diverso",conferma,21,0xa2);
            var altraAs=(byte[])conferma.Clone();
            altraAs[13]=altraAs[21]=0xa2;
            Verifica("ACK completo per AS900002",altraAs,"offline");
            foreach(var trama in new[]{occupata,conferma}){
                for(int n=0;n<trama.Length;n++)
                    Verifica($"Trama troncata a {n} di {trama.Length} byte",trama.AsSpan(0,n),"offline");
                Verifica("Byte in eccesso",[..trama,0],"offline");
            }
            Console.WriteLine($"OK  {verifiche} verifiche della spia BACnet, inclusa la sequenza online, busy, online");
            VerificaAssign(target,occupata,conferma,altraAs);
            VerificaSeriale();
#if ABT_LINUX
            ProvaMonitor.Verifica();
#else
            ProvaIndirizzo.Verifica();
#endif
            return 0;
        }catch(Exception e){
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    static void VerificaAssign(BacnetWatch.Target project,byte[] busy,byte[] expected,byte[] other)
    {
        var target=project with{GuestMac="02:00:00:00:00:0A",Ip="169.254.2.3",Tap=true,Observed=true};
        var query=BacnetWatch.Request(target.RequestInstance,1);
        if(!query.SequenceEqual(Convert.FromHexString("810A001101040005010C0C023FFFFF194B")) ||
           (target with{Observed=false}).RequestInstance!=project.Instance ||
           (target with{GuestMac=null}).RequestInstance!=project.Instance)
            throw new InvalidOperationException("Uso errato della wildcard BACnet");
        var factory=Convert.FromHexString("810A0017010030010C0C023FFFFF194B3EC4023FFFFF3F");
        int checks=0;
        void Check(byte[] reply,string state,BacnetWatch.Target? peer=null,byte[]? request=null)
        {
            var lamp=BacnetWatch.ClassifyReply(reply,request??query,peer??target,"br-abt");
            if(lamp.State!=state||state=="unassigned"&&(!lamp.Detail.Contains("4194303")||!lamp.Detail.Contains("Assign")))
                throw new InvalidOperationException($"Pre-Assign {checks}: atteso {state}, ricevuto {lamp.State}");
            int? expectedInstance=state switch {
                "online"=>project.Instance,"unassigned"=>BacnetWatch.Wildcard,_=>(int?)null
            };
            if(default(BacnetWatch.SerialCheck).InstanceFor(peer??target,lamp.State)!=expectedInstance)
                throw new InvalidOperationException("Istanza errata per Serial_Number, stato "+state);
            checks++;
        }
        Check(factory,"unassigned");
        Check(busy,"busy");
        Check(expected,"online");
        Check(other,"offline");
        Check(factory,"unassigned",target with{Tap=false});
        Check(expected,"online",target with{Tap=false});
        Check(factory,"offline",target with{Instance=BacnetWatch.Wildcard});
        Check(expected,"offline",target with{Instance=900002});
        Check(factory,"offline",target with{Observed=false});
        Check(factory,"offline",target with{GuestMac=null});
        Check(factory,"offline",project,BacnetWatch.Request(project.Instance,1));
        Check(expected,"offline",project,BacnetWatch.Request(900002,1));
        Check(factory,"offline",request:BacnetWatch.Request(BacnetWatch.Wildcard,2));
        Check(busy,"offline",request:BacnetWatch.Request(BacnetWatch.Wildcard,2));
        foreach(var frame in new[]{factory,expected}){
            for(int i=0;i<frame.Length;i++){
                var invalid=(byte[])frame.Clone();
                invalid[i]^=1;
                Check(invalid,"offline");
            }
            var type=(byte[])frame.Clone();
            type[10]=type[18]=3; // Non è un oggetto Device.
            Check(type,"offline");
            var mixed=(byte[])frame.Clone();
            (frame==factory?expected:factory).AsSpan(18,4).CopyTo(mixed.AsSpan(18,4));
            Check(mixed,"offline");
        }
        Console.WriteLine($"OK  {checks} verifiche pre-Assign, istanza di progetto, wildcard e MAC osservato");
    }

    static void VerificaSeriale()
    {
        var richiesta=BacnetWatch.SerialRequest(900001,0x2a);
        if(!richiesta.SequenceEqual(Convert.FromHexString("810A0012010400052A0C0C020DBBA11A0174")))
            throw new InvalidOperationException("ReadProperty Serial_Number (372) per AS900001 non conforme");

        // ComplexACK sintetico con tag CharacterString corto o a lunghezza estesa.
        static byte[] Ack(byte codifica,byte[] testo)
        {
            int n=1+testo.Length;
            byte[] tag=n<=4?[(byte)(0x70+n)]:[0x75,(byte)n];
            byte[] trama=[..Convert.FromHexString("810A00000100302A0C0C020DBBA11A01743E"),..tag,codifica,..testo,0x3f];
            trama[3]=checked((byte)trama.Length);
            return trama;
        }

        int verifiche=0;
        void Verifica(string caso,ReadOnlySpan<byte> risposta,string? atteso=null)
        {
            if(BacnetWatch.ParseSerial(risposta,richiesta)!=atteso)
                throw new InvalidOperationException("Serial_Number, esito inatteso per "+caso);
            verifiche++;
        }

        var risposta=Ack(0,"TEST000001"u8.ToArray());
        Verifica("seriale AS900001",risposta,"TEST000001");
        var factory=BacnetWatch.SerialRequest(BacnetWatch.Wildcard,0x2a);
        var before=(byte[])risposta.Clone();
        Convert.FromHexString("023FFFFF").CopyTo(before,10);
        if(!factory.SequenceEqual(Convert.FromHexString("810A0012010400052A0C0C023FFFFF1A0174")) ||
            BacnetWatch.ParseSerial(before,factory)!="TEST000001" ||
            BacnetWatch.ParseSerial(risposta,factory)!=null || BacnetWatch.ParseSerial(before,richiesta)!=null)
            throw new InvalidOperationException("Seriale scambiato tra istanza di fabbrica e progetto");
        var peer=new BacnetWatch.Target("prova","tap","192.0.2.10",900001,47808,"02:00:00:00:00:01",true,true);
        var failed=BacnetWatch.SerialCheck.After("unassigned",null,1000);
        var read=BacnetWatch.SerialCheck.After("unassigned","TEST000001",1000);
        if(failed.At(60999).InstanceFor(peer,"unassigned")!=null ||
            failed.At(61000).InstanceFor(peer,"unassigned")!=BacnetWatch.Wildcard ||
            failed.At(1001).InstanceFor(peer,"online")!=peer.Instance ||
            read.At(62000).InstanceFor(peer,"unassigned")!=null ||
            read.At(1001).InstanceFor(peer,"online")!=peer.Instance ||
            default(BacnetWatch.SerialCheck).InstanceFor(peer with{Observed=false},"unassigned")!=null ||
            default(BacnetWatch.SerialCheck).InstanceFor(peer with{GuestMac=null},"unassigned")!=null)
            throw new InvalidOperationException("Tempi di rilettura o attribuzione del seriale non validi");
        Console.WriteLine("OK  Seriale pre-Assign, rifiuto ACK incrociati, attesa dopo errore e rilettura dopo Assign");
        Verifica("tag corto",Ack(0,[0x41,0x31]),"A1");
        Verifica("UTF-8",Ack(0,"AS-È12"u8.ToArray()),"AS-È12");
        Verifica("Latin-1",Ack(5,[0x41,0x53,0x2d,0xc8,0x31,0x32]),"AS-È12");
        Verifica("UCS-2 big endian",Ack(4,System.Text.Encoding.BigEndianUnicode.GetBytes("AS-È12")),"AS-È12");
        Verifica("64 caratteri",Ack(0,Enumerable.Repeat((byte)'A',64).ToArray()),new string('A',64));
        Verifica("65 caratteri",Ack(0,Enumerable.Repeat((byte)'A',65).ToArray()));
        Verifica("stringa vuota",Ack(0,[]));
        Verifica("controllo interno",Ack(0,[0x41,0x0a,0x42]));
        Verifica("UTF-8 incompleto",Ack(0,[0x41,0x42,0x43,0xc3]));
        Verifica("UCS-2 dispari",Ack(4,[0,0x41,0,0x42,0]));
        Verifica("codifica sconosciuta",Ack(0x7f,"TEST000001"u8.ToArray()));
        Verifica("Device Busy",Convert.FromHexString("810A000D0100502A0C91009103"));

        void Altera(string caso,int indice,byte valore)
        {
            var copia=(byte[])risposta.Clone();
            copia[indice]=valore;
            Verifica(caso,copia);
        }
        Altera("lunghezza BVLC errata",3,31);
        Altera("ACK segmentato",6,0x38);
        Altera("altro invoke ID",7,0x2b);
        Altera("altro servizio",8,15);
        Altera("AS900002",13,0xa2);
        Altera("altra proprietà",16,0x75);
        Altera("tag di apertura",17,0x4e);
        Altera("OctetString",18,0x65);
        Altera("lunghezza insufficiente",19,10);
        Altera("lunghezza eccessiva",19,12);
        Altera("tag di chiusura",risposta.Length-1,0x4f);
        for(int n=0;n<risposta.Length;n++)
            Verifica($"trama troncata a {n} byte",risposta.AsSpan(0,n));
        Verifica("byte in eccesso",[..risposta,0]);
        Console.WriteLine($"OK  {verifiche} verifiche del seriale BACnet su datagrammi sintetici");
    }
}
