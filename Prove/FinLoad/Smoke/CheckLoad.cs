// Standalone .NET 8 test. No application services, station drives, network or QEMU guests.
// dotnet run --project Prove/FinLoad/Smoke/FinLoad.csproj -- <pack-1.2.abtruntime> [test-1.2.1.abtruntime]
// On Windows add -p:LinuxProbe=true before -- to exercise Linux pack I/O.
// qemu-img and qemu-io are used only on the native platform, on disposable files.
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.IO.Compression;
using System.Security.Cryptography;

namespace AbtSim;

internal sealed class OperatorError(string message) : Exception(message);
internal static class Local
{
    internal static readonly string Root = Directory.CreateTempSubdirectory("FinLoad-").FullName;
    internal static string Siemens => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Siemens","Desigo","ABT","VirtualDevice");
    internal static string Binary(string name) => OperatingSystem.IsWindows()
        ? Path.Combine(Siemens,"qemu",name + ".exe") : "/usr/bin/" + name;
    internal static void Require(bool ok, string text) { if (!ok) throw new OperatorError(text); }
    // A PXC verification must never run during this check.
    internal static string Kernel => throw new NotSupportedException();
    internal static string FileHash(string _) => throw new NotSupportedException();
}
internal static class Firmware
{
    internal static bool Installed => false;
    internal static bool Current => false;
    internal static string BaseHash => throw new NotSupportedException();
}
internal static class RuntimeStore
{
    internal static string BaseHash => throw new NotSupportedException();
    internal static string KernelHash => throw new NotSupportedException();
}

