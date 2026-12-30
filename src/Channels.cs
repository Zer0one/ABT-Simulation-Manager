using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AbtSim;

internal static class Channels
{
    internal const string HelperExe="ABTSimHelper.exe", GuiExe="ABTSimGui.exe";
    internal const string HelperMutex=@"Global\ABTSimulationManager.Helper.1";
    internal static readonly string Main="ABTSim.API.1."+Local.Hash(WindowsIdentity.GetCurrent().User!.Value)[..20];
    internal static string Agent(string token)=>"ABTSim.VM.1."+token;
    [DllImport("kernel32.dll")]static extern bool GetNamedPipeClientProcessId(SafePipeHandle p,out uint id);
    [DllImport("kernel32.dll")]static extern bool GetNamedPipeServerProcessId(SafePipeHandle p,out uint id);
    internal static readonly Lazy<string> SelfHash=new(()=>Local.FileHash(Environment.ProcessPath!));

    static bool HelperActive(){
        if(!Mutex.TryOpenExisting(HelperMutex,out var existing))return false;
        existing.Dispose();
        return true;
    }

    // Solo l'istanza della SysTray detiene questo mutex.
    internal static string? StartHelperIfNeeded(){
        try{
            using var starting=new Mutex(false,HelperMutex+".Starting",out bool first);
            if(!first || HelperActive())return null;
            var path=Path.Combine(AppContext.BaseDirectory,HelperExe);
            if(!File.Exists(path))return "ABTSimHelper.exe manca nella cartella della GUI.";
            using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file))!=SelfHash.Value)
                return "ABTSimHelper.exe e ABTSimGui.exe devono essere della stessa versione.";
            using var child=Process.Start(new ProcessStartInfo(path,"--from-gui"){
                UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=AppContext.BaseDirectory
            })??throw new InvalidOperationException();
            // Limita la sovrapposizione di due lanci. L'Helper mantiene la propria
            // esclusione anche dopo questa breve attesa e vive oltre la GUI.
            for(int i=0;i<50 && !HelperActive();i++){
                if(child.WaitForExit(50))return child.ExitCode==0?null:"Avvio dell’Helper non riuscito.";
            }
            return null;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception or InvalidOperationException or WaitHandleCannotBeOpenedException){
            return "Avvio automatico dell’Helper non riuscito. Verifica gli eseguibili e le autorizzazioni.";
        }
    }

    // Il PID del peer è quello fornito da Windows sulla pipe già connessa.
    internal static Process Peer(PipeStream pipe,bool server,int? expected=null){
        uint pid;
        var ok=server?GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid):GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid);
        Local.Require(ok&&(expected==null||pid==expected),"Identità del processo non confermata.");
        return Process.GetProcessById((int)pid);
    }
    internal static void Check(PipeStream pipe,bool server,string name,int? expected=null){
        using var other=Peer(pipe,server,expected);
        var path=other.MainModule?.FileName;
        Local.Require(path!=null&&string.Equals(Path.GetFileName(path),name,StringComparison.OrdinalIgnoreCase)
            &&Local.FileHash(path)==SelfHash.Value
            && !other.HasExited,"Componenti diversi. Riavviare Helper e WebApp dalla stessa versione.");
    }
    public static NamedPipeServerStream Server(string name)=>new(name,PipeDirection.InOut,NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,65536,65536);
    internal static async Task<T> Read<T>(PipeStream pipe,CancellationToken cancel){
        byte[] n=new byte[4];await pipe.ReadExactlyAsync(n,cancel);
        int size=BinaryPrimitives.ReadInt32LittleEndian(n);
        Local.Require(size>0&&size<=4*1024*1024,"Richiesta troppo grande.");
        byte[] packet=new byte[size];await pipe.ReadExactlyAsync(packet,cancel);
        return JsonSerializer.Deserialize<T>(packet,Local.Json)??throw new InvalidDataException();
    }
    internal static async Task Send(PipeStream pipe,object message,CancellationToken cancel){
        var bytes=JsonSerializer.SerializeToUtf8Bytes(message,Local.Json);
        byte[] n=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(n,bytes.Length);
        await pipe.WriteAsync(n,cancel);await pipe.WriteAsync(bytes,cancel);await pipe.FlushAsync(cancel);
    }
    public static async Task<T> Call<T>(string pipeName,object request,int timeout,int? owner=null,int connectMs=1400,string peer=HelperExe,Session? monitor=null){
        using var stream=new NamedPipeClientStream(".",pipeName,PipeDirection.InOut,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,TokenImpersonationLevel.Identification);
        using var cap=new CancellationTokenSource(timeout);
        await stream.ConnectAsync(connectMs,cap.Token);
        if(monitor!=null){
            using var worker=Peer(stream,false,owner);
            VmProcess.CheckMonitor(worker,monitor);
        }else Check(stream,false,peer,owner);
        await Send(stream,request,cap.Token);
        return await Read<T>(stream,cap.Token);
    }
    public static async Task Serve<T>(NamedPipeServerStream stream,string peer,Func<T,object> reply){
        using(stream)using(var io=new CancellationTokenSource(240000)){
            try{
                if(typeof(T)==typeof(MonitorRequest)&&VmProcess.IsVm){
                    using var helper=Peer(stream,true);
                    VmProcess.CheckHelper(helper);
                }else Check(stream,true,peer);
                var request=await Read<T>(stream,io.Token);
                if (request is Request { Op: "export" or "import" or "exportRuntime" or "deployRuntime" or "exportUnofficial" or "deployUnofficial" or "helperFolder" })
                    io.CancelAfter(TimeSpan.FromMinutes(15));
                else if (request is Request { Op: "start" })
                    io.CancelAfter(TimeSpan.FromSeconds(StartupTimeouts.HelperSeconds));
                await Send(stream,reply(request),io.Token);
                // The Windows client must receive the complete last response before disconnect.
                stream.WaitForPipeDrain();
            }catch(Exception){/* Client ended the request. Never reflect raw input. */}
        }
    }
}

