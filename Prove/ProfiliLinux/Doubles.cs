using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

// Solo file sintetici sotto una directory temporanea, nessuna rete o VM reale.
internal sealed record Station(string Id,string Code,string Model,int? Instance,string? Ip,string? Description=null,int? UdpPort=47808);
internal static class Projects { public const int MaxDescription=512; }
internal sealed class OperatorError(string message):Exception(message);
internal sealed record Request(string Op,string? ProjectId=null,string? StationId=null,int? Number=null,string? ImageId=null,
    string? Value=null,string? Revision=null,bool Force=false,bool Remember=false,string? Mode=null,string? DeviceId=null,
    string? ConnectionId=null,int Protocol=0,SimulationProject? Snapshot=null,string[]? StationIds=null);
internal sealed record Answer(bool Ok,object? Data=null,string? Error=null,int Status=200);
internal static class Local {
    internal static readonly string Root=Directory.CreateTempSubdirectory("abt-profiles-").FullName;
    public static string Profile=>Root;
    public static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    public static string Error(Exception e)=>e.Message;
    public static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    public static string FileHash(string path)=>Hash(path);
    public static void Require(bool ok,string message){if(!ok)throw new OperatorError(message);}
}
internal static class PrivateSettings {
    public static void Save<T>(string file,T value){
        string tmp=file+".tmp";
        File.WriteAllBytes(tmp,JsonSerializer.SerializeToUtf8Bytes(value,Local.Json));
        File.Move(tmp,file,true);
    }
    public static T? Load<T>(string file) where T:class =>
        File.Exists(file)?JsonSerializer.Deserialize<T>(File.ReadAllBytes(file),Local.Json):null;
}
internal static class DataPaths {
    public static void VerifyCurrent(){}
    public static string Disk(string id,string? root)=>Path.Combine(Local.Root,"Disks",id+".fake");
}
internal static class RuntimeStore {
    public const string Kernel="kernel",BaseHash="base",BaseDisk="base",Pxc="PXC7.E400L";
    public static string[] Models()=>[Pxc];
    public static void Import(string path,bool used,HashSet<string> extra)=>throw new NotSupportedException();
}
internal static class SimulatorVault {
    public static string Load(string id)=>"fixture";
    public static void Save(string id,string value)=>throw new NotSupportedException();
}
internal static class PxcPack {
    public static string Root=>Path.Combine(Local.Root,"pack");
    public static bool Valid()=>Directory.Exists(Root);
}
internal static class FinCatalog {
    public const int DefaultMinutes=2, MaxMinutes=1440;
    public static bool Available=>true;
}
internal static class UnofficialPack {
    internal sealed record Pack(string Family,bool Busy,bool Valid);
    public static bool Installed=>true;
    public static string PxcProfile="siemens";
    public static bool RejectRemoval;
    public static string[] Models()=>["PXG3.W100-2"];
    public static bool IsCustom(string m)=>Models().Contains(m);
    public static string Get(string m)=>m;
    public static bool Affects(string f,string m)=>f=="PXC"?m==RuntimeStore.Pxc:IsCustom(m);
    public static Pack[] Inventory(bool pxc,bool pxg)=>PxcPack.Valid()?
        [new("PXC",pxc,true),new("PXG3",pxg,true)]:[new("PXG3",pxg,true)];
    public static string Detect(string path)=>path;
    public static void Import(string path,string family)=>Directory.CreateDirectory(PxcPack.Root);
    public static void Export(string path,string family){}
    public static void Remove(string family){
        Local.Require(!RejectRemoval,"Simulated removal error");
        Directory.Delete(PxcPack.Root);
        PxcProfile="siemens";
    }
    public static void RequirePxcProfile()=>Local.Require(PxcPack.Valid(),"Pack absent");
    public static void SetProfile(string mode)=>PxcProfile=mode;
}
internal static class CpuAffinity {
    internal static int Capacity {get;set;}=4;
}
internal static class Vm {
    public static string Arm64=>Path.Combine(Local.Root,"qemu-system-aarch64");
    public static string Fingerprint(string m)=>m;
}
internal sealed record VmCommand(string Op,string Token,string? Id=null,string? Model=null,string? Key=null);
internal sealed record VmReply(bool Ok,string State,int Pid,string? Token=null,string? Id=null,int Protocol=1,bool ForceStop=false,string? Error=null);
internal static class VmHost {
    sealed record Registered(VmLease Lease);
    public static readonly ConcurrentDictionary<int,VmReply> Active=new();
    public static readonly ConcurrentDictionary<string,string> Started=new();
    public static readonly ConcurrentQueue<(string? Id,string Op)> Calls=new();
    public static string? FailResume;
    public static string? CheckTap(BridgeInfo network,string name,bool owned)=>null;
    public static bool Ready(int n)=>true;
    public static VmReply Call(int tap,VmCommand cmd){
        Calls.Enqueue((cmd.Id,cmd.Op));
        if(cmd.Op=="resume" && cmd.Id==FailResume)throw new IOException("Simulated VM channel failure");
        var stopped=new VmReply(true,"stopped",0);
        if(cmd.Op=="start"){
            var lease=PrivateSettings.Load<Dictionary<string,Registered>>(Path.Combine(Local.Root,"stations.json"))![cmd.Id!].Lease;
            Local.Require(cmd.Token==lease.Token && lease.Tap==tap,"Invalid lease");
            Started[cmd.Id!]=lease.Profile??throw new InvalidOperationException();
            File.WriteAllText(DataPaths.Disk(cmd.Id!,null),"fixture");
            return Active[tap]=new(true,"running",100+tap,cmd.Token,cmd.Id);
        }
        if(!Active.TryGetValue(tap,out var vm))return stopped;
        Local.Require(vm.Token==cmd.Token,"Wrong token");
        if(cmd.Op=="status")return vm;
        if(cmd.Op=="stop"){Active.TryRemove(tap,out _);return stopped;}
        return Active[tap]=vm with {State=cmd.Op=="pause"?"paused":"running"};
    }
}
internal sealed record BridgeInfo(string DeviceId,string[] Devices,string Revision,string? Issue,bool Busy,int[]? TapNumbers=null){
    public bool Owns(string? ip)=>false;
}
internal sealed record BridgeAction(string Mode,string? DeviceId=null,string? Value=null,string? Revision=null,int? Number=null);
internal static class BridgeControl {
    internal static Action? BeforeQuery;
    public static BridgeInfo Query(BridgeAction? a=null){
        BeforeQuery?.Invoke();
        return new("br-test",[],"ok",null,false,[1,2,3,4,5,6]);
    }
}
internal static class BridgeService { public const string RevisionChanged="changed"; }
internal sealed class BacnetMonitor:IDisposable {
    public void Forget(string id){}
    public void Suspend(string id){}
    public void Dispose(){}
    public (string CurrentIp,string SerialNumber,string State,string Detail) Read(params object?[] values)=>("","","","");
}
internal sealed partial class Engine {
    internal object TestGate=>gate;
    // Un disco esistente evita la creazione della EEPROM con qemu-io.
    internal void AddPxgDisk(SimulationProject project,Station station){
        string id=project.StationKey(station);
        File.WriteAllText(Vm.Arm64,"fixture");
        File.WriteAllText(Disk(id),"fixture");
        Save(id,new(station.Code,project.Name,station.Model,null,Vm.Fingerprint(UnofficialPack.Get(station.Model))));
    }
    internal VmLease CurrentLease(string id)=>slots[id].Lease??throw new InvalidOperationException("No lease");
    // Attendere il completamento senza chiedere uno status che potrebbe
    // mascherare interrogazioni ridondanti dei controllori durante Riprendi.
    internal void WaitForGroup(){
        lock(gate){
            var until=Environment.TickCount64+5000;
            while(projectControl.Busy){
                if(Environment.TickCount64>=until)throw new TimeoutException("Group operation");
                Monitor.Wait(gate,100);
            }
        }
    }
    bool qemuBusy=>false;
    string qemuRevision=>"qemu";
    string? QemuIssue()=>null;
    object QemuInfo()=>new {tuning=TuningInfo()};
    bool IsQemuCommand(string op)=>op=="qemuTune";
    void LoadQemu(){}
    void RefreshQemu(){}
    object ChangeQemu(Request r)=>throw new NotSupportedException();
    void ChangeRoot(Request r)=>throw new NotSupportedException();
    void TransferDisk(Request r,string file,string id,Slot slot,Station station,SimulationProject project)=>throw new NotSupportedException();
}
