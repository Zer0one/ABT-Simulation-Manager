using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace AbtSim;

// Inventario in lettura come abt-sim. Al servizio privilegiato arriva solo
// l'identificativo Debian trovato negli indici locali, mai un valore dell'archivio.
internal static class QemuPackages
{
    const string SocketPath="/run/abt-qemu.sock";
    static bool Valid(string s)=>s.Length<=128 &&
        Regex.IsMatch(s,@"\A(?:[0-9]+:)?[0-9][a-zA-Z0-9.+~-]*\z");
    static string? Upstream(string s)
    {
        var match=Regex.Match(s,@"^(?:[0-9]+:)?(\d+\.\d+(?:\.\d+)?)");
        return match.Success ? match.Groups[1].Value : null;
    }

    static string Query(string command,params string[] args)
    {
        try{
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));
            return QemuCatalog.Probe(command,args,timeout).GetAwaiter().GetResult();
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException or OperatorError
            or System.ComponentModel.Win32Exception or InvalidOperationException
            or OperationCanceledException or AggregateException){return "";}
    }

    internal static QemuChoice[] Read()
    {
        var result=new List<QemuChoice>();
        var native=QemuCatalog.Inspect();
        bool debian=native.Label.StartsWith("APT",StringComparison.Ordinal)
            && File.Exists("/usr/bin/apt-cache") && !File.Exists("/usr/bin/pveversion");
        bool enabled=debian && File.Exists(SocketPath);
        var status=debian?Query("/usr/bin/dpkg-query","-W","-f=${db:Status-Status} ${Version}","qemu-system-arm:amd64").Trim():"";
        var installed=status.StartsWith("installed ",StringComparison.Ordinal) && Valid(status[10..])?status[10..]:null;
        bool present=installed!=null || File.Exists("/usr/bin/qemu-system-arm");
        if(present){
            result.Add(new(installed??native.Id,installed==null?native.Label:"APT · "+installed,
                native.Version??Upstream(installed??""),native.Available,native.Reason,
                true,false,installed!=null && enabled));
        }
        if(!debian)return result.ToArray();

        var index=Query("/usr/bin/apt-cache","madison","qemu-system-arm:amd64","qemu-utils:amd64","qemu-system-common:amd64");
        var arm=new HashSet<string>();
        var utils=new HashSet<string>();
        var common=new HashSet<string>();
        foreach(string row in index.Split('\n')){
            var fields=row.Split('|',StringSplitOptions.TrimEntries);
            if(fields.Length!=3 || !Valid(fields[1]) || !fields[2].EndsWith(" Packages",StringComparison.Ordinal))continue;
            if(fields[0] is "qemu-system-arm" or "qemu-system-arm:amd64")arm.Add(fields[1]);
            if(fields[0] is "qemu-utils" or "qemu-utils:amd64")utils.Add(fields[1]);
            if(fields[0] is "qemu-system-common" or "qemu-system-common:amd64")common.Add(fields[1]);
        }
        foreach(string id in arm){
            if(id==installed)continue;
            string? version=Upstream(id);
            // QEMU upstream ha rimosso la macchina ARM virt-2.8 nella 10.1.
            // Per una build già installata vale il controllo diretto di -machine help.
            string? issue=!Version.TryParse(version,out var v)?"Versione non riconosciuta.":
                v>=new Version(10,1) || v<new Version(2,8)?"Macchina virt-2.8 non disponibile.":
                !utils.Contains(id)?"qemu-utils corrispondente non disponibile.":
                !common.Contains(id)?"qemu-system-common corrispondente non disponibile.":
                !enabled?"Servizio APT non disponibile.":
                present?"Rimuovere prima QEMU ARM.":null;
            result.Add(new(id,"APT · "+id,version,false,issue,false,issue==null,false));
        }
        return result.OrderByDescending(c=>c.Installed).ThenByDescending(c=>c.Installable).ToArray();
    }

    internal static void Change(bool install,string id)
    {
        Local.Require(Valid(id),"Versione APT non valida.");
        try{
            using var socket=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(SocketPath));
            using var stream=new NetworkStream(socket){ReadTimeout=435000,WriteTimeout=5000};
            stream.Write(Encoding.ASCII.GetBytes((install?"install ":"remove ")+id+"\n"));
            using var reader=new StreamReader(stream,Encoding.UTF8);
            string? response=reader.ReadLine();
            if(response!="OK")throw new OperatorError(response?.StartsWith("ERROR ",StringComparison.Ordinal)==true?
                response[6..]:"Operazione APT non confermata. Controllare l’elenco QEMU.");
        }catch(Exception e) when(e is SocketException or IOException or UnauthorizedAccessException){
            throw new OperatorError("Servizio APT non raggiungibile. Verificare abt-qemu.socket e lo stato di QEMU.");
        }
    }
}
