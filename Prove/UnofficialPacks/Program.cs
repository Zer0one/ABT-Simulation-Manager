using System.IO.Compression;
namespace AbtSim;

// All writes are confined to a fresh temporary helper root. The two archives
// and the installed Siemens base are opened for reading only.
internal sealed partial class Guest
{
    internal void CheckProfileDisk(bool expected)
    {
        var nodes = Execute("query-named-block-nodes").EnumerateArray().ToArray();
        foreach (var name in new[] {"pxcfile","pxcdisk"}) {
            var found = nodes.Where(n => n.GetProperty("node-name").GetString() == name).ToArray();
            Local.Require(expected ? found.Length == 1 && found[0].GetProperty("ro").GetBoolean() : found.Length == 0,
                "Unexpected backing chain");
        }
    }
}

internal static class CheckPacks
{
    static void Check(bool ok) { if (!ok) throw new Exception("Test failed"); }
    static void Reject(Action operation)
    {
        try { operation(); }
        catch (OperatorError) { return; }
        throw new Exception("Expected rejection");
    }

    static void OfflineBoot(string root)
    {
        const string model = "PXC7.E400L";
        string id = Local.Hash(Guid.NewGuid().ToString("N")), generation = Guid.NewGuid().ToString("N");
        Firmware.CreateLayer(id, generation, model, root);
        string disk = Firmware.Layer(id, generation, root);
        foreach (string profile in new[]{"pxc", "siemens"}) {
            UnofficialPack.SetProfile(profile);
            using var vm = new Guest(disk, Firmware.Mac(id), null, model, observeBoot:true, usePxcProfile:true);
            vm.CheckProfileDisk(profile == "pxc");
            vm.VerifyOfflineBoot(model);
            vm.Act("stop");
            Check(vm.Done);
            Firmware.CheckLayer(id, generation, root);
            Console.WriteLine("OK offline boot, same AS disk, " + profile);
        }
        Firmware.DeleteLayer(id, generation, root);
        Directory.Delete(Path.GetDirectoryName(disk)!);
        UnofficialPack.SetProfile("pxc");
    }

    static int Main(string[] args)
    {
        if (args.Length != 3 || !Directory.Exists(args[0]) ||
            Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]))) != "ABT-Pack-Tests") {
            Console.WriteLine("Usage: CheckPacks scratchDirectory PXC.abtruntime PXG3.abtruntime");
            return 2;
        }
        string root = Path.Combine(Path.GetFullPath(args[0]),"ABT-Packs-"+Guid.NewGuid().ToString("N"));
        Check(!Path.Exists(root));
        Directory.CreateDirectory(root);
        Local.SetHelperRoot(root);
        string pxc = Path.GetFullPath(args[1]), pxg = Path.GetFullPath(args[2]);
        try {
            Check(UnofficialPack.Inventory(false,false).Length == 0);
            Check(UnofficialPack.PxcProfile == "siemens");
            Reject(()=>UnofficialPack.SetProfile("pxc"));
            Check(UnofficialPack.Detect(pxc)=="PXC" && UnofficialPack.Detect(pxg)=="PXG3");
            Reject(()=>UnofficialPack.Import(pxc,"PXG3"));
            UnofficialPack.Import(pxc,"PXC");
            Check(UnofficialPack.PxcProfile=="siemens" && PxcPack.Valid());
            UnofficialPack.SetProfile("pxc");
            Check(UnofficialPack.PxcProfile=="pxc");
            string copy=Path.Combine(root,"export.abtruntime");
            UnofficialPack.Export(copy,"PXC");
            UnofficialPack.Import(copy,"PXC");
            Check(UnofficialPack.PxcProfile=="pxc");
            string invalid=Path.Combine(root,"broken.abtruntime");
            File.Copy(copy,invalid);
            using(var zip=ZipFile.Open(invalid,ZipArchiveMode.Update)){
                zip.GetEntry("profile.qcow2")!.Delete();
                using var output=zip.CreateEntry("profile.qcow2").Open();
                output.Write(new byte[393216]);
            }
            Reject(()=>UnofficialPack.Import(invalid,"PXC"));
            Check(PxcPack.Valid() && PxcPack.Selected);
            string cloned=Path.Combine(root,"clone");
            PxcPack.CopyDeployment(PxcPack.Root,cloned);
            Check(PxcPack.SameDeployment(PxcPack.Root,cloned));
            foreach (var name in new[]{"manifest.json","profile.qcow2","pxc.enabled"})
                File.Delete(Path.Combine(cloned,name));
            Directory.Delete(cloned);
            Console.WriteLine("OK PXC import, selection, export, update, bad package, migration");
            OfflineBoot(root);
            UnofficialPack.Import(pxg,"PXG3");
            var packs=UnofficialPack.Inventory(true,false);
            Check(packs.Length==2 && packs.All(p=>p.Valid));
            Check(packs.Single(p=>p.Busy).Family=="PXC" && UnofficialPack.Models().Single()=="PXG3.W100-2");
            Console.WriteLine("OK simultaneous PXC and PXG3");
            string copy2=Path.Combine(root,"gateway.abtruntime");
            UnofficialPack.Export(copy2,"PXG3");
            UnofficialPack.Import(copy2,"PXG3");
            Check(UnofficialPack.PxcProfile=="pxc" && UnofficialPack.Inventory(false,true).Single(p=>p.Busy).Family=="PXG3");
            UnofficialPack.Remove("PXC");
            Check(UnofficialPack.PxcProfile=="siemens" && UnofficialPack.Models().Length==1);
            UnofficialPack.Import(copy,"PXC");
            UnofficialPack.Remove("PXG3");
            Check(!UnofficialPack.Installed && PxcPack.Valid());
            UnofficialPack.Remove("PXC");
            Check(UnofficialPack.Inventory(false,false).Length==0);
            Console.WriteLine("OK PXG3 export/update, independent removal, fallback Siemens");
            return 0;
        } finally {
            Local.Require(Path.GetFileName(root).StartsWith("ABT-Packs-",StringComparison.Ordinal)
                && (File.GetAttributes(root)&FileAttributes.ReparsePoint)==0, "Test folder changed");
            if (UnofficialPack.Installed) UnofficialPack.Remove("PXG3");
            if (Directory.Exists(PxcPack.Root)) UnofficialPack.Remove("PXC");
            foreach (var name in new[]{"export.abtruntime","gateway.abtruntime","broken.abtruntime"})
                File.Delete(Path.Combine(root,name));
            string runtime=Path.Combine(root,"Runtime");
            if(Directory.Exists(runtime) && !Directory.EnumerateFileSystemEntries(runtime).Any())
                Directory.Delete(runtime);
            if(!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }
    }
}
