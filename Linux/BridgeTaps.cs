using System.Diagnostics;
using System.Globalization;

namespace AbtSim;

// Solo abt-bridge può creare, collegare o eliminare porte del simulatore.
// Il registro numerico è indipendente dai profili IP e dai file delle AS.
internal sealed partial class BridgeService
{
    const string TapRegistry="/var/lib/abt-bridge/taps.json";
    const string Signal="/run/abt-bridge/sync-vm";
    readonly HashSet<string> Pool=new(StringComparer.Ordinal);
    readonly string owner=TapOwner();

    static string TapOwner()
    {
        var info=new ProcessStartInfo("/usr/bin/id","-u abt-sim"){
            UseShellExecute=false,RedirectStandardOutput=true
        };
        using var id=Process.Start(info)??throw new IOException();
        if(!id.WaitForExit(3000)){id.Kill();throw new TimeoutException();}
        string uid=id.StandardOutput.ReadToEnd().Trim();
        if(id.ExitCode!=0 || !uint.TryParse(uid,out uint n) || n==0)throw new IOException();
        return uid;
    }

    bool OwnsTap(View view,Link tap) =>
        TapPool.Number(tap.Name)>0 && !view.Protected.Contains(tap.Name) &&
        !tap.GlobalV6 && tap.Ips.Length==0 && !tap.IsBridge &&
        Sys(tap.Name,"ifalias")=="abt-sim" && Sys(tap.Name,"owner")==owner &&
        (Convert.ToInt32(Sys(tap.Name,"tun_flags"),16)&2)!=0;

    static int Index(string tap)=>int.Parse(Sys(tap,"ifindex"),CultureInfo.InvariantCulture);

    static bool Channel(int n)=>File.Exists("/run/abt-vm/"+n.ToString("D2",CultureInfo.InvariantCulture)+".sock");

    // Il gestore privilegiato controlla solo sysfs, non legge comandi o
    // contenuti dal file di segnalazione. Nessuna chiamata a systemctl qui.
    static void SyncChannels(IEnumerable<int> requested,bool deleting=false)
    {
        int[] extra=requested.Where(n=>n>TapPool.LegacySockets).ToArray();
        if(extra.Length==0 || !deleting && extra.All(Channel))return;
        using(File.Open(Signal,FileMode.Create,FileAccess.Write,FileShare.None)){}
        if(!deleting)
            Check(SpinWait.SpinUntil(()=>extra.All(Channel),TimeSpan.FromSeconds(8)),
                "Canale di controllo della TAP non disponibile. Verificare abt-vm-pool.path.");
    }

    static void Drop(string name,int index)
    {
        Check(Index(name)==index && Sys(name,"carrier")=="0","La TAP è cambiata o è occupata.");
        Ip("tuntap","del","dev",name,"mode","tap");
    }

    int Create(string name)
    {
        Check(TapPool.Number(name)>0 && !Directory.Exists("/sys/class/net/"+name),
            "Nome TAP già utilizzato. Verificare l’elenco delle interfacce.");
        Ip("tuntap","add","dev",name,"mode","tap","user",owner);
        int index=Index(name);
        try{
            Check(Sys(name,"owner")==owner && Sys(name,"ifalias").Length==0,"Identità TAP non valida.");
            Ip("link","set","dev",name,"alias","abt-sim");
            Attach(name,config.Bridge);
            Ip("link","set","dev",name,"up");
            Check(Index(name)==index && Sys(name,"master/ifindex")==Sys(config.Bridge,"ifindex"),
                "Collegamento della TAP non riuscito.");
            return index;
        }catch{
            if(Index(name)==index && Sys(name,"owner")==owner)
                Ip("tuntap","del","dev",name,"mode","tap");
            throw;
        }
    }

    void SaveTaps()=>PrivateSettings.Save(TapRegistry,Pool.Select(TapPool.Number).Order().ToArray());

    void RestoreTaps()
    {
        var view=Inspect();
        // Aggiornando dalla versione con 25 TAP si acquisiscono quelle
        // effettivamente predisposte da abt-setup, senza scollegare QEMU.
        var saved=PrivateSettings.Load<int[]>(TapRegistry);
        var numbers=saved??view.Links.Values.Where(v=>TapPool.Number(v.Name) is >=1 and <=TapPool.LegacySockets &&
            OwnsTap(view,v)).Select(v=>TapPool.Number(v.Name)).ToArray();
        Check(numbers.Length<=TapPool.Maximum && numbers.All(n=>n is >=1 and <=TapPool.Maximum) &&
            numbers.Distinct().Count()==numbers.Length,"Registro TAP non valido.");
        foreach(int n in numbers)Pool.Add(TapPool.Name(n));
        if(Problem(view,config.Bridge) is string issue)throw new OperatorError(issue);
        foreach(string name in Pool){
            if(!view.Links.ContainsKey(name))Create(name);
        }
        if(saved==null)SaveTaps();
        SyncChannels(numbers);
    }

    BridgeInfo ChangeTap(BridgeAction action,View view,string dest)
    {
        Check(failure==null && dest==config.Bridge && action.Value==null &&
            action.Number is >=1 and <=TapPool.Maximum,"Verificare il bridge e la TAP selezionata.");
        int n=action.Number!.Value;
        string name=TapPool.Name(n);
        if(action.Mode=="createTap"){
            int index=Create(name);
            bool added=Pool.Add(name);
            try{
                SyncChannels([n]);
                if(added)SaveTaps();
            }catch{
                if(added)Pool.Remove(name);
                Drop(name,index);
                throw;
            }
        }else{
            var link=view.Links.GetValueOrDefault(name);
            Check(Pool.Contains(name) && link!=null && link.Master==dest && link.Up && !link.Carrier &&
                OwnsTap(view,link),"TAP in uso, disabilitata o non gestita.");
            if(action.Mode=="syncTap")SyncChannels([n]);
            else {
                // Il servizio accetta rimozioni solo dal canale privato.
                // L’Helper ha già verificato la riserva e la revisione.
                Pool.Remove(name);
                try{
                    SaveTaps();
                    Drop(name,link!.Index);
                }catch{
                    Pool.Add(name);
                    SaveTaps();
                    throw;
                }
                // Una socket rimasta inattiva non impedisce il riuso della TAP.
                try{SyncChannels([n],true);}catch(IOException){}
            }
        }
        return Snapshot(Inspect());
    }
}
