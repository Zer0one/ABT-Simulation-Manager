using System.Text.Json;

namespace AbtSim;

// Il puntatore appartiene al servizio. La GUI, i canali di controllo e i
// file di consegna restano nella directory privata creata dall'installer.
internal static class DataPaths
{
    internal sealed record Location(string Path,Dictionary<string,string> Previous);
    sealed record Row(string? DiskRoot,VmLease? Lease,string? Firmware);
    internal static string Pointer=>Path.Combine(Local.Profile,"helper-root.json");
    internal static Location Read()=>PrivateSettings.Load<Location>(Pointer)??new(Local.Profile,new());
    internal static string Current=>Read().Path;
    const string History="FinReleaseHistory";
    static readonly string[] Items=["stations.json","remote-project.json","helper-access.json","auto-start.json","qemu-tuning.json","Vault","Runtime",History];
    const UnixFileMode Private=UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute;
    const string Conflict="Cartella dati non privata o già utilizzata. Scegli una cartella dedicata all’Helper.";

    internal static void VerifyCurrent()
    {
        var loc=Read();
        CheckDirectory(loc.Path,false);
        Local.Require(loc.Path==Local.Profile || File.Exists(Path.Combine(loc.Path,"stations.json")),
            "Registro dell’Helper assente. Ripristina la cartella dati configurata.");
    }

    static void CheckDirectory(string path,bool create)
    {
        Local.Require(OperatingSystem.IsLinux() && Path.IsPathFullyQualified(path) && path!="/" &&
            path.Length<=768 && !path.Any(char.IsControl) && path==Path.GetFullPath(path),Conflict);
        if(!OperatingSystem.IsLinux())throw new PlatformNotSupportedException();
        foreach(var part in path.Split('/',StringSplitOptions.RemoveEmptyEntries))
            Local.Require(part is not ("." or ".."),Conflict);
        var dir=new DirectoryInfo(path);
        for(var p=dir;p!=null;p=p.Parent){
            Local.Require(p.LinkTarget==null,Conflict);
            if(!p.Exists)continue;
            var mode=File.GetUnixFileMode(p.FullName);
            Local.Require(!mode.HasFlag(UnixFileMode.OtherWrite)&&!mode.HasFlag(UnixFileMode.GroupWrite),Conflict);
        }
        if(!dir.Exists && create){
            Local.Require(path.StartsWith("/srv/abt-sim/",StringComparison.Ordinal),
                "Fuori da /srv/abt-sim scegli una cartella privata già predisposta per i servizi.");
            Directory.CreateDirectory(path,Private);
        }
        Local.Require(Directory.Exists(path)&&File.GetUnixFileMode(path)==Private,Conflict);
    }

    internal static string Disk(string id,string? root)
    {
        var loc=Read();
        root??=loc.Path;
        Local.Require(id.Length==64 && id.All(char.IsAsciiHexDigit) &&
            (root==loc.Path || loc.Previous.ContainsKey(root)),Conflict);
        return Path.Combine(root,"Disks",id+".qcow2");
    }

    internal static string RegisteredDisk(string id,string token,int tap,string model,out VmLease reservation,out string? firmware)
    {
        var reg=PrivateSettings.Load<Dictionary<string,Row>>(Path.Combine(Current,"stations.json"));
        var row=reg?.GetValueOrDefault(id);
        Local.Require(row?.Lease is { } lease&&lease.Token==token&&lease.Tap==tap &&
            string.Equals(model,lease.Station.Model,StringComparison.OrdinalIgnoreCase),"Prenotazione del disco non confermata.");
        reservation=row!.Lease!;
        firmware=row.Firmware;
        var file=Disk(id,row!.DiskRoot);
        CheckDirectory(row.DiskRoot??Current,false);
        CheckDirectory(Path.GetDirectoryName(file)!,false);
        Local.Require(new FileInfo(file).LinkTarget==null,Conflict);
        return file;
    }

    static string Stamp(string path)
    {
        var list=new List<string>();
        void Visit(string item){
            var file=Path.Combine(path,item);
            Local.Require(new FileInfo(file).LinkTarget==null,Conflict);
            if(item==History && Path.Exists(file))Local.Require(Directory.Exists(file),Conflict);
            if(Path.GetDirectoryName(item)==History){
                var receipt=new FileInfo(file);
                Local.Require(receipt.Exists && receipt.Length is >0 and <=2048 &&
                    receipt.Name==Local.FileHash(file)+".json",Conflict);
            }
            if(Directory.Exists(file)){
                list.Add("D:"+item);
                foreach(var name in Directory.EnumerateFileSystemEntries(file).Order(StringComparer.Ordinal))
                    Visit(Path.Combine(item,Path.GetFileName(name)));
            }else if(File.Exists(file))list.Add("F:"+item+":"+Local.FileHash(file));
        }
        foreach(var name in Items)Visit(name);
        return Local.Hash(JsonSerializer.Serialize(list));
    }

