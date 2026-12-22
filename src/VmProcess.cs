using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace AbtSim;

// Protocollo locale dei monitor e dello switch. Rimane distinto dal protocollo
// HTTPS e dalla verifica a parità di build tra GUI e Helper.
internal static class VmProcess
{
    const string Image="ABTSimVm.exe";
    const int Protocol=1;
    const string Invalid="Identità del processo di simulazione non confermata.";
    static readonly string Root=Path.Combine(Local.Profile,"Workers","v"+Protocol);
    static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;
    internal static bool IsVm=>Paths.Equals(Path.GetFileName(Environment.ProcessPath),Image);
    static string Copy(string digest)=>Path.Combine(Root,digest,Image);
    static long Created(Process p)=>p.StartTime.ToUniversalTime().Ticks;
    static string Ticket(Process p)=>Path.Combine(Root,$"{p.Id}-{Created(p)}.dpapi");
    sealed record Identity(int Version,string Role,string Id,int Pid,long Created,string Path,string Digest);

    // L'Helper pubblica la propria identità dopo aver ottenuto l'esclusiva.
    // Ogni figlio riceve la sua registrazione dal processo che lo ha avviato.
    // Le copie delle varie build non tengono aperta la cartella di installazione.
    static void Register(Process process,string role,string id,string digest)
    {
        // Al ritorno di Process.Start il loader del figlio può non aver ancora
        // pubblicato MainModule. Claim verificherà il percorso effettivo.
        var path=role=="helper"?process.MainModule?.FileName??throw new OperatorError(Invalid):Copy(digest);
        Local.Require((role=="helper"?Paths.Equals(Path.GetFileName(path),Channels.HelperExe):Paths.Equals(path,Copy(digest)))
            &&Local.FileHash(path)==digest&&!process.HasExited,Invalid);
        ProfileFiles.Save(Ticket(process),new Identity(Protocol,role,id,process.Id,Created(process),path,digest));
    }

    internal static IDisposable RegisterHelper()
    {
        using var self=Process.GetCurrentProcess();
        var privateAcl=new DirectorySecurity();
        privateAcl.SetAccessRuleProtection(true,false);
        privateAcl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        Directory.CreateDirectory(Local.Profile);
        var workers=new DirectoryInfo(Path.GetDirectoryName(Root)!);
        workers.Create(privateAcl);
        Local.Require((workers.Attributes&FileAttributes.ReparsePoint)==0,Invalid);
        Directory.CreateDirectory(Root);
        Local.Require((File.GetAttributes(Root)&FileAttributes.ReparsePoint)==0,Invalid);
        Register(self,"helper","",Channels.SelfHash.Value);
        return new Registration(Ticket(self));
    }

    sealed class Registration(string file):IDisposable
    {
        public void Dispose()
        {
            // Una registrazione residua non vale per un PID riutilizzato.
            try{File.Delete(file);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }

    internal static IDisposable Claim(string role,string id)
    {
        using var self=Process.GetCurrentProcess();
        var ticket=Ticket(self);
        // Il figlio può arrivare qui prima del ritorno di Process.Start.
        Local.Require(SpinWait.SpinUntil(()=>File.Exists(ticket),5000),Invalid);
        Check(self,role,id);
        return new Registration(ticket);
    }

    static void Check(Process p,string role,string? id,Session? session=null)
    {
        var peer=ProfileFiles.Load<Identity>(Ticket(p))??throw new OperatorError(Invalid);
        var path=p.MainModule?.FileName;
        Local.Require(peer.Version==Protocol&&peer.Pid==p.Id&&peer.Created==Created(p)&&peer.Role==role&&
            (id==null||peer.Id==id)&&path!=null&&Paths.Equals(path,peer.Path)&&
            (role=="helper"?Paths.Equals(Path.GetFileName(path),Channels.HelperExe):Paths.Equals(path,Copy(peer.Digest)))&&
            (session==null||session.WorkerProtocol==Protocol&&session.Worker==peer.Pid&&session.Created==peer.Created&&
                session.WorkerHash==peer.Digest)&&Local.FileHash(path)==peer.Digest&&!p.HasExited,Invalid);
    }

    internal static void CheckHelper(Process p)=>Check(p,"helper","");
    internal static void CheckMonitor(Process p,Session? session=null)=>Check(p,"agent",session?.Token,session);
    internal static void CheckSwitch(Process p,string adapter)=>Check(p,"switch",adapter);

    // Il pacchetto pubblicato è un singolo eseguibile. Ogni build ha una
    // destinazione immutabile. Il file rimane aperto in sola lettura fino
    // all'avvio, anche se la sorgente si trova su una condivisione.
    static Process Launch(string role,string id)
    {
        string digest=Channels.SelfHash.Value;
        string path=Copy(digest);
        var directory=Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Local.Require((directory.Attributes&FileAttributes.ReparsePoint)==0,Invalid);
        if(!File.Exists(path)){
            string tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{
                File.Copy(Environment.ProcessPath!,tmp);
                Local.Require(Local.FileHash(tmp)==digest,Invalid);
                // Due AS possono essere le prime ad avviare questa build.
                // Verifichiamo comunque sotto l'hash della copia pubblicata.
                try{File.Move(tmp,path);}
                catch(IOException) when(File.Exists(path)){}
            }finally{if(File.Exists(tmp))File.Delete(tmp);}
        }
        Local.Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,Invalid);
        using var image=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        Local.Require(Convert.ToHexString(SHA256.HashData(image))==digest,Invalid);
        var info=new ProcessStartInfo(path){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=directory.FullName,
            ArgumentList={"--"+role,id}};
        var child=Process.Start(info)??throw new OperatorError("Processo di simulazione non avviato.");
        try{Register(child,role,id,digest);return child;}
        catch{child.Dispose();throw;} // Senza registrazione il figlio termina prima di aprire la pipe.
    }

    internal static Process StartMonitor(Session session)
    {
        var child=Launch("agent",session.Token);
        session.Worker=child.Id;
        session.Created=Created(child);
        session.WorkerHash=Channels.SelfHash.Value;
        session.WorkerProtocol=Protocol;
        return child;
    }

    internal static Process StartSwitch(string adapter)=>Launch("switch",adapter);
}
