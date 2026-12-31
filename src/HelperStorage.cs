using System.Security.Cryptography;
using System.Text.Json;

namespace AbtSim;

// La GUI e il puntatore per utente mantengono una posizione stabile. L'Helper
// legge il puntatore prima di aprire il registro o il runtime privato.
internal sealed class HelperStorage
{
    const string Locator="helper-root.dpapi";
    const string Database="manager.db";
    const string History="FinReleaseHistory";
    static readonly string[] Settings=["helper-access.dpapi","helper-https.dpapi","remote-project.dpapi"];
    static readonly string[] Files=[Database,..Settings];
    static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    sealed record Location(string Path,Dictionary<string,string> Previous);
    readonly string profile;
    readonly string pointer;
    readonly bool live;
    Dictionary<string,string> previous=new(Names);
    internal string Current{get;private set;}
    string revision=Guid.NewGuid().ToString("N");

    internal HelperStorage(string profile,bool live=false)
    {
        this.profile=profile;
        this.live=live;
        pointer=Path.Combine(profile,Locator);
        Current=profile;
        try{
            var saved=ProfileFiles.Load<Location>(pointer);
            if(saved!=null){
                Current=DiskStorage.CheckFolder(saved.Path);
                Local.Require(File.Exists(Path.Combine(Current,Database)),
                    "Registro dell’Helper assente. Ripristinare la cartella dati configurata.");
                previous=new(saved.Previous,Names);
            }
        }catch(OperatorError){throw;}
        catch{throw new OperatorError("Impossibile leggere la posizione dei dati dell’Helper. Verificare il profilo Windows.");}
        if(live)Local.SetHelperRoot(Current);
    }

    // Le nuove generazioni in una base personalizzata ricevono un percorso
    // esplicito, così anche il controllore QEMU usa la stessa destinazione.
    internal string? NewDiskFolder()
    {
        if(Names.Equals(Current,profile))return null;
        DiskStorage.CheckFolder(Current);
        var folder=Path.Combine(Current,"Disks");
        Directory.CreateDirectory(folder);
        return DiskStorage.CheckFolder(folder);
    }

    internal object Info(ManagerState store,bool working=false)=>new{
        path=Current,defaultPath=profile,revision,busy=working||store.Slots.Values.Any(x=>x.Active!=null)
    };

