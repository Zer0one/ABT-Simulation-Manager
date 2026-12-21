using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
namespace AbtSim;
internal static class Diagnostics
{
    public static int Run(string mode,string model=Local.LegacyModel){
        try{
            var models=Firmware.Models();
            Local.Require(models.Length>0,"Nessun modello associato alla base installata.");
            if(Vault.Migrate())Console.WriteLine("CREDENTIAL MIGRATION VERIFIED");
            if(mode=="--check-models")return OfflineModelCheck.Run(models);
            if(mode=="--initialize"){
                Local.Require(Console.IsInputRedirected,"Richiesto ingresso protetto.");
                if(Vault.Present){Console.WriteLine("EXISTING");return 2;}
                var text=Console.ReadLine()??"";
                Local.Require(text.Length is >0 and <2560,"Valore assente.");
                Vault.Set(text,true);
                Local.Require(CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(text),Vault.GetBytes()),"Verifica del salvataggio fallita.");
                Console.WriteLine("INITIALIZED");return 0;
            }
            if(mode=="--probe-image"){
                Local.Require(models.Contains(model,StringComparer.Ordinal),"Modello non disponibile.");
                Local.Require(Vault.Present,"Chiave assente per questo profilo Windows.");
                var gen=Guid.NewGuid().ToString("N");
                var id=Local.Hash("probe/"+gen);
                try{
                    Firmware.CreateLayer(id,gen,model);
                    Console.WriteLine("OVERLAY OK");
                    using(var guest=new Guest(Firmware.Layer(id,gen),Firmware.Mac(id),null,model))
                        Local.Require(guest.State()=="prelaunch","Stato iniziale inatteso.");
                    Console.WriteLine("QMP PRELAUNCH OK");
                    var session=new Session();
                    var info=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
                    info.ArgumentList.Add("--probe-agent");info.ArgumentList.Add(session.Token);
                    using var worker=Process.Start(info)??throw new OperatorError("Test non avviato.");
                    session.Worker=worker.Id;
                    try{
                        foreach(var action in new[]{"start","pause","resume","restart","pause","stop"}){
                            var result=MonitorWorker.Send(session,action=="start"?new(action,id,gen,Firmware.Fingerprint(model),Model:model):new(action));
                            Local.Require(!result.ForceStop,"La prova richiede la chiusura tramite quit senza terminazione forzata.");
                            if(result.Error!=null)throw new OperatorError(result.Error);
                            Console.WriteLine(action+" "+result.State);
                            Local.Require(result.State==(action=="pause"?"paused":action=="stop"?"stopped":"running"),"Stato inatteso.");
                            if(action=="stop"){
                                Local.Require(result.Pid==session.Pid,"Processo della prova cambiato.");
                                break;
                            }
                            if(action=="start"){session.Pid=result.Pid;session.Started=result.Started;}
                            var check=MonitorWorker.Send(session,new("status"));
                            Local.Require(check.State==result.State&&check.Pid==session.Pid&&check.Started==session.Started,"Sessione non confermata.");
                        }
                        Local.Require(worker.WaitForExit(6000)&&worker.ExitCode==0,"Uscita worker non confermata.");
                    }finally{
                        if(!worker.HasExited){worker.Kill();worker.WaitForExit(5000);}
                    }
                }finally{
                    Firmware.DeleteLayer(id,gen);
                    var path=Path.GetDirectoryName(Firmware.Layer(id,gen))!;
                    if(Directory.Exists(path)&&!Directory.EnumerateFileSystemEntries(path).Any())Directory.Delete(path);
                }
                Console.WriteLine("PROBE OK");return 0;
            }
            return 3;
        }catch(Exception e){Console.Error.WriteLine(Local.Error(e));return 1;}
    }
}
