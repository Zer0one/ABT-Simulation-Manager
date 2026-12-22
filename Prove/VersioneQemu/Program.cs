using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal sealed class OperatorError(string message) : Exception(message);
internal static class Local
{
    internal static string Root = "";
    internal static string LayerReference => RuntimeStore.BaseDisk;
    internal static string FileHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    internal static void Require(bool ok,string message) { if (!ok) throw new OperatorError(message); }
}

// Solo file sintetici sotto una directory temporanea. Nessun programma QEMU.
internal static class Program
{
    static void Archive(string path,string? version,bool corrupt=false)
    {
        var basis = new byte[2048];
        void Write(int offset,uint value) => BinaryPrimitives.WriteUInt32BigEndian(basis.AsSpan(offset),value);
        Write(0,0x514649fb); Write(4,3); Write(20,9); Write(28,512); Write(32,2);
        Write(36,1); Write(44,512); Write(52,1024); Write(56,1); Write(100,104);
        Write(104,0x0537be77); Write(108,16); Write(116,1536); Write(124,512);
        using var output = File.Create(path);
        using var zip = new ZipArchive(output,ZipArchiveMode.Create);
        var files = new List<object>();
        void Put(string name,byte[] content)
        {
            using var entry = zip.CreateEntry(name).Open();
            entry.Write(content);
            var sha256 = corrupt && name=="qemu/VERSION" ? new string('0',64) : Convert.ToHexString(SHA256.HashData(content));
            files.Add(new {name,bytes=content.Length,sha256});
        }
        if (version!=null) Put("qemu/VERSION",Encoding.UTF8.GetBytes(version));
        Put("virtualdevice-image.qcow2",basis);
        Put("zImage-virtualarm32.bin",[0]);
        Put("qemu/qemu-img.exe",[1]);
        Put("qemu/qemu-system-arm.exe",[2]);
        Put("qemu/share/VERSION","9.9.9"u8.ToArray());
        Put("manifest.json",JsonSerializer.SerializeToUtf8Bytes(new {version=1,models=new[]{"PXC7.E400L"},files}));
    }

    static void Main()
    {
        QemuChoice Ready(string id,string version)=>new(id,id,version,true,null,true,false,false);
        var exact=Ready("apt","7.2.0") with{Installed=false,Available=false,Installable=true};
        var newer=Ready("apt-new","7.2.22");
        var major=Ready("other","10.0.13");
        var unsupported=Ready("bad","7.2.0") with{Available=false,Reason="Incompatibile"};
        var preferred=Ready("preferred","7.2.22");
        string? Find(params QemuChoice[] choices)=>QemuMatch.Suggest("7.2.0",choices,"preferred");
        Local.Require(Find(newer,exact,major)=="apt" && Find(major,newer,unsupported)=="apt-new"
            && Find(unsupported)==null && Find()==null && Find(newer,preferred)=="preferred"
            && Find(Ready("ten","7.2.10"),Ready("nine","7.2.9"))=="nine"
            && Find(exact,Ready("present","7.2.0"))=="present"
            && QemuMatch.Suggest(null,[newer],null)==null,"Suggerimento QEMU errato");
        Console.WriteLine("OK  QEMU esatto, più vicino, già attivo, installato, incompatibile o assente");
        var temp = Directory.CreateTempSubdirectory("abt-version-");
        try {
            string path=Path.Combine(temp.FullName,"qa.abtruntime");
            void Test(string? content,string? expected)
            {
                Local.Root=Path.Combine(temp.FullName,Guid.NewGuid().ToString("N"));
                Archive(path,content);
                RuntimeStore.Import(path);
                Local.Require(RuntimeStore.QemuVersion==expected && RuntimeStore.Models().Length==1,"Versione o modello inattesi.");
                var files=Directory.GetFileSystemEntries(RuntimeStore.Root);
                Local.Require(files.Length==(expected==null?3:4) && files.All(File.Exists),"File inattesi nel runtime.");
                if (expected!=null) {
                    string version=Path.Combine(RuntimeStore.Root,"qemu-version.txt");
                    Local.Require(File.ReadAllText(version)==expected,"Versione non normalizzata.");
                    if (OperatingSystem.IsLinux())
                        Local.Require(File.GetUnixFileMode(version)==UnixFileMode.UserRead,"Permessi della versione.");
                }
            }
            foreach (var value in new[]{null,"","7.2","7.2.0+build","7.2.0\n8.0.0","7.2.0\0","7.2.0"+new string(' ',60)})
                Test(value,null);
            Test("\uFEFF007.02.00\r\n","7.2.0");
            Test("10.0.13\n","10.0.13");
            Archive(path,"7.2.0",corrupt:true);
            var staging=temp.CreateSubdirectory("integrity");
            bool rejected=false;
            try { RuntimePackage.ExtractLinux(path,staging.FullName); } catch (OperatorError) { rejected=true; }
            Local.Require(rejected && !File.Exists(Path.Combine(staging.FullName,"qemu-version.txt")),
                "Accettata una versione con impronta errata.");
            rejected=false;
            try { RuntimeStore.Import(path); } catch (OperatorError) { rejected=true; }
            Local.Require(rejected && RuntimeStore.QemuVersion=="10.0.13","Importazione corrotta o rollback errato.");
            string metadata=Path.Combine(RuntimeStore.Root,"qemu-version.txt");
            File.Delete(metadata);
            File.WriteAllText(metadata,"dati illeggibili");
            Local.Require(RuntimeStore.QemuVersion==null && RuntimeStore.Models().Length==1,"Metadato locale non valido.");
            if (OperatingSystem.IsLinux()) {
                File.WriteAllText(metadata,"10.0.13");
                Archive(path,null);
                RuntimeStore.Import(path);
                Local.Require(RuntimeStore.QemuVersion==null && !File.Exists(metadata),"Versione residua dopo la sostituzione del runtime.");
            }
            Console.WriteLine("OK VERSION facoltativa, normalizzazione, integrità e importazione Linux senza binari Windows");
        } finally { temp.Delete(true); }
    }
}
