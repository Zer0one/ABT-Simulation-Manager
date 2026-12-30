using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace AbtSim;

// Profilo temporaneo della sola prova. Il trasporto, il monitor, lo switch e
// l'identificazione dei processi sono i componenti reali del Manager.
internal sealed class OperatorError(string message):Exception(message);
internal sealed record Request(string Op);
internal sealed record Answer(bool Ok,object? Data=null,string? Error=null);
internal static class Local
{
    internal static readonly string Profile=Path.Combine(Path.GetTempPath(),"ABTSimWorkerTest-"+
        Guid.ParseExact(Environment.GetEnvironmentVariable("ABTSIM_WORKER_TEST")!,"N").ToString("N"));
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    internal static void Require(bool ok,string msg){if(!ok)throw new OperatorError(msg);}
    internal static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    internal static string FileHash(string path){using var input=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(input));}
    internal static string Error(Exception e)=>e.Message;
}
internal static class ProfileFiles
{
    internal static void Save<T>(string file,T value){
        var data=JsonSerializer.SerializeToUtf8Bytes(value,Local.Json);
        File.WriteAllBytes(file+".tmp",ProtectedData.Protect(data,null,DataProtectionScope.CurrentUser));
        File.Move(file+".tmp",file,true);
    }
    internal static T? Load<T>(string file) where T:class=>JsonSerializer.Deserialize<T>(
        ProtectedData.Unprotect(File.ReadAllBytes(file),null,DataProtectionScope.CurrentUser),Local.Json);
}
internal static class Vault {internal const bool Present=true;}
internal static class UnofficialPack
{
    internal static bool IsCustom(string model)=>model.Equals("PXG3.W100-2",StringComparison.OrdinalIgnoreCase);
    internal static string Get(string model)=>throw new NotSupportedException();
}
internal static class FinCatalog
{
    internal const int DefaultMinutes=2;
    internal static void Prepare(string model,string disk,bool enabled,int minutes)=>throw new NotSupportedException();
}
internal static class Firmware
{
    internal static string Mac(string id)=>"02:"+string.Join(":",Convert.FromHexString(id).Take(5).Select(o=>o.ToString("x2")));
    internal static void CheckSource(string model){}
    internal static string Fingerprint(string model)=>"test";
    internal static string Layer(string id,string gen,string? root)=>Environment.ProcessPath!;
}
internal sealed record TapDevice(int Number,string Guid,string Status,string Name);
internal static class TapDevices {internal static TapDevice[] Scan()=>throw new NotSupportedException();}
internal sealed record LanDevice(string Id,string Mac);
internal static class NetworkOptions {internal static LanDevice RequireOnline(string id)=>new(id,"020000000001");}
internal sealed class WindowsPcap:ISwitchWire
{
    readonly string marker=Path.Combine(Local.Profile,"switch.txt");
    internal WindowsPcap(LanDevice adapter){}
    public byte[]? Receive()=>null;
    public void Send(byte[] frame,bool toHost){}
    public void SetStations(IEnumerable<string> macs)=>File.WriteAllText(marker,Environment.ProcessId+" "+macs.Count());
    public void Dispose(){}
}

// Processo sintetico indipendente, senza disco né connessione esterna.
internal sealed class Guest:IDisposable
{
    internal static bool Real=>Environment.GetEnvironmentVariable("ABTSIM_WORKER_QEMU")=="1";
    readonly Process process;
    readonly System.Threading.Timer limit;
    internal int Pid=>process.Id;
    internal long Started=>process.StartTime.ToUniversalTime().Ticks;
    internal bool Done=>process.HasExited;
    internal bool CanForceStop=>false;
    internal Guest(string layer,string mac,string? tap,string model,int? networkPort=null,string? stationProfile=null)
    {
        var start=Real
            ?new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Siemens","Desigo","ABT","VirtualDevice","qemu","qemu-system-arm.exe"),
                "-machine virt-2.8 -cpu cortex-a15 -S -display none -qmp stdio -monitor none -nodefaults -nic none")
            :new ProcessStartInfo(Environment.ProcessPath!){ArgumentList={"guest",networkPort!.Value.ToString()}};
        start.UseShellExecute=false;start.CreateNoWindow=true;
        start.RedirectStandardInput=start.RedirectStandardOutput=true;
        process=Process.Start(start)!;
        limit=new System.Threading.Timer(_=>Terminate(),null,90000,Timeout.Infinite);
        try {
            if(Real){
                using var banner=JsonDocument.Parse(Reply());
                Local.Require(banner.RootElement.TryGetProperty("QMP",out _),"QMP non disponibile");
                Qmp("qmp_capabilities");
            }else Local.Require(Reply()=="ready","Processo di prova non pronto.");
        }catch{Dispose();throw;}
    }
    string Reply()=>process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(12)).GetAwaiter().GetResult()
        ??throw new EndOfStreamException();
    JsonElement Qmp(string op){
        process.StandardInput.WriteLine(JsonSerializer.Serialize(new{execute=op}));
        for(int i=0;i<20;i++){
            using var doc=JsonDocument.Parse(Reply());
            if(doc.RootElement.TryGetProperty("return",out var result))return result.Clone();
            Local.Require(!doc.RootElement.TryGetProperty("error",out _),"QMP ha rifiutato "+op);
        }
        throw new TimeoutException();
    }
    internal void Act(string op){
        if(Real)Qmp(op switch{
            "start" or "resume"=>"cont","pause"=>"stop","restart"=>"system_reset","stop"=>"quit",
            _=>throw new NotSupportedException()});
        else{
            process.StandardInput.WriteLine(op);
            Local.Require(Reply()=="OK","Comando di prova fallito.");
        }
        if(op=="stop")Local.Require(process.WaitForExit(3000),"Processo di prova non terminato.");
    }
    internal string State(){
        if(Done)return "stopped";
        if(Real)return Qmp("query-status").GetProperty("status").GetString()!;
        process.StandardInput.WriteLine("status");
        return Reply();
    }
    void Terminate(){try{if(!Done){process.Kill();process.WaitForExit(3000);}}catch(InvalidOperationException){}}
    public void Dispose(){
        limit.Dispose();
        if(!Done)Terminate();
        process.Dispose();
    }
    internal static int Run(int port){
        using var limit=new System.Threading.Timer(_=>Environment.Exit(1),null,90000,Timeout.Infinite);
        using var pipe=new TcpClient();
        pipe.Connect(IPAddress.Loopback,port);
        string state="paused";
        Console.WriteLine("ready");
        while(true){
            var command=Console.ReadLine();
            if(command==null)return 0;
            if(command=="status"){Console.WriteLine(state);continue;}
            state=command=="pause"?"paused":"running";
            Console.WriteLine("OK");
            if(command=="stop")return 0;
        }
    }
}