    static void Copy(string from,string to)
    {
        Local.Require(new FileInfo(from).LinkTarget==null,Conflict);
        if(Directory.Exists(from)){
            Directory.CreateDirectory(to);
            foreach(string item in Directory.EnumerateFileSystemEntries(from))
                Copy(item,Path.Combine(to,Path.GetFileName(item)));
        }else if(File.Exists(from)){
            File.Copy(from,to,false);
            Local.Require(Local.FileHash(from)==Local.FileHash(to),"Verifica copia dati non riuscita.");
        }
    }

    static void Move(string from,string to){
        if(Directory.Exists(from))Directory.Move(from,to);
        else File.Move(from,to);
    }

    internal static void Change<T>(string target,T migrated)
    {
        var loc=Read();
        if(loc.Path==target)return;
        foreach(var existing in loc.Previous.Keys.Append(loc.Path)){
            Local.Require(!existing.StartsWith(target+"/",StringComparison.Ordinal)&&
                !target.StartsWith(existing+"/",StringComparison.Ordinal),Conflict);
        }
        CheckDirectory(target,true);
        bool returning=loc.Previous.TryGetValue(target,out var prior);
        if(returning)Local.Require(Stamp(target)==prior,Conflict);
        else Local.Require(!Directory.EnumerateFileSystemEntries(target).Any(),Conflict);
        string diskFolder=Path.Combine(target,"Disks");
        Local.Require(new DirectoryInfo(diskFolder).LinkTarget==null,Conflict);
        var next=new Dictionary<string,string>(loc.Previous);
        next.Remove(target);
        next[loc.Path]=Stamp(loc.Path);
        var stage=Path.Combine(target,".move-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        var undo=new Stack<Action>();
        bool clean=false;
        try{
            PrivateSettings.Save(Path.Combine(stage,"stations.json"),migrated);
            foreach(var name in Items.Skip(1))Copy(Path.Combine(loc.Path,name),Path.Combine(stage,name));
            if(Directory.Exists(Path.Combine(stage,"Runtime","VirtualDevice")))
                RuntimePackage.InspectLinux(Path.Combine(stage,"Runtime","VirtualDevice"));
            Local.Require(Stamp(loc.Path)==next[loc.Path]&&(!returning||Stamp(target)==prior),Conflict);
            var previousHistory=Path.Combine(target,History);
            if(Directory.Exists(previousHistory))
                foreach(var receipt in Directory.EnumerateFiles(previousHistory))
                    Local.Require(File.Exists(Path.Combine(stage,History,Path.GetFileName(receipt))),Conflict);
            if(!Directory.Exists(diskFolder)){
                Directory.CreateDirectory(diskFolder);
                undo.Push(()=>Directory.Delete(diskFolder));
            }
            CheckDirectory(diskFolder,false);
            foreach(string name in Items){
                var old=Path.Combine(target,name);
                var backup=Path.Combine(stage,name+".old");
                var fresh=Path.Combine(stage,name);
                if(Path.Exists(old)){
                    Local.Require(returning,Conflict);
                    Move(old,backup);
                    undo.Push(()=>Move(backup,old));
                }
                if(Path.Exists(fresh)){
                    Move(fresh,old);
                    undo.Push(()=>Move(old,fresh));
                }
            }
            PrivateSettings.Save(Pointer,new Location(target,next));
            clean=true;
        }catch{
            while(undo.TryPop(out var restore))restore();
            clean=true;
            throw;
        }finally{
            if(clean)try{Directory.Delete(stage,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}

internal sealed partial class Engine
{
    void ChangeRoot(Request req)
    {
        Local.Require(req.Mode=="default" || req.Mode=="pick" && !string.IsNullOrWhiteSpace(req.Value),
            "Seleziona un percorso assoluto per i dati dell’Helper.");
        string target=req.Mode=="default"?Local.Profile:Path.TrimEndingDirectorySeparator(req.Value!.Trim());
        string prior=Local.Root;
        if(target==prior)return;
        var migrated=slots.ToDictionary(x=>x.Key,x=>x.Value with {
            DiskRoot=x.Value.Firmware==null?null:x.Value.DiskRoot??prior
        });
        DataPaths.Change(target,migrated);
        foreach(var pair in migrated)slots[pair.Key]=pair.Value;
        storageRevision=NewRevision();
        keyRevision=NewRevision();
    }
}