internal record MonitorRequest(string Op,string? Id=null,string? Generation=null,string? FirmwareId=null,int? Tap=null,string? DeviceId=null,string? Model=null,bool Npcap=false,string? DiskRoot=null,string? Profile=null,bool FinCache=false,
    int FinCacheMinutes=FinCatalog.DefaultMinutes);
internal record MonitorResult(string State,int Pid,long Started,string? Error=null,bool ForceStop=false,string? LinkIssue=null,
    string? CurrentIp=null,string? PrimaryHint=null);
internal sealed class MonitorWorker(bool isolated=false):IDisposable
{
    Guest? guest;
    SwitchConnection? network;
    public void Dispose(){try{guest?.Dispose();}finally{network?.Dispose();}}
    internal static MonitorResult Send(Session session,MonitorRequest req){
        var limit=req.Op switch{"start"=>StartupTimeouts.WorkerMs,"stop" or "forceStop"=>12000,"status"=>6500,_=>18000};
        return Channels.Call<MonitorResult>(Channels.Agent(session.Token),req,limit,session.Worker,
            req.Op=="start"?15000:1200,monitor:session.WorkerHash==null&&session.WorkerProtocol==0?null:session)
            .GetAwaiter().GetResult();
    }
    MonitorResult Handle(MonitorRequest req){
        bool creating=req.Op=="start"&&guest==null;
        try{
            if(req.Op=="start"){
                Local.Require(guest==null && req.Id!=null && req.Generation!=null,"Sessione già avviata o non valida.");
                string model=req.Model??throw new OperatorError("Modello mancante.");
                Firmware.CheckSource(model);
                Local.Require(req.FirmwareId==Firmware.Fingerprint(model) && (UnofficialPack.IsCustom(model)||Vault.Present),"Verificare modello, base e chiave.");
                string? tapName=null;
                if(isolated){
                    Local.Require(!req.Npcap&&req.Tap==null && req.DeviceId==null && req.Id==Local.Hash("probe/"+req.Generation),"Prova non valida.");
                }else if(req.Npcap){
                    Local.Require(req.Tap==null&&req.DeviceId!=null,"Selezionare l’interfaccia Npcap.");
                    network=SwitchConnection.Open(NetworkOptions.RequireOnline(req.DeviceId!),req.Id!);
                }else{
                    var adapter=TapDevices.Scan().SingleOrDefault(d=>d.Number==req.Tap&&d.Guid==req.DeviceId&&d.Status=="free");
                    Local.Require(adapter!=null,"TAP non più disponibile.");
                    tapName=adapter!.Name;
                }
                var layer=Firmware.Layer(req.Id!,req.Generation!,req.DiskRoot);
                Local.Require(File.Exists(layer),"Disco della AS non disponibile.");
                if(!isolated&&UnofficialPack.IsCustom(model))
                    FinCatalog.Prepare(UnofficialPack.Get(model),layer,req.FinCache,req.FinCacheMinutes);
                guest=new Guest(layer,Firmware.Mac(req.Id!),tapName,model,networkPort:network?.Port,stationProfile:req.Profile);
                network?.Attach(guest.Pid);
            }
            Local.Require(guest!=null,"VM non avviata.");
            if(req.Op=="restart")network?.ClearAddress();
            if(req.Op!="status")guest!.Act(req.Op);
            var state=guest!.State();
            if(creating)Local.Require(state=="running","Avvio non confermato da QEMU.");
            return new(state,guest.Pid,guest.Done?0:guest.Started,ForceStop:guest.CanForceStop,LinkIssue:network?.Issue,
                CurrentIp:state=="running" ? network?.CurrentIp : null,
                PrimaryHint:state=="running" ? network?.PrimaryHint : null);
        }catch(Exception) when(req.Op=="status" && guest is {Done:false}){
            // Il worker conosce ancora il proprio processo anche se QMP non risponde.
            return new("fault",guest.Pid,guest.Started,ForceStop:guest.CanForceStop,LinkIssue:network?.Issue);
        }catch(Exception e){
            if(creating){guest?.Dispose();guest=null;}
            return new(guest==null||guest.Done?"stopped":"unknown",0,0,Local.Error(e),guest?.CanForceStop==true);
        }
    }
    internal int Run(string token){
        if(!Guid.TryParseExact(token,"N",out _))return 1;
        while(guest==null||!guest.Done){
            using var s=Channels.Server(Channels.Agent(token));
            try{
                using var expiry=new CancellationTokenSource(guest==null?18000:1500);
                s.WaitForConnectionAsync(expiry.Token).GetAwaiter().GetResult();
            }catch(OperationCanceledException){if(guest==null)return 1;continue;}
            Channels.Serve<MonitorRequest>(s,Channels.HelperExe,Handle).GetAwaiter().GetResult();
            if(guest==null)return 1;
        }
        return 0;
    }
}
