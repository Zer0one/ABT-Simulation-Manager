// dotnet run --project Prove/ArchivioPortabile -c Release [-- percorso-qemu-img]
// Usa solo 7-Zip, qemu-img e file di prova. Nessuna AS, chiave o rete.
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal sealed class OperatorError(string message):Exception(message);
internal static class Local
{
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    internal const string LayerReference=@"C:\ProgramData\Siemens\Desigo\ABT\VirtualDevice\virtualdevice-image.qcow2";
    internal static void Require(bool ok,string reason){if(!ok)throw new OperatorError(reason);}
    internal static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
}

internal static class RuntimePackage
{
    internal const string Destination="";
    internal static string[] DeployedModels(string directory,string basePath)=>throw new NotSupportedException();
}

internal sealed record Slot(string Model,string Generation,string FirmwareId,string DiskRoot,object? Active=null);
internal static class Firmware
{
    internal static long VirtualSize()=>16*1024*1024;
    internal static string Fingerprint(string model)=>Local.Hash("base|kernel|"+model);
    internal static string Layer(string id,string generation,string? root)=>Path.Combine(root!,generation+".qcow2");
}

internal static class ProvaPortabile
{
    static void Reject(Action action)
    {
        try{action();}
        catch(OperatorError){return;}
        throw new InvalidOperationException("File errato accettato.");
    }

    static void Run(string program,string folder,params string[] args)
    {
        var info=new ProcessStartInfo(program){WorkingDirectory=folder,UseShellExecute=false,CreateNoWindow=true};
        foreach(var arg in args)info.ArgumentList.Add(arg);
        using var proc=Process.Start(info)!;
        if(!proc.WaitForExit(30000)){proc.Kill();throw new TimeoutException();}
        Local.Require(proc.ExitCode==0,"Verifica con "+Path.GetFileName(program)+" fallita.");
    }

    public static void Main(string[] args)
    {
        string tools=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"Siemens","Desigo","ABT","VirtualDevice","qemu");
        string img=args.FirstOrDefault()??(OperatingSystem.IsWindows()?Path.Combine(tools,"qemu-img.exe"):"/usr/bin/qemu-img");
        string zip=OperatingSystem.IsWindows()?Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"7-Zip","7z.exe"):"/usr/bin/7z";
        var root=Directory.CreateTempSubdirectory("abt-portable-");
        try {
            string dir=root.FullName;
            string FileAt(string file)=>Path.Combine(dir,file);
            const string model="PXC7.E400L";
            Directory.CreateDirectory(FileAt("Dev_Test"));
            File.WriteAllText(FileAt("Dev_Test/AbtNodeConfig.xml"),"<NodeConfig ModelNam=\"PXC7.E400L\"><BaDev ObjNam=\"AS_A\" InstID=\"101\"/></NodeConfig>");
            string source=FileAt("original.ABTArchive"),renamed=FileAt("copy.ABTArchive");
            Run(zip,dir,"a","-t7z","-bd","-bso0",source,"Dev_Test");
            File.Copy(source,renamed);
            var windows=Projects.FromPath(source);
            var w=new SimulationProject(windows.Id,windows.Name,windows.Version,Projects.Load(windows)){LegacyArchiveId=windows.ArchiveStamp};
            var l=ProjectStore.Read(renamed,"Copy.ABTArchive");
            var station=w.Stations.Single();
            string id=w.StationKey(station);
            string legacy=Local.Hash(w.LegacyArchiveId+"/"+station.Id);
            Local.Require(w.Id==l.Id && id==l.StationKey(l.Stations.Single()) &&
                w.StationKey(station,_=>false)==id && w.StationKey(station,x=>x==legacy)==legacy &&
                legacy!=id && Projects.IsCurrent(windows),"Identità del progetto o alias errati.");
            File.SetLastWriteTimeUtc(source,DateTime.UtcNow.AddDays(-1));
            Local.Require(!Projects.IsCurrent(windows) && Projects.FromPath(source).Id==w.Id,"Revisione archivio errata.");
            Console.WriteLine("OK  Archivio ABT identico dopo rinomina e ID legacy conservato");

            const string linuxBase="/var/lib/abt-sim/Runtime/VirtualDevice/virtualdevice-image.qcow2";
            var slot=new Slot(model,"original",Firmware.Fingerprint(model),dir);
            var path=Firmware.Layer(id,slot.Generation,dir);
            var size=Firmware.VirtualSize();
            string archive=FileAt("win.abtsim"), rest=FileAt("linux.qcow2"), result=FileAt("linux.abtsim");
            Run(img,dir,"create","-q","-f","qcow2","-u","-F","qcow2","-b",Local.LayerReference,path,size.ToString());
            StationArchive.Save(archive,"Project","AS_A",id,slot);
            void Restore(string file,string target,string code,string device,string version) =>
                StationArchive.RestoreLayer(file,code,device,target,size,version,disk=>ModelCatalog.ImportHeader(disk,linuxBase));
            Restore(archive,rest,id,model,slot.FirmwareId);
            void CheckLayer(string file) {
                var spec=JsonSerializer.Serialize(new{driver="qcow2",file=new{driver="file",filename=file},backing=(string?)null});
                Run(img,dir,"check","-q","json:"+spec);
            }
            CheckLayer(rest);
            string old=FileAt("legacy.abtsim");
            StationArchive.Save(old,"Project","AS_A",legacy,slot);
            var resolved=StationArchive.ImportKey(old,w,station,id,size);
            Local.Require(resolved==legacy && StationArchive.ImportKey(old,l,station,id,size)==id &&
                StationArchive.ImportKey(old,w with{LegacyArchiveId=Local.Hash("other")},station,id,size)==id,
                "Accettata o rifiutata erroneamente una vecchia identità.");
            Restore(old,FileAt("previous.qcow2"),resolved,model,slot.FirmwareId);
            Reject(()=>Restore(old,FileAt("mismatch.qcow2"),id,model,slot.FirmwareId));
            Console.WriteLine("OK  Vecchio archivio Windows accettato solo con l’alias del medesimo progetto e nodo");
            using(var disk=File.OpenRead(rest)){
                Reject(()=>ModelCatalog.ExportHeader(disk,size,"/other/path.qcow2"));
                var header=ModelCatalog.ExportHeader(disk,size,linuxBase);
                StationArchive.SaveLayer(result,"Project","AS_A",id,model,slot.FirmwareId,disk,size,header);
            }
            StationArchive.Restore(result,id,"roundtrip",model,dir);
            string round=FileAt("roundtrip.qcow2");
            CheckLayer(round);
            Local.Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(round)),
                "Il disco QCOW2 è cambiato.");
            Console.WriteLine("OK  File .abtsim Windows → Linux → Windows, qemu-img check e confronto byte per byte");
            string bad=FileAt("bad.qcow2");
            Reject(()=>Restore(archive,bad,legacy,model,slot.FirmwareId));
            Reject(()=>Restore(archive,bad,id,"PXC7.E400M",slot.FirmwareId));
            Reject(()=>Restore(archive,bad,id,model,Local.Hash("wrong")));
            using(var payload=ZipFile.Open(archive,ZipArchiveMode.Update)){
                using var digest=payload.GetEntry("sha256.txt")!.Open();
                digest.Write(new byte[64]);
            }
            Reject(()=>Restore(archive,bad,id,model,slot.FirmwareId));
            Local.Require(File.Exists(bad),"Mancata prova del digest.");
            Console.WriteLine("OK  Rifiuto di AS, modello, base, backing e SHA-256 incompatibili");
        }
        finally{root.Delete(recursive:true);}
    }
}