internal static class CheckLoad
{
    const long Load = 59224064, Cache = 104267776;
    const int LoadSize = 1047963, CacheSize = 2745930;
    // Test fixture only. The product binds module approvals to signed releases.
    const string Loader12 = "D478FFBAB0C845E6C94FE5E0D0BCF5D89C1E3269CDBB5478F145D12C1D3E61D0";
    const string LoadOriginal = "B557263098BEC6314457D80C68A80EBB6D58E5B9E043D622D79D3D14FBD115AE";
    static readonly HashSet<string> Receipts = [];
    static string UnderRoot(string file) => Path.Combine(Local.Root,file);
    static string Layer => UnderRoot("Station A.qcow2");
    static string Reference => UnderRoot("expected.raw");
    static string Hash(string file) {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s));
    }
    static void Check(bool success,string context) {
        if (!success) throw new Exception(context);
    }
    static void Reject(Action operation) {
        try { operation(); }
        catch (OperatorError) { return; }
        throw new Exception("Invalid input accepted");
    }
    static ExtraProfile Install(string archive, string version) {
        Check(UnofficialPack.Detect(archive) == "PXG3", "Detection");
        UnofficialPack.Import(archive, "PXG3");
        var profile = UnofficialPack.Verify(UnofficialPack.Model);
        var signed = version is not ("1.0" or "1.1");
        Check(profile.HasFinModule == (version != "1.0") && profile.HasFinLoadModule == signed &&
            (signed ? profile.Signed?.Release == version : profile.Signed == null),
            "Incorrect profile variant");
        if (profile.Signed is { } release)
            Receipts.Add(Convert.ToHexString(SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(release))));
        var item = UnofficialPack.Inventory(false,true).Single();
        Check(item.Version == version && item.Busy && item.Valid && item.Family == "PXG3", "Inventory");
        Console.WriteLine("OK import, verification, inventory " + version);
        return profile;
    }
    static byte[] Read(string file,long offset,int size) {
        var result = new byte[size];
        using var stream = File.OpenRead(file);
        stream.Position = offset;
        stream.ReadExactly(result);
        return result;
    }
    static void Patch(string file,long offset,byte[] bytes) {
        using var stream = File.Open(file,FileMode.Open,FileAccess.Write);
        stream.Position = offset;
        stream.Write(bytes);
    }
    static void Tool(string tool,params string[] args) {
        var p = new ProcessStartInfo(Local.Binary(tool)){ WorkingDirectory = Local.Root,
            UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) p.ArgumentList.Add(a);
        using var child = Process.Start(p) ?? throw new Exception(tool);
        if (!child.WaitForExit(90000)) { child.Kill(); child.WaitForExit(); throw new TimeoutException(tool); }
        Check(child.ExitCode == 0, tool + " " + args[0]);
    }
    static void Unchanged(Action step) {
        var hash = Hash(Layer);
        var date = File.GetLastWriteTimeUtc(Layer);
        step();
        Check(Hash(Layer) == hash && File.GetLastWriteTimeUtc(Layer) == date, "Station mutated on refusal or no-op");
    }
    static void ExercisePacks(ExtraProfile v12,string exported,string? next,string legacy) {
#if ABT_LINUX
        bool native = OperatingSystem.IsLinux();
#else
        bool native = OperatingSystem.IsWindows();
#endif
        string baseFile = v12.BaseDisk;
        var loadPath = Path.Combine(UnofficialPack.Root,"finload.bin");
        var builderPath = Path.Combine(UnofficialPack.Root,"finbuilder.bin");
        var oldLoad = Read(baseFile,Load,LoadSize);
        var oldCache = Read(baseFile,Cache,CacheSize);
        Check(Convert.ToHexString(SHA256.HashData(oldLoad)) == LoadOriginal, "Unexpected baExt extent");

        // Reference content is rebuilt from the package, independently of the overlay.
        // On a cross-compiled target verify the package operations without running QEMU.
        void Apply(ExtraProfile p, bool enabled,int minutes) {
            var template = File.ReadAllBytes(builderPath);
            var expected = enabled ? FinCatalog.Configure(template,minutes,p.Signed) : oldCache;
            if (enabled && minutes != 2) {
                Check(FinCatalog.ConfiguredMinutes(expected,out var digest) == minutes, "Duration");
                if (p.Signed != null) Check(digest == p.Signed.CatalogHash, "Wrong Builder catalog");
            }
            if (!native) return;
            FinCatalog.Prepare(p,Layer,enabled,minutes);
            Patch(Reference,Load,p.HasFinLoadModule ? File.ReadAllBytes(loadPath) : oldLoad);
            Patch(Reference,Cache,expected);
            Tool("qemu-img","check","-q","-f","qcow2",Layer);
            Tool("qemu-img","compare","-q","-f","qcow2","-F","raw",Layer,Reference);
            Console.WriteLine($"OK full 2 GiB comparison, version={p.Signed?.Release ?? "1.1"}, cache={(enabled ? minutes : 0)} min");
        }
        if (native) {
            File.Copy(baseFile,Reference);
            Tool("qemu-img","create","-q","-f","qcow2","-F","raw","-b",baseFile,Layer);
            foreach (long at in new[] {Load - 512,Load + LoadSize,Cache - 512,Cache + CacheSize,900L << 20}) {
                Tool("qemu-io","-f","qcow2","-c",$"write -q -P 90 {at} 512",Layer);
                Patch(Reference,at,Enumerable.Repeat((byte)90,512).ToArray());
            }
            var v11 = v12 with { HasFinLoadModule = false, Signed = null };
            Unchanged(() => FinCatalog.Prepare(v11,Layer,false,2));
            // A bad module must never leave the cache half-applied.
            var b = File.ReadAllBytes(loadPath)[0];
            Patch(loadPath,0,[(byte)(b ^ 1)]);
            try {
                Reject(() => UnofficialPack.Verify(UnofficialPack.Model));
                Unchanged(() => Reject(() => FinCatalog.Prepare(v12,Layer,true,30)));
            } finally { Patch(loadPath,0,[b]); }
        } else Console.WriteLine("Cross-compiled package validation only. Native QEMU overlay tests skipped.");
        Apply(v12,false,2);
        foreach (var m in new[]{2,1,1440,30}) Apply(v12,true,m);
        if (native) {
            Unchanged(() => FinCatalog.Prepare(v12,Layer,true,30));
            Unchanged(() => Reject(() => FinCatalog.Prepare(v12,Layer,true,1441)));
        }
        if (next != null) {
            var v121 = Install(next,"1.2.1");
            Check(v121.BaseHash == v12.BaseHash && v121.KernelHash == v12.KernelHash,"Fixture identity");
            Check(v121.Signed!.LoaderHash != v12.Signed!.LoaderHash &&
                v121.Signed.BuilderHash != v12.Signed.BuilderHash &&
                v121.Signed.CatalogHash != v12.Signed.CatalogHash, "Need independent loader and Builder fixtures");
            Check(Hash(loadPath) == v121.Signed.LoaderHash && Hash(builderPath) == v121.Signed.BuilderHash, "Fixture hash");
            // Same setting, new catalog. Both byte sequences must now match 1.2.1.
            Apply(v121,true,30);
            if (native) Unchanged(() => FinCatalog.Prepare(v121,Layer,true,30));
        }
        var original = Install(legacy,"1.1");
        Check(original.BaseHash == v12.BaseHash,"1.1 base identity");
        Apply(original,true,30);
        var restored = Install(exported,"1.2");
        Check(restored == v12, "Signed reinstallation changed deployment");
        Apply(restored,true,30);
        if (native) {
            Apply(v12 with { HasFinLoadModule=false, Signed=null },false,2);
            Apply(restored,true,2);
            Tool("qemu-io","-f","qcow2","-c",$"write -q -P 0 {Load} 512",Layer);
            Unchanged(() => Reject(() => FinCatalog.Prepare(restored,Layer,false,2)));
            Check(Hash(baseFile) == v12.BaseHash, "Base changed");
            Check(!Directory.EnumerateFiles(Local.Root,".fin-*").Any(), "Module staging residue");
            Console.WriteLine("OK downgrade, no-op, invalid module, duration and unknown overlay refusal. Base unchanged.");
            File.Delete(Reference);
            File.Delete(Layer);
        }
    }

    static JsonObject ReadManifest(string archive) {
        using var z=ZipFile.OpenRead(archive);
        using var s=z.GetEntry("manifest.json")!.Open();
        return JsonNode.Parse(s)!.AsObject();
    }
    static void ReplaceManifest(string path,JsonObject json,bool removeLoader=false) {
        using var z=ZipFile.Open(path,ZipArchiveMode.Update);
        if (removeLoader) z.GetEntry("finload.bin")!.Delete();
        z.GetEntry("manifest.json")!.Delete();
        using var s=z.CreateEntry("manifest.json").Open();
        s.Write(System.Text.Encoding.UTF8.GetBytes(json.ToJsonString()));
    }

    static void CheckArchives(string path,string? fixture) {
        string input = UnderRoot("input.abtruntime"), exported = UnderRoot("out.abtruntime");
        File.Copy(path,input);
        var manifest = ReadManifest(input);
        Check(manifest.Count == 11 && manifest["version"]!.GetValue<int>() == 2, "Signed manifest schema");
        var profile = Install(input,"1.2");
        Check(FinCatalog.LoadFileName == "finload.bin" && FinCatalog.LoadModuleLength == LoadSize, "Loader identity");
        Check(Hash(Path.Combine(UnofficialPack.Root,"finload.bin")) == Loader12 &&
            profile.Signed!.LoaderHash == Loader12, "Loader digest");
        Check(Hash(Path.Combine(UnofficialPack.Root,"finbuilder.bin")) == FinCatalog.ModuleDigest, "Cache digest");
        UnofficialPack.Export(exported,"PXG3");
        using (var z = ZipFile.OpenRead(exported)) {
            var names = z.Entries.Select(e=>e.FullName).Order().ToArray();
            Check(names.SequenceEqual(new[]{"Image","base.raw","finbuilder.bin","finload.bin","manifest.json","rtc.raw"}.Order()),
                  "Exported entries");
        }
        Check(Install(exported,"1.2") == profile, "Version 1.2 round trip");
        Console.WriteLine("OK signed export and re-import");
        void RejectChange(JsonObject altered,string test) {
            ReplaceManifest(input,altered);
            Reject(() => UnofficialPack.Import(input,"PXG3"));
            Check(UnofficialPack.Get(UnofficialPack.Model) == profile, "Invalid manifest changed deployment");
            Console.WriteLine("OK rejected " + test);
        }
        var bad = manifest.DeepClone().AsObject();
        var signature = bad["signature"]!.GetValue<string>();
        bad["signature"] = (signature[0]=='A' ? "B" : "A") + signature[1..];
        RejectChange(bad,"altered signature");
        bad = manifest.DeepClone().AsObject();
        bad["release"]="1.2.1";
        RejectChange(bad,"altered release");
        var legacy = manifest.DeepClone().AsObject();
        legacy["version"]=1;
        foreach (var name in new[]{"release","builderHash","loaderHash","catalogHash","signature"}) legacy.Remove(name);
        Check(legacy.Count == 6,"Invalid legacy test manifest");
        RejectChange(legacy,"unsigned six-entry archive");
        ReplaceManifest(input,manifest);
        using (var z=ZipFile.Open(input,ZipArchiveMode.Update)) {
            using var s=z.GetEntry("finload.bin")!.Open();
            s.Position=LoadSize-1;
            var last=s.ReadByte();
            s.Position=LoadSize-1;
            s.WriteByte((byte)(last^1));
        }
        Reject(() => UnofficialPack.Import(input,"PXG3"));
        Check(UnofficialPack.Verify(UnofficialPack.Model) == profile,"Bad import replaced valid installation");
        Console.WriteLine("OK modified loader rejected and previous installation retained");
        ReplaceManifest(input,legacy,removeLoader:true);
        string? future = fixture == null ? null : UnderRoot("future.abtruntime");
        if (future != null) File.Copy(fixture!,future);
        ExercisePacks(profile,exported,future,input);
        using (var z=ZipFile.Open(input,ZipArchiveMode.Update)) z.GetEntry("finbuilder.bin")!.Delete();
        Check(Install(input,"1.0").BaseHash == profile.BaseHash,"1.0 base identity");
        // Finload without the 1.1 cache is neither a 1.1 nor a 1.2 pack.
        using (var z=ZipFile.Open(input,ZipArchiveMode.Update)) {
            using var s=z.CreateEntry("finload.bin").Open();
            s.Write(new byte[LoadSize]);
        }
        Reject(() => UnofficialPack.Detect(input));
        Reject(() => UnofficialPack.Import(input,"PXG3"));
        Check(UnofficialPack.Inventory(false,false).Single().Version=="1.0","Partial pack replaced 1.0");
        Console.WriteLine("OK 1.1/1.0 downgrade, rejection of partial pack");
    }

    static int Main(string[] args) {
        try { Run(args); return 0; }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    static void Run(string[] args) {
        if (args.Length is not (1 or 2) || args.Any(file => !File.Exists(file)))
            throw new ArgumentException("Supply signed PXG3 1.2 .abtruntime and optional test fixture 1.2.1");
        string input = Path.GetFullPath(args[0]);
        string root = Local.Root;
        try {
            Check(new DriveInfo(root).AvailableFreeSpace >= (7L << 30),"Need at least 7 GiB free in temporary storage");
            Check(!UnofficialPack.Installed,"Expected clean private root");
            CheckArchives(input, args.Length > 1 ? Path.GetFullPath(args[1]) : null);
        } finally {
            // No recursive deletion, even on test failure.
            Check(Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
                Path.GetFileName(root).StartsWith("FinLoad-",StringComparison.Ordinal) &&
                !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint),"Test root changed");
            if (UnofficialPack.Installed) UnofficialPack.Remove("PXG3");
            foreach (var file in new[]{Layer,Reference,UnderRoot("out.abtruntime"),UnderRoot("input.abtruntime"),UnderRoot("future.abtruntime")})
                File.Delete(file);
            var history=UnderRoot("FinReleaseHistory");
            if (Directory.Exists(history)) {
                Check(!File.GetAttributes(history).HasFlag(FileAttributes.ReparsePoint),"History changed");
                foreach (var digest in Receipts) {
                    var path=Path.Combine(history,digest+".json");
                    if (!File.Exists(path)) continue;
                    Check(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) &&
                          Hash(path) == digest,"Receipt changed");
                    File.Delete(path);
                }
                Directory.Delete(history);
            }
            if (Directory.Exists(UnderRoot("Runtime"))) Directory.Delete(UnderRoot("Runtime"));
            Directory.Delete(root);
            Console.WriteLine("OK temporary helper, layer and station data removed");
        }
    }
}