    static bool Inside(string path,string parent)=>path.StartsWith(
        Path.TrimEndingDirectorySeparator(parent)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    static string Runtime(string folder)=>Path.Combine(folder,"Runtime","VirtualDevice");

    // Le ricevute restano necessarie anche quando il pack è stato rimosso.
    // Durante il cambio di cartella si copiano solo file regolari identificati
    // dalla propria impronta. FinRelease convalida la firma al momento dell'uso.
    static string[] Receipts(string folder)
    {
        string dir=Path.Combine(folder,History);
        const string invalid="Archivio delle ricevute FIN non valido o modificato durante la copia.";
        Local.Require(new DirectoryInfo(dir).LinkTarget==null,invalid);
        if(!Path.Exists(dir))return [];
        DiskStorage.CheckFolder(dir);
        var names=new List<string>();
        foreach(var info in new DirectoryInfo(dir).EnumerateFileSystemInfos()){
            Local.Require(info is FileInfo file && (file.Attributes &
                (FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Device))==0 &&
                file.Length is >0 and <=2048 && file.Name==Local.FileHash(file.FullName)+".json",invalid);
            names.Add(info.Name);
        }
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    static void MoveItem(string name,string from,string to)
    {
        if(name==History)Directory.Move(from,to);
        else File.Move(from,to);
    }

    // Il registro è fermo sotto il lock di Manager, ma SQLite mantiene un handle
    // aperto in scrittura. Non trattare una copia modificata come nostra al rientro.
    static string Stamp(string folder)
    {
        var hashes=new List<string>();
        foreach(var name in Files){
            var file=Path.Combine(folder,name);
            if(!Path.Exists(file)){
                // Mantiene le impronte già salvate prima dell'introduzione della cache.
                if(name!="remote-project.dpapi")hashes.Add("-");
                continue;
            }
            Local.Require((File.GetAttributes(file)&(FileAttributes.ReparsePoint|FileAttributes.Directory))==0,
                "File dati non valido o collegamento nella cartella dell’Helper.");
            using var input=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
            hashes.Add(Convert.ToHexString(SHA256.HashData(input)));
        }
        var receipts=Receipts(folder);
        if(Directory.Exists(Path.Combine(folder,History)))hashes.Add("FIN:"+string.Join(",",receipts));
        return Local.Hash(string.Join("/",hashes));
    }

    void CheckTarget(string target,ManagerState state)
    {
        const string conflict="La cartella contiene dati di un altro Helper o una copia modificata. Scegliere una cartella libera.";
        Local.Require(!Names.Equals(Path.GetPathRoot(target),target),"Scegli una sottocartella dedicata ai dati dell’Helper.");
        foreach(var root in previous.Keys.Append(Current)){
            Local.Require(!Inside(target,root)&&!Inside(root,target),"Scegli una cartella separata dalle altre cartelle dati dell’Helper.");
        }
        foreach(var slot in state.Slots.Values){
            if(slot.Generation==null||slot.DiskRoot==null)continue;
            Local.Require(!Names.Equals(target,slot.DiskRoot)&&!Inside(target,slot.DiskRoot),
                "Scegli una cartella esterna ai dischi delle AS.");
        }
        foreach(var suffix in new[]{"-journal","-shm","-wal"})
            Local.Require(!Path.Exists(Path.Combine(target,Database+suffix)),conflict);
        if(!Names.Equals(target,profile))Local.Require(!Path.Exists(Path.Combine(target,Locator)),conflict);
        if(previous.TryGetValue(target,out var old)){
            Local.Require(Stamp(target)==old,conflict);
        }else{
            foreach(var name in Files.Concat(new[]{"Disks","Runtime",History,"Recovery","gui-helper.dpapi","gui-projects.json"}))
                Local.Require(!Path.Exists(Path.Combine(target,name)),conflict);
        }
        foreach(var name in new[]{"Disks","Runtime"}){
            string sub=Path.Combine(target,name);
            if(Path.Exists(sub))DiskStorage.CheckFolder(sub);
        }
    }

    internal void Change(Request req,ref RegistryStore database,ref ManagerState state)
    {
        Local.Require(req.Revision==revision,"Cartella dati cambiata. Verificare il percorso e riprovare.");
        Local.Require(!state.Slots.Values.Any(s=>s.Active!=null),"Fermare prima tutte le VM gestite dall’Helper.");
        Local.Require(req.Mode is "default" or "pick","Scelta cartella non valida.");
        string target=DiskStorage.CheckFolder(req.Mode=="default"?profile:req.Value);
        if(Names.Equals(Current,target))return;
        CheckTarget(target,state);
        var saved=new Dictionary<string,string>(previous,Names);
        saved.Remove(target);
        saved[Current]=Stamp(Current);

        // Una copia in memoria evita di cambiare l'inventario attivo prima del commit.
        var next=JsonSerializer.Deserialize<ManagerState>(JsonSerializer.SerializeToUtf8Bytes(state,Local.Json),Local.Json)!;
        foreach(var slot in next.Slots.Values)
            if(slot.Generation!=null)slot.DiskRoot??=Path.Combine(Current,"Disks");
        next.DiskRoot=null;
        if(next.Legacy!=null&&File.Exists(Path.Combine(profile,"gui-projects.json"))){
            foreach(string key in new[]{"rootOverride","archivePath","lastProjectId","dropped"})next.Legacy.Remove(key);
        }
        var stage=Path.Combine(target,".abtsim-"+Guid.NewGuid().ToString("N"));
        var old=new List<string>();
        var installed=new List<string>();
        RegistryStore? opened=null;
        bool committed=false,complete=false,createdRuntime=false;
        var targetRuntime=Path.Combine(target,"Runtime");
        var published=new List<string>();
        Directory.CreateDirectory(stage);
        try{
            using(var fresh=new RegistryStore(stage))fresh.Save(next);
            foreach(string name in Settings){
                var file=Path.Combine(Current,name);
                if(File.Exists(file))File.Copy(file,Path.Combine(stage,name));
            }
            string from=Runtime(Current),to=Runtime(target);
            if(Path.Exists(to)){
                Local.Require(Directory.Exists(from)&&RuntimePackage.SameDeployment(from,to),
                    "Il simulatore nella destinazione è diverso o incompleto. Nessun file sostituito.");
            }else if(Path.Exists(from)){
                RuntimePackage.CopyDeployment(from,Runtime(stage));
            }
            void CopyPack(string name,Func<string,string,bool> same,Action<string,string> copy){
                string Extra(string folder)=>Path.Combine(folder,"Runtime",name);
                if(Path.Exists(Extra(target))){
                    Local.Require(Directory.Exists(Extra(Current))&&same(Extra(Current),Extra(target)),
                        "Unofficial Pack nella destinazione diverso o incompleto.");
                }else if(Path.Exists(Extra(Current))){
                    copy(Extra(Current),Extra(stage));
                }
            }
            CopyPack("UnofficialPack",UnofficialPack.SameDeployment,UnofficialPack.CopyDeployment);
            CopyPack("PxcPack",PxcPack.SameDeployment,PxcPack.CopyDeployment);
            var receipts=Receipts(Current);
            if(Directory.Exists(Path.Combine(Current,History))){
                Directory.CreateDirectory(Path.Combine(stage,History));
                foreach(string name in receipts)
                    File.Copy(Path.Combine(Current,History,name),Path.Combine(stage,History,name));
            }
            Local.Require(receipts.SequenceEqual(Receipts(stage)) && receipts.SequenceEqual(Receipts(Current)) &&
                !Receipts(target).Except(receipts).Any(),"Ricevute FIN diverse o modificate. Cambio cartella annullato.");

            // I file di un precedente passaggio possono essere riutilizzati solo
            // se immutati. I file GUI e le cartelle dei dischi non vengono toccati.
            CheckTarget(target,state);
            foreach(string name in Files.Append(History)){
                string actual=Path.Combine(target,name),ready=Path.Combine(stage,name);
                if(Path.Exists(actual)){
                    MoveItem(name,actual,Path.Combine(stage,name+".old"));
                    old.Add(name);
                }
                if(Path.Exists(ready)){
                    MoveItem(name,ready,actual);
                    installed.Add(name);
                }
            }
            foreach(var name in new[]{"VirtualDevice","UnofficialPack","PxcPack"}){
                var prepared=Path.Combine(stage,"Runtime",name);
                if(!Directory.Exists(prepared))continue;
                if(!Directory.Exists(targetRuntime)){
                    // La rinomina fallisce se un altro processo ha creato la
                    // cartella nel frattempo. Solo chi la crea può annullarla.
                    var empty=Directory.CreateDirectory(Path.Combine(stage,".runtime-root"));
                    Directory.Move(empty.FullName,targetRuntime);
                    createdRuntime=true;
                }
                Directory.Move(prepared,Path.Combine(targetRuntime,name));
                published.Add(name);
            }
            opened=new RegistryStore(target);
            var verified=opened.Read();
            Local.Require(verified.Slots.Count==next.Slots.Count,"Verifica del registro di destinazione non riuscita.");
            var nextRevision=Guid.NewGuid().ToString("N");
            ProfileFiles.Save(pointer,new Location(target,saved));
            committed=true;
            var prior=database;
            database=opened;
            state=verified;
            previous=saved;
            Current=target;
            revision=nextRevision;
            if(live)Local.SetHelperRoot(Current);
            prior.Dispose();
        }finally{
            if(!committed){
                opened?.Dispose();
                try{
                    foreach(var name in published)
                        Directory.Move(Path.Combine(targetRuntime,name),Path.Combine(stage,"Runtime",name));
                    foreach(var name in installed)MoveItem(name,Path.Combine(target,name),Path.Combine(stage,name));
                    foreach(var name in old)MoveItem(name,Path.Combine(stage,name+".old"),Path.Combine(target,name));
                    if(createdRuntime && Directory.Exists(targetRuntime) &&
                        (File.GetAttributes(targetRuntime)&FileAttributes.ReparsePoint)==0 &&
                        !Directory.EnumerateFileSystemEntries(targetRuntime).Any())
                        Directory.Delete(targetRuntime,recursive:false);
                    complete=true;
                }catch{
                    throw new OperatorError("Cambio annullato. La cartella originale è attiva. Conservare i file temporanei nella destinazione per il recupero.");
                }
            }
            if(committed||complete){
                // Solo lo staging casuale creato in questa chiamata, mai la radice
                // scelta dall'utente, il simulatore sorgente o le cartelle Disks.
                try{
                    var folder=new DirectoryInfo(stage);
                    if(folder.Exists&&Names.Equals(folder.Parent?.FullName,target)&&folder.Name.StartsWith(".abtsim-")&&
                        (folder.Attributes&FileAttributes.ReparsePoint)==0)folder.Delete(recursive:true);
                }catch(IOException){}catch(UnauthorizedAccessException){}
            }
        }
    }
}
