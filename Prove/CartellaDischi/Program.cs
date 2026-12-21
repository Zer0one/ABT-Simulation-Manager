using System.Text.Json;

namespace AbtSim;

// Senza modelli e senza schede disponibili lo stato non richiede chiavi,
// connessioni di rete, creazione di TAP o avvio di processi QEMU.
internal static class ModelCatalog
{
    internal static string[] Discover(string root,string disk)=>[];
    internal static bool Matches(string root,string disk,string model)=>false;
    internal static long PrivateSize(Stream file)=>throw new InvalidOperationException();
}
internal sealed record TapDevice(int Number,string Name,string Guid,string Status,string? Reason);
internal static class TapDevices
{
    internal const string InUse="occupata";
    internal static List<TapDevice> Scan()=>[];
    internal static TapDevice Create(int n)=>throw new InvalidOperationException();
    internal static void Remove(int n,string guid)=>throw new InvalidOperationException();
    internal static int RunElevated(string[] args)=>throw new InvalidOperationException();
}

internal static class ProvaCartellaDischi
{
    static void Check(bool ok,string motivo)
    {
        if(!ok)throw new InvalidOperationException(motivo);
    }

    static readonly LanDevice Rete=new("id-test","Adattatore sintetico","Simulato",true,"02:00:00:00:00:01");
    static Manager Apri()=>new(testing:true,readNetwork:s=>new(s.DefaultNpcap?"npcap":"tap",
        s.NetworkDevice,s.NetworkName,[Rete],"rete-test",null));

    static (string Path,string DefaultPath,string Revision) Stato(Manager manager)
    {
        var risposta=manager.Accept(new Request("status"));
        Check(risposta.Ok,risposta.Error??"Stato mancante");
        var storage=JsonSerializer.SerializeToElement(risposta.Data,Local.Json).GetProperty("storage");
        Check(!storage.GetProperty("busy").GetBoolean(),"Helper occupato senza VM avviate");
        string Campo(string nome)=>storage.GetProperty(nome).GetString()??throw new InvalidOperationException(nome);
        return (Campo("path"),Campo("defaultPath"),Campo("revision"));
    }

    static void Cambia(Manager manager,string? percorso,string revisione,bool rifiuto=false)
    {
        var risposta=manager.Accept(new Request("helperFolder",Mode:percorso==null?"default":"pick",
            Value:percorso,Revision:revisione));
        if(rifiuto)Check(!risposta.Ok && risposta.Status>=400 && !string.IsNullOrWhiteSpace(risposta.Error),
            "Cambio non rifiutato per "+percorso);
        else Check(risposta.Ok,risposta.Error??"Cambio cartella non riuscito");
    }

    static string Runtime(string root)=>Path.Combine(root,"Runtime","VirtualDevice");

    // Solo testo, incluse le voci col suffisso .exe. La prova non avvia il runtime.
    static Dictionary<string,string> CreaRuntime(string root)
    {
        string dir=Runtime(root);
        Directory.CreateDirectory(Path.Combine(dir,"qemu"));
        string[] nomi=["virtualdevice-image.qcow2","zImage-virtualarm32.bin","qemu/qemu-img.exe","qemu/qemu-system-arm.exe"];
        var files=nomi.Select(name=>{
            string path=Path.Combine(dir,name);
            File.WriteAllText(path,"segnaposto "+name);
            return new{name,bytes=new FileInfo(path).Length,sha256=Local.FileHash(path)};
        }).ToArray();
        File.WriteAllBytes(Path.Combine(dir,"manifest.json"),
            JsonSerializer.SerializeToUtf8Bytes(new{version=1,models=new[]{"PXC7.E400L"},files}));
        return nomi.Append("manifest.json").ToDictionary(name=>name,name=>Local.FileHash(Path.Combine(dir,name)));
    }

    static readonly string[] Impostazioni=["helper-access.dpapi","helper-https.dpapi","remote-project.dpapi"];
    static void ScriviImpostazioni(string root,byte valore)
    {
        for(int i=0;i<Impostazioni.Length;i++)
            File.WriteAllBytes(Path.Combine(root,Impostazioni[i]),[valore,(byte)i]);
    }

