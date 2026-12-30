using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal sealed partial class Manager {
    internal object TestGate=>gate;
}

// Nessun adattatore, profilo, componente Siemens o processo esterno.
// Ogni attesa viene controllata dalla prova anziché da un ritardo arbitrario.
internal static class Fixture {
    internal static Action<string> Step=_=>{};
    internal static string? MissingDisk;
    internal static readonly ConcurrentDictionary<int,string> States=new();
    internal static readonly ConcurrentDictionary<int,string> Profiles=new();
    internal static readonly ConcurrentDictionary<int,int> Polls=new();
}
internal sealed record Station(string Id,string Code,string Model,int? Instance,string? Ip,string? Description=null,int? UdpPort=47808);
internal static class Projects { public const int MaxDescription=512; }
internal sealed class OperatorError(string message):Exception(message);
internal static class Local {
    public static string Profile=>throw new NotSupportedException();
    public const string BaseDisk="fiction",OriginalSiemens="unused";
    public static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    public static void Require(bool ok,string reason){if(!ok)throw new OperatorError(reason);}
    public static string Error(Exception e)=>e.Message;
}
internal static class ProfileFiles {
    public static T? Load<T>(string path) where T:class=>null;
    public static void Save<T>(string path,T value){}
}
internal sealed class HelperStorage {
    public HelperStorage(string profile,bool live){if(live)throw new InvalidOperationException();}
    public string Current=>"test";
    public string? NewDiskFolder()=>null;
    public object Info(ManagerState store,bool working=false)=>new{busy=working};
    public void Change(Request req,ref RegistryStore db, ref ManagerState store)=>throw new NotSupportedException();
}
internal sealed class RegistryStore:IDisposable {
    static string? snapshot;
    public RegistryStore(string path){}
    public ManagerState Read()=>snapshot==null?new():JsonSerializer.Deserialize<ManagerState>(snapshot)!;
    public void Save(ManagerState store){Fixture.Step("save");snapshot=JsonSerializer.Serialize(store);}
    public void Dispose(){}
}
internal static class HelperLogin {
    public static bool Enabled;
    public static void Set(bool value){Fixture.Step("login"); Enabled=value;}
    public static string? Issue()=>Enabled?null:"login unavailable";
}
internal static class HelperAccess { public static bool Permitted(string op)=>true; }
internal sealed record LanDevice(string Id,string Name,bool Up);
internal sealed record NetworkOptions(string? DeviceId,string? DeviceName,LanDevice[] Devices,string Revision,string? Issue) {
    public object[] Users{get;init;}=[];
    public static LanDevice Nic=new(Guid.NewGuid().ToString(),"test",true);
    public static NetworkOptions Read(ManagerState s)=>new(Nic.Id,Nic.Name,[Nic],"test",null);
    public static bool UsesNpcap(ManagerState s,Slot? slot)=>slot?.Active?.Npcap??(slot?.Npcap==true||s.DefaultNpcap);
    public static LanDevice RequireOnline(string id)=>Nic;
}
internal sealed class BacnetWatch:IDisposable {
    public void Dispose(){}
    public void Forget(string id){}
    public void Reconcile(Dictionary<string,string> c){}
    public (string State,string Detail) Read(string id,string state,Session? vm,TapRow? t,Station s,string? observed,out string? ip){
        ip=null;return ("off","");
    }
}
internal static class TapAddress { public static string? Read(string id,string mac)=>null; }
internal sealed record TapDevice(int Number,string Name,string Guid,string Status,string? Reason);
internal static class TapDevices {
    public const string InUse="busy";
    static readonly ConcurrentDictionary<int,TapDevice> Devices=new();
    public static TapDevice[] Scan(){Fixture.Step("scan");return Devices.Values.ToArray();}
    public static void Block(int number)=>Devices[number]=Devices[number] with{Status="blocked",Reason=InUse};
    public static TapDevice Create(int n){
        Fixture.Step("create"+n);
        var tap=new TapDevice(n,"ABTSimTAP"+n.ToString("D2"),Guid.NewGuid().ToString(),"free",null);
        if(!Devices.TryAdd(n,tap))throw new InvalidOperationException("Duplicate TAP");
        return tap;
    }
    public static void Remove(int n,string guid)=>Devices.TryRemove(n,out _);
}
internal static class PxcPack {
    public static bool Valid()=>UnofficialPack.HasPxc;
}
internal static class FinCatalog {
    public const int DefaultMinutes=2, MaxMinutes=1440;
    public static bool Module;
    public static bool Available=>Module&&UnofficialPack.Installed;
}
internal static class UnofficialPack {
    public static bool IsCustom(string model)=>model.Equals("PXG3.W100-2",StringComparison.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string,bool> installed=new();
    public static string PxcProfile{get;private set;}="siemens";
    public static bool Installed=>installed.ContainsKey("PXG3");
    public static string[] Models()=>Installed?["PXG3.W100-2"]:[];
    public static bool HasPxc=>installed.ContainsKey("PXC");
    public static void RequirePxcProfile()=>Local.Require(HasPxc,"Missing pack");
    public record PackInfo(string Family,bool Busy,bool Valid);
    public static PackInfo[] Inventory(bool pxcBusy,bool pxgBusy)=>installed.Keys.Select(family=>new PackInfo(family,family=="PXC"?pxcBusy:pxgBusy,true)).ToArray();
    public static bool Affects(string family,string? model)=>family=="PXG3"?IsCustom(model??""):model=="PXC7.E400L";
    public static string Detect(string path)=>path=="pxc.abtruntime"?"PXC":"PXG3";
    public static void Import(string path,string family){
        Fixture.Step("pack-"+family);
        Local.Require(Detect(path)==family,"Missing pack");
        installed[family]=true;
    }
    public static void Export(string path,string family)=>Local.Require(installed.ContainsKey(family),"Missing pack");
    public static void SetProfile(string mode){
        Local.Require(mode=="siemens"||mode=="pxc"&&installed.ContainsKey("PXC"),"Missing pack");
        PxcProfile=mode;
    }
    public static void Remove(string family){
        Fixture.Step("remove-"+family);
        Local.Require(installed.TryRemove(family,out _),"Missing pack");
        if(family=="PXC")PxcProfile="siemens";
    }
}
internal static class Firmware {
    public static bool Arm64{get;set;}
    public static bool HasQemuIo=>Arm64;
    public const string BaseHash="test";
    public static string[] Models()=>["PXC7.E400L"];
    public static bool Installed=>true;
    public static bool Current=>true;
    public static bool BootTested(string m)=>false;
    public static string Fingerprint(string m)=>m;
    public static string Layer(string id,string gen,string? folder)=>id==Fixture.MissingDisk?"":typeof(Firmware).Assembly.Location;
    public static string Mac(string id)=>SimulationProject.VmMac(id);
    public static long VirtualSize()=>1;
    public static void CheckSource(string model)=>Fixture.Step("source");
    public static void CreateLayer(string id,string gen,string model,string? folder)=>Fixture.Step("disk");
    public static void DeleteLayer(string id,string gen,string? folder)=>Fixture.Step("delete");
    public static void CheckLayer(string id,string gen,string? folder){}
}
internal static class Vault {
    public static bool Present=>true;
    public static string Get()=>throw new NotSupportedException();
    public static void Set(string value)=>throw new NotSupportedException();
    public static void Migrate()=>throw new NotSupportedException();
}
internal static class RuntimePackage {
    public static void Export(string path)=>throw new NotSupportedException();
    public static void Deploy(string path)=>throw new NotSupportedException();
}
internal static class DiskStorage { public static void CheckFolder(string path){} }
internal sealed class Guest:IDisposable {
    public Guest(string path,string mac,string? tap,string model){}
    public string State()=>"prelaunch";
    public void Dispose(){}
}
internal sealed class IArchiveDialogs {
    public string Choose(bool export,string code){Fixture.Step("dialog");return "test";}
    public bool Confirm(string project,string code,DateTimeOffset saved,bool replace)=>true;
}
internal static class StationArchive {
    public static void Save(string path,string project,string code,string id,Slot slot)=>Fixture.Step("export");
    public static string ImportKey(string path,SimulationProject p,Station s,string id,long size)=>id;
    public static DateTimeOffset Restore(string path,string id,string gen,string model,string? folder){
        Fixture.Step("import");return DateTimeOffset.UtcNow;
    }
}
internal static class VmProcess {
    public static Process StartMonitor(Session s){
        var p=Process.GetCurrentProcess();
        s.Worker=p.Id;s.Created=p.StartTime.ToUniversalTime().Ticks;
        return p;
    }
}
internal sealed record MonitorRequest(string Op,string? Id=null,string? Generation=null,string? FirmwareId=null,int? Tap=null,
    string? DeviceId=null,string? Model=null,bool Npcap=false,string? DiskRoot=null,string? Profile=null,bool FinCache=false,
    int FinCacheMinutes=FinCatalog.DefaultMinutes);
internal sealed record MonitorResult(string State,int Pid,long Started,string? Error=null,bool ForceStop=false,
    string? LinkIssue=null,string? CurrentIp=null,string? PrimaryHint=null);
internal static class MonitorWorker {
    public static MonitorResult Send(Session vm,MonitorRequest req){
        var instance=vm.Instance!.Value;
        if(req.Op=="start"){
            Local.Require(req.Profile!=null&&req.Profile==vm.Profile,"Missing or inconsistent profile");
            Local.Require(req.FinCache==vm.FinCache&&(!req.FinCache||req.Profile=="pxg3"),"Unexpected FIN cache option");
            Local.Require(req.FinCacheMinutes==vm.FinCacheMinutes,"Inconsistent FIN duration in worker request");
            Fixture.Profiles[instance]=req.Profile!;
        }
        if(req.Op=="status")Fixture.Polls.AddOrUpdate(instance,1,(_,n)=>n+1);
        Fixture.Step(req.Op+"-"+instance);
        string state=req.Op switch{
            "start" or "restart" or "resume"=>"running","pause"=>"paused","stop"=>"stopped",
            "status"=>Fixture.States[instance],_=>throw new NotSupportedException()
        };
        Fixture.States[instance]=state;
        // Distinct synthetic QEMU PIDs, separate from the shared monitor process.
        return new(state,instance-800000,1);
    }
}
