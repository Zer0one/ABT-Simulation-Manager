using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AbtSim;

// Verifica solo l'avvio iniziale su dischi a perdere. Non accede alle TAP,
// alle sessioni della GUI, ai loro dischi o al database del gestore.
internal static class OfflineModelCheck
{
    internal static int Run(IEnumerable<string> models){
        Local.Require(Vault.Present,"Configurare la chiave della base prima della prova.");
        int passed=0,total=0;
        var versions=new HashSet<string>();
        foreach(var model in models){
            var gen=Guid.NewGuid().ToString("N");
            var id=Local.Hash("check/"+gen);
            var layer=Firmware.Layer(id,gen);
            var watch=Stopwatch.StartNew();
            total++;
            try{
                Local.Require(versions.Add(Firmware.Fingerprint(model)),"Identità di modello duplicata.");
                Firmware.CreateLayer(id,gen,model);
                using(var guest=new Guest(layer,Firmware.Mac(id),null,model,observeBoot:true)){
                    guest.VerifyOfflineBoot(model);
                    guest.Act("pause");
                    Local.Require(guest.State()=="paused","Pausa non confermata.");
                    guest.Act("resume");
                    Local.Require(guest.State()=="running","Ripresa non confermata.");
                    guest.Act("stop");
                    Local.Require(guest.Done,"Chiusura della prova non confermata.");
                }
                Console.WriteLine($"{model} OK no-network, model, root, userspace, pause, resume, exit ({watch.Elapsed.TotalSeconds:F1}s)");
                passed++;
            }catch(Exception e){
                Console.WriteLine($"{model} ERROR {Local.Error(e)}");
            }finally{
                Firmware.DeleteLayer(id,gen);
                var dir=Path.GetDirectoryName(layer)!;
                if(Directory.Exists(dir)&&!Directory.EnumerateFileSystemEntries(dir).Any())Directory.Delete(dir);
                Console.Out.Flush();
            }
        }
        Console.WriteLine($"Passed {passed}/{total}");
        return total==passed&&passed>0?0:1;
    }
}

internal sealed partial class Guest
{
    internal void VerifyOfflineBoot(string model){
        Local.Require(State()=="prelaunch","Preavvio non confermato.");
        var network=Execute("human-monitor-command",5000,new Dictionary<string,string>{{"command-line","info network"}});
        Local.Require(string.IsNullOrWhiteSpace(network.GetString()),"Rete presente. Prova interrotta prima del boot.");
        var nodes=Execute("query-named-block-nodes").EnumerateArray().ToArray();
        foreach(var name in new[]{"parentfile","parentdisk","asfile","disk0"}){
            var ro=nodes.Single(n=>n.GetProperty("node-name").GetString()==name).GetProperty("ro").GetBoolean();
            Local.Require(ro==(name is "parentfile" or "parentdisk"),"Configurazione dei dischi inattesa.");
        }
        Act("start");
        var watch=Stopwatch.StartNew();
        bool correct=false,mounted=false,userspace=false;
        string tail="";
        while(watch.Elapsed.TotalSeconds<50){
            Thread.Sleep(750);
            var block=Execute("ringbuf-read",5000,new{device="bootserial",size=524288,format="base64"}).GetString();
            if(string.IsNullOrEmpty(block))continue;
            // Solo indicatori booleani. Nessun dump di console o parametri di avvio.
            var part=tail+Encoding.UTF8.GetString(Convert.FromBase64String(block));
            var words=part.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            correct|=words.Contains("vd_id="+model)&&words.Contains("vd_orderinfo="+model);
            mounted|=Regex.IsMatch(part,@"VFS: Mounted root|EXT[234]-fs \(vda\): mounted filesystem",RegexOptions.IgnoreCase);
            userspace|=Regex.IsMatch(part,@"systemd\[1\].*(?:Starting|Started|running in system mode|Reached)|\bStarting (?:system|udev|[A-Za-z]+ daemon|Dropbear|D-Bus)|Welcome to |[^\r\n]+ login:",RegexOptions.IgnoreCase);
            Local.Require(!part.Contains("Kernel panic",StringComparison.OrdinalIgnoreCase),"Errore del kernel.");
            if(correct&&mounted&&userspace)return;
            tail=part.Length>500?part[^500..]:part;
        }
        throw new OperatorError($"Verifica iniziale incompleta (modello={correct}, filesystem={mounted}, spazio utente={userspace}).");
    }
}