    static void Prova(string baseA,string baseB,string esterna,string vuota,string estranea,string occupata)
    {
        Check(!HelperAccess.Permitted("helperFolder"),"Cambio remoto della cartella consentito");
        string dischiA=Path.Combine(baseA,"Disks");
        string generazione=Guid.NewGuid().ToString("N");
        string id=Local.Hash("AS su cartella esplicita"), legacy=Local.Hash("AS con percorso implicito");
        string ferma=Local.Hash("AS senza disco");
        // I file sono solo segnaposto. Non contengono dischi reali o dati di accesso.
        string esplicito=Path.Combine(esterna,id,generazione+".qcow2");
        string implicito=Path.Combine(dischiA,legacy,generazione+".qcow2");
        string dbEstraneo=Path.Combine(estranea,"manager.db");
        string fileOccupato=Path.Combine(occupata,"helper-access.dpapi");
        string estraneoInB=Path.Combine(baseB,"esistente.txt");
        string collegamento=Path.Combine(baseA,"gui-helper.dpapi");
        string catalogo=Path.Combine(baseA,"gui-projects.json");
        Directory.CreateDirectory(Path.GetDirectoryName(esplicito)!);
        Directory.CreateDirectory(Path.GetDirectoryName(implicito)!);
        File.WriteAllText(esplicito,"disco esterno");
        File.WriteAllText(implicito,"disco predefinito esistente");
        File.WriteAllText(collegamento,"segnaposto GUI");
        File.WriteAllText(catalogo,"{}");
        File.WriteAllText(fileOccupato,"contenuto preesistente");
        File.WriteAllText(estraneoInB,"documento estraneo al Manager");
        var runtime=CreaRuntime(baseA);
        ScriviImpostazioni(baseA,1);
        string puntatore=Path.Combine(baseA,"helper-root.dpapi");

        void ControllaCopia(string root,byte valore)
        {
            foreach(var (nome,hash) in runtime)
                Check(Local.FileHash(Path.Combine(Runtime(root),nome))==hash,"Runtime non conservato: "+nome);
            for(int i=0;i<Impostazioni.Length;i++)
                Check(File.ReadAllBytes(Path.Combine(root,Impostazioni[i])).SequenceEqual(new byte[]{valore,(byte)i}),
                    "Impostazioni non conservate: "+Impostazioni[i]);
        }
        using(var registro=new RegistryStore(estranea))
            registro.Save(new ManagerState{NetworkName="Profilo estraneo"});
        using(var registro=new RegistryStore(baseA))
            registro.Save(new ManagerState {
                DiskRoot=esterna,DefaultNpcap=true,NetworkDevice=Rete.Id,NetworkName=Rete.Name,
                Slots={
                    [id]=new Slot { Code="AS_A", Generation=generazione, DiskRoot=esterna },
                    [legacy]=new Slot { Code="AS_B", Generation=generazione },
                    [ferma]=new Slot { Code="AS_C", Pin=9 }
                }
            });
        var originali=new[]{esplicito,implicito,collegamento,catalogo,dbEstraneo,fileOccupato,estraneoInB}
            .ToDictionary(file=>file,file=>(Local.FileHash(file),File.GetLastWriteTimeUtc(file)));

        void ControllaRegistro(string attiva,bool migrato,bool npcap)
        {
            Check(File.Exists(Path.Combine(attiva,"manager.db")),"Registro mancante nella base attiva");
            using var registro=new RegistryStore(attiva);
            var stato=registro.Read();
            Check(stato.NetworkDevice==Rete.Id && stato.NetworkName==Rete.Name && stato.DefaultNpcap==npcap,
                "Impostazioni di rete non conservate");
            Check(stato.DiskRoot==(migrato?null:esterna),"Cartella dischi 0.4.1 inattesa");
            Check(stato.Slots.Count==3 && stato.Slots[ferma] is {Code:"AS_C",Pin:9,Generation:null,DiskRoot:null},
                "Riserva TAP o AS senza disco modificata");
            var slot=stato.Slots[id];
            Check(slot.DiskRoot==esterna && slot.Generation==generazione && Firmware.Layer(id,generazione,slot.DiskRoot)==esplicito,
                "Percorso esplicito alterato");
            var vecchio=stato.Slots[legacy];
            Check(vecchio.DiskRoot==(migrato?dischiA:null) && vecchio.Generation==generazione &&
                Firmware.Layer(legacy,generazione,vecchio.DiskRoot??dischiA)==implicito,"Percorso implicito alterato");
            foreach(var (file,previsto) in originali)
                Check(File.Exists(file) && (Local.FileHash(file),File.GetLastWriteTimeUtc(file))==previsto,
                    "File preesistente spostato o alterato: "+file);
            var dischiB=Path.Combine(baseB,"Disks");
            Check(!Directory.Exists(dischiB)||!Directory.EnumerateFiles(dischiB,"*.qcow2",SearchOption.AllDirectories).Any(),
                "Disco esistente copiato nella nuova base");
            Check(!File.Exists(Path.Combine(baseB,"gui-helper.dpapi")) && !File.Exists(Path.Combine(baseB,"gui-projects.json")),
                "Configurazione locale della GUI copiata nella nuova base");
        }

        using(var manager=Apri()) {
            var inizio=Stato(manager);
            Check(inizio.Path==baseA && inizio.DefaultPath==baseA && inizio.Revision.Length>0,"Base iniziale inattesa");
            ControllaRegistro(baseA,false,true);
            Cambia(manager,estranea,inizio.Revision,rifiuto:true);
            Cambia(manager,occupata,inizio.Revision,rifiuto:true);
            Check(Stato(manager)==inizio,"Destinazione rifiutata ma impostazione modificata");
            ControllaRegistro(baseA,false,true);
            // Simula un errore al salvataggio finale del puntatore, dopo
            // l'installazione di database, impostazioni e runtime nella base B.
            using(File.Open(puntatore,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                Cambia(manager,baseB,inizio.Revision,rifiuto:true);
            File.Delete(puntatore);
            Check(Stato(manager)==inizio && Directory.EnumerateFileSystemEntries(baseB).Single()==estraneoInB,
                "Cambio parziale dopo il mancato salvataggio del puntatore");
            ControllaCopia(baseA,1);
            ControllaRegistro(baseA,false,true);
            Console.WriteLine("OK  Scrittura del puntatore bloccata, annullamento e origine ancora utilizzabile");
            Cambia(manager,baseB,inizio.Revision);
            var scelta=Stato(manager);
            Check(scelta.Path==baseB && scelta.DefaultPath==baseA && scelta.Revision!=inizio.Revision,
                "Cambio immediato di base non registrato");
            Cambia(manager,vuota,inizio.Revision,rifiuto:true);
            Check(Stato(manager)==scelta && !Directory.EnumerateFileSystemEntries(vuota).Any(),
                "Revisione obsoleta accettata o destinazione modificata");
            ControllaRegistro(baseB,true,true);
            ControllaCopia(baseB,1);
            ControllaCopia(baseA,1);
        }
        Console.WriteLine("OK  Basi estranee e occupate rifiutate, cambio immediato, revisione e dati preservati");
        using(var manager=Apri()) {
            var stato=Stato(manager);
            Check(stato.Path==baseB && stato.DefaultPath==baseA,"Scelta persa alla riapertura");
            ControllaRegistro(baseB,true,true);
            ControllaCopia(baseB,1);
            ScriviImpostazioni(baseB,2);
            // Una variazione sintetica rende osservabile l'uso del nuovo registro.
            // Al ritorno alla base predefinita deve prevalere la versione più recente.
            var risposta=manager.Accept(new Request("network",Mode:"tap",DeviceId:Rete.Id,Revision:"rete-test"));
            Check(risposta.Ok,risposta.Error??"Cambio rete sintetica non riuscito");
            ControllaRegistro(baseB,true,false);
            // Una copia precedente alterata non deve mai essere sovrascritta.
            string indice=Path.Combine(Runtime(baseA),"manifest.json");
            byte[] originale=File.ReadAllBytes(indice);
            var prima=Stato(manager);
            try{
                File.WriteAllText(indice,File.ReadAllText(indice).Replace("PXC7.E400L","PXC7.E400M"));
                Cambia(manager,null,prima.Revision,rifiuto:true);
                Check(Stato(manager)==prima && File.ReadAllText(indice).Contains("PXC7.E400M"),
                    "Conflitto tra runtime ignorato o destinazione sovrascritta");
                ControllaCopia(baseB,2);
            }finally{File.WriteAllBytes(indice,originale);}
            // Il rollback deve ripristinare anche i dati di una destinazione preesistente.
            string dbPrecedente=Path.Combine(baseA,"manager.db");
            var hash=Local.FileHash(dbPrecedente);
            using(File.Open(puntatore,FileMode.Open,FileAccess.Read,FileShare.Read))
                Cambia(manager,null,prima.Revision,rifiuto:true);
            Check(Stato(manager)==prima && Local.FileHash(dbPrecedente)==hash,
                "Registro precedente non ripristinato dopo l'annullamento");
            ControllaCopia(baseA,1);
            ControllaCopia(baseB,2);
            ControllaRegistro(baseB,true,false);
            Cambia(manager,null,Stato(manager).Revision);
            Check(Stato(manager).Path==baseA,"Ripristino della base predefinita fallito");
            ControllaRegistro(baseA,true,false);
            ControllaCopia(baseA,2);
            Console.WriteLine("OK  Runtime artificiale, conflitto manifesto, annullamento al rientro e dati aggiornati");
        }
        using(var manager=Apri()){
            Check(Stato(manager).Path==baseA,"Ripristino non persistente");
            ControllaRegistro(baseA,true,false);
            ControllaCopia(baseA,2);
        }
        Console.WriteLine("OK  Riapertura, ritorno alla base iniziale, rete aggiornata, GUI e dischi invariati");
    }

    static int Main()
    {
        var id=Guid.NewGuid().ToString("N");
        var radice=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var prefisso="ABTSimTest-"+id;
        var nomi=new[]{"","-B","-Dischi","-Vuota","-Estranea","-Occupata"}.Select(s=>prefisso+s).ToArray();
        var aree=new Dictionary<string,DirectoryInfo>();
        var precedente=Environment.GetEnvironmentVariable("ABTSIM_TEST_ID");
        try {
            try {
                foreach(string nome in nomi){
                    string path=Path.Combine(radice,nome);
                    Check(!Path.Exists(path),"Cartella di prova già presente");
                    aree.Add(nome,Directory.CreateDirectory(path));
                }
                Environment.SetEnvironmentVariable("ABTSIM_TEST_ID",id);
                string Percorso(string suffisso)=>aree[prefisso+suffisso].FullName;
                Prova(Percorso(""),Percorso("-B"),Percorso("-Dischi"),Percorso("-Vuota"),
                    Percorso("-Estranea"),Percorso("-Occupata"));
            } finally {
                Environment.SetEnvironmentVariable("ABTSIM_TEST_ID",precedente);
                foreach(var (nome,area) in aree){
                    area.Refresh();
                    Check(area.Parent!.FullName.Equals(radice,StringComparison.OrdinalIgnoreCase) &&
                        area.Name==nome && (area.Attributes & FileAttributes.ReparsePoint)==0,
                        "Percorso temporaneo inatteso");
                    area.Delete(recursive:true);
                }
            }
            Check(aree.Values.All(area=>!Directory.Exists(area.FullName)),"Profilo temporaneo non rimosso");
            Console.WriteLine("OK  Rimossi database e cartelle di prova");
            return 0;
        } catch(Exception e) {
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
