// Pubblicare due build con -p:Version=1.0.0 e -p:Version=1.0.1 in due cartelle
// separate. Lanciare il primo ABTSimHelper.exe con il percorso del secondo.
// Aggiungere --qemu per provare il processo ARM senza dischi, rete né kernel.
using System.Diagnostics;
using System.Text.Json;
namespace AbtSim;

internal static class Prova
{
    static string Registry=>Path.Combine(Local.Profile,"session.json");
    static string Marker=>Path.Combine(Local.Profile,"switch.txt");
    static void Check(bool ok,string msg)=>Local.Require(ok,msg);
    static Session Start(string id,string device)
    {
        var s=new Session{Npcap=!Guest.Real,DeviceId=Guest.Real?"":device};
        using var worker=VmProcess.StartMonitor(s);
        var result=MonitorWorker.Send(s,new("start",Local.Hash(Guest.Real?"probe/"+id:id),id,"test",
            DeviceId:Guest.Real?null:device,Model:"test",Npcap:!Guest.Real));
        Check(result.State=="running"&&result.Error==null,result.Error??"Avvio fallito");
        s.Pid=result.Pid;s.Started=result.Started;
        return s;
    }
    static void Verify(Session s,string op="status",string state="running")
    {
        var result=MonitorWorker.Send(s,new(op));
        Check(result.State==state&&result.Pid==s.Pid&&result.Error==null&&
            (state=="stopped"||result.Started==s.Started&&result.LinkIssue==null),
            $"Comando {op} non confermato. {result}");
    }
    static void Reject(Session s)
    {
        try{MonitorWorker.Send(s,new("status"));}
        catch(OperatorError){return;}
        throw new InvalidOperationException("Identità alterata accettata.");
    }
    static void WaitExit(Session s)
    {
        using var process=Process.GetProcessById(s.Worker);
        Verify(s,"stop","stopped");
        Check(process.WaitForExit(6000),"Monitor non terminato.");
    }
    static void Exercise(bool first)
    {
        using var registration=VmProcess.RegisterHelper();
        if(first){
            var device=Guid.NewGuid().ToString("D");
            var s=Start("A",device);
            Verify(s);
            File.WriteAllBytes(Registry,JsonSerializer.SerializeToUtf8Bytes(s,Local.Json));
            Console.WriteLine($"OK avvio {(Guest.Real?"QEMU ARM offline":"processo fittizio e switch")}, PID {s.Pid}");
            return;
        }
        var old=JsonSerializer.Deserialize<Session>(File.ReadAllBytes(Registry),Local.Json)!;
        Check(old.WorkerHash!=Channels.SelfHash.Value,"Le build devono essere differenti.");
        Verify(old);
        var hash=old.WorkerHash;
        old.WorkerHash=Channels.SelfHash.Value;Reject(old);old.WorkerHash=hash;
        old.Created++;Reject(old);old.Created--;
        old.WorkerProtocol++;Reject(old);old.WorkerProtocol--;
        Verify(old,"pause","paused");
        Verify(old,"resume");
        Verify(old,"restart");
        Console.WriteLine($"OK ricollegamento PID {old.Pid}, rifiuto hash, ora e protocollo errati, pausa, ripresa e riavvio");
        if(Guest.Real){
            using var qemu=Process.GetProcessById(old.Pid);
            Check(qemu.ProcessName=="qemu-system-arm"&&qemu.StartTime.ToUniversalTime().Ticks==old.Started,"QEMU cambiato");
            WaitExit(old);
            Check(qemu.WaitForExit(5000),"QEMU non terminato.");
            Console.WriteLine("OK QMP quit e uscita di QEMU ARM");
            return;
        }
        var switchId=int.Parse(File.ReadAllText(Marker).Split(' ')[0]);
        using var host=Process.GetProcessById(switchId);
        var next=Start("B",old.DeviceId);
        try {
            Check(!host.HasExited&&File.ReadAllText(Marker)==switchId+" 2","Switch diverso o seconda AS non collegata.");
            Verify(old);Verify(next);
            WaitExit(old);
            Verify(next);
        }finally{WaitExit(next);}
        Check(host.WaitForExit(7000),"Switch ancora attivo.");
        Console.WriteLine("OK due build sullo stesso switch, arresti separati e uscita dello switch");
    }
    static void Run(string source,string phase)
    {
        string install=Path.Combine(Local.Profile,"install");
        Directory.CreateDirectory(install);
        string dest=Path.Combine(install,Channels.HelperExe);
        File.Copy(source,dest,true);
        using var helper=Process.Start(new ProcessStartInfo(dest,phase){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=install})!;
        Check(helper.WaitForExit(50000),"Helper di prova senza risposta.");
        Console.Write(File.ReadAllText(Path.Combine(Local.Profile,phase+".log")));
        Check(helper.ExitCode==0,"Errore nella fase "+phase);
    }
    static int Main(string[] args)
    {
        try{
            if(args is [_] or [_, "--qemu"]&&File.Exists(args[0])){
                Environment.SetEnvironmentVariable("ABTSIM_WORKER_TEST",Guid.NewGuid().ToString("N"));
                Environment.SetEnvironmentVariable("ABTSIM_WORKER_QEMU",args.Length==2?"1":"0");
            }
            if(VmProcess.IsVm){
                if(args is ["guest",var port])return Guest.Run(int.Parse(port));
                using var claim=VmProcess.Claim(args[0][2..],args[1]);
                if(args[0]=="--switch")return SwitchHost.Run(args[1]);
                using var worker=new MonitorWorker(isolated:Guest.Real);
                return worker.Run(args[1]);
            }
            if(args is ["first" or "second"]){
                using var output=new StreamWriter(Path.Combine(Local.Profile,args[0]+".log")){AutoFlush=true};
                Console.SetOut(output);
                try{
                    Exercise(args[0]=="first");
                    return 0;
                }catch(Exception e){Console.WriteLine(e);return 1;}
            }
            if(args is not ([_] or [_,"--qemu"])||!File.Exists(args[0]))return 2;
            Check(!Directory.Exists(Local.Profile),"Profilo di prova già presente.");
            Run(Environment.ProcessPath!,"first");
            Run(Path.GetFullPath(args[0]),"second");
            Check(!Directory.EnumerateFiles(Local.Profile,"*.dpapi",SearchOption.AllDirectories).Any(),"Registrazioni residue.");
            Directory.Delete(Local.Profile,true);
            Console.WriteLine("OK sostituzione Helper con VM attiva e pulizia del profilo sintetico");
            return 0;
        }catch(Exception e){
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
