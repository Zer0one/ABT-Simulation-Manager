using System.Text.Json;
using AbtSim;

// dotnet run --project Prove/ConcorrenzaAS
using var manager=new Manager(testing:true,archives:new());
var project=new SimulationProject(new string('A',64),"QA","6.1",[
    new("Dev_A","AS900001","PXC7.E400L",900001,"192.0.2.1"),
    new("Dev_B","AS900002","PXC7.E400L",900002,"192.0.2.2")
]);
var status=new Request("status",project.Id,Snapshot:project);
static void Check(bool ok,string reason){if(!ok)throw new InvalidOperationException(reason);}
static JsonElement Success(Answer answer){
    Check(answer.Ok,answer.Error??"Command failed");
    return JsonSerializer.SerializeToElement(answer.Data,new JsonSerializerOptions(JsonSerializerDefaults.Web));
}
JsonElement Rows()=>Success(manager.Accept(status)).GetProperty("stations");
Request Cmd(JsonElement rows,int i,string op)=>new(op,project.Id,project.Stations[i].Id,
    Revision:rows[i].GetProperty("revision").GetString(),Snapshot:project);
static string? Text(JsonElement row,string field)=>row.GetProperty(field).GetString();
static int Tap(JsonElement row)=>row.GetProperty("tap").GetInt32();
static int? Pid(JsonElement row)=>row.GetProperty("pid").Deserialize<int?>();

var candidate=new Station("Dev_GW","WS900001","PXG3.W100-2",990001,"192.0.2.3");
var catalog=project with {Stations=[..project.Stations,candidate]};
JsonElement Catalog()=>Success(manager.Accept(status with{Snapshot=catalog})).GetProperty("stations");
var importPack=new Request("deployUnofficial",Value:"test.abtruntime");
Check(Catalog().GetArrayLength()==2,"Device visible before import");
Check(!manager.AcceptRemote(importPack).Ok,"Remote pack installation allowed");
Success(manager.Accept(importPack));
var extra=Catalog()[2];
Check(Text(extra,"id")==candidate.Id&&!extra.GetProperty("canStart").GetBoolean(),"Missing ARM64 guard");
Check(!extra.GetProperty("canExport").GetBoolean()&&!extra.GetProperty("canImport").GetBoolean(),"Wrong archive format");
Check(Rows().GetArrayLength()==2,"Unrelated project changed");
var removePxg=new Request("removeUnofficial",Mode:"PXG3");
var removePxc=removePxg with{Mode="PXC"};
var importPxc=importPack with{Value="pxc.abtruntime"};
var selectPxc=new Request("setPxcProfile",Mode:"pxc");
var selectOfficial=selectPxc with{Mode="siemens"};
Request Choose(int i,string mode)=>Cmd(Rows(),i,"setStationProfile") with{Mode=mode};
static bool ProfileEditable(JsonElement row)=>row.GetProperty("canChangeProfile").GetBoolean();
Check(!ProfileEditable(extra)&&Text(extra,"profile")=="pxg3","Editable or missing PXG3 profile");
Check(!manager.Accept(new("setStationProfile",catalog.Id,candidate.Id,Revision:Text(extra,"revision"),Mode:"pxc",Snapshot:catalog)).Ok,
    "PXG3 accepted PXC override");
Check(!ProfileEditable(Rows()[0])&&Text(Rows()[0],"profile")=="siemens"&&!manager.Accept(Choose(0,"pxc")).Ok,
    "Station profile selectable without PXC pack");
var exportPack=new Request("exportUnofficial",Mode:"PXG3",Value:"test.abtruntime");
Success(manager.Accept(exportPack));
Check(!manager.AcceptRemote(removePxg).Ok&&!manager.AcceptRemote(exportPack).Ok,"Remote pack transfer allowed");
Check(!manager.Accept(new("removeUnofficial")).Ok&&!manager.Accept(removePxg with{Mode="arbitrary"}).Ok,"Missing family removed a pack");
Check(!manager.Accept(selectPxc).Ok,"PXC selected without pack");
var stale=Cmd(Rows(),0,"start");
Success(manager.Accept(importPxc));
Success(manager.Accept(importPxc));
Success(manager.Accept(exportPack with{Mode="PXC"}));
Check(!manager.AcceptRemote(selectPxc).Ok&&!manager.Accept(selectPxc with{Mode="wrong"}).Ok,"Invalid or remote profile command");
Success(manager.Accept(selectPxc));
var both=Success(manager.Accept(status));
Check(both.GetProperty("unofficialPacks").GetArrayLength()==2&&Text(both,"pxcProfile")=="pxc","Two packs and selected profile missing");
Check(!manager.Accept(stale).Ok,"Stale start survived profile change");
Success(manager.Accept(removePxg));
Check(Catalog().GetArrayLength()==2,"Removed device still visible");
Check(Text(Success(manager.Accept(status)),"pxcProfile")=="pxc","PXG3 removal changed PXC profile");
Console.WriteLine("OK - Windows custom device visibility, ARM64, local pack operations and archive guards.");

void During(Request command,string step,Action inspect,bool fail=false){
    using var entered=new ManualResetEventSlim();
    using var resume=new ManualResetEventSlim();
    int hits=0;
    Fixture.Step=s=>{
        if(s!=step||Interlocked.Increment(ref hits)!=1)return;
        entered.Set();
        if(!resume.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException(step);
        if(fail)throw new IOException("synthetic failure");
    };
    var task=Task.Run(()=>manager.Accept(command));
    try{
        Check(entered.Wait(TimeSpan.FromSeconds(5)),"Did not enter "+step);
        inspect();
        Check(!task.IsCompleted,"Operation ended before other request");
    }finally{
        resume.Set();
        var result=task.GetAwaiter().GetResult();
        Fixture.Step=_=>{};
        if(fail)Check(!result.Ok&&result.Error!.Contains("synthetic failure"),"Expected failure");
        else Success(result);
    }
}

Task<Answer> Contended(Request command){
    using var requested=new ManualResetEventSlim();
    lock(manager.TestGate){
        var task=Task.Factory.StartNew(()=>{requested.Set();return manager.AcceptRemote(command);},
            TaskCreationOptions.LongRunning);
        Check(requested.Wait(2000),"Missing "+command.Op);
        var blocked=Task.Factory.StartNew(()=>manager.Accept(status),TaskCreationOptions.LongRunning).Result;
        Check(blocked.Status==409 && JsonSerializer.SerializeToElement(blocked.Data).GetProperty("helperBusy").GetBoolean(),
            "Unmarked status contention");
        // Per Riavvia superare anche il limite precedente di tre secondi.
        Check(!task.Wait(command.Op=="start"?100:2800),command.Op+" rejected during inventory contention");
        return task;
    }
}

During(importPxc,"pack-PXC",()=>{
    Check(!manager.Accept(Cmd(Rows(),0,"start")).Ok,"PXC started during import");
    Check(!manager.Accept(new("helperFolder")).Ok&&manager.Running()==null,"Unsafe storage move or shutdown");
    Check(Success(manager.Accept(status)).GetProperty("unofficialTransfer").GetBoolean(),"Missing transfer indicator");
});
var initial=Success(manager.AcceptRemote(status)).GetProperty("stations");
Check(Pid(initial[0])==null,"Stopped VM exposes a PID");
var first=Cmd(initial,0,"start");
var second=Cmd(initial,1,"start");
During(first,"disk",()=>{
    Check(!manager.Accept(importPxc).Ok&&!manager.Accept(removePxc).Ok&&!manager.Accept(selectOfficial).Ok,"PXC change during start");
    Success(manager.Accept(importPack));
    Success(manager.Accept(removePxg));
    var snapshot=Success(manager.Accept(status));
    var rows=snapshot.GetProperty("stations");
    Check(Text(rows[0],"operation")=="start"&&!rows[0].GetProperty("canStart").GetBoolean(),"Missing busy AS");
    Check(Pid(rows[0])==null,"PID exposed before QEMU started");
    Check(Tap(rows[0])==1&&rows[1].GetProperty("canStart").GetBoolean(),"Incorrect reservation");
    var alias=Text(snapshot.GetProperty("remoteProject"),"id");
    Check(manager.Accept(first with{ProjectId=alias,Snapshot=null}).Status==409,"Alias bypassed lock");
    Check(manager.AcceptRemote(first).Status==409,"Duplicate start");
    Check(manager.Accept(new("helperFolder")).Status==409&&manager.Running()==null,"Unsafe settings or shutdown");
    Check(!manager.Accept(second with{Op="pin",Number=1}).Ok,"Pending TAP could be pinned");
    Success(Contended(second).GetAwaiter().GetResult());
    rows=Rows();
    Check(Tap(rows[1])==2&&Text(rows[1],"state")=="running","Concurrent start failed");
});
Check(Tap(Rows()[0])==1&&Tap(Rows()[1])==2,"Lost reservation");
Success(await Contended(Cmd(Rows(),1,"restart")));
Check(Text(Rows()[1],"state")=="running","Restart after inventory contention failed");
During(importPack,"pack-PXG3",()=>{
    Success(manager.Accept(Cmd(Rows(),0,"pause")));
    Success(manager.Accept(Cmd(Rows(),0,"resume")));
});
Success(manager.Accept(removePxg));
Success(manager.Accept(exportPack with{Mode="PXC"}));
Check(!manager.Accept(importPxc).Ok&&!manager.Accept(removePxc).Ok&&!manager.Accept(selectOfficial).Ok,"PXC change while running");
var remoteRows=Success(manager.AcceptRemote(status)).GetProperty("stations");
Check(Pid(remoteRows[0])==100001&&Pid(remoteRows[1])==100002,"Wrong remote QEMU PIDs");
using(var reopened=new Manager(testing:true)){
    var rows=Success(reopened.Accept(status)).GetProperty("stations");
    Check(Tap(rows[0])==1&&Tap(rows[1])==2,"Lost persisted session");
    Check(Pid(rows[0])==100001&&Pid(rows[1])==100002,"Wrong local QEMU PIDs after Helper restart");
}
Fixture.States[900002]="unknown";
Check(Pid(Rows()[1])==null,"Unconfirmed PID exposed");
Fixture.States[900002]="running";

void CheckOther(string op){
    var polls=Fixture.Polls.GetValueOrDefault(900001);
    var rows=Rows();
    Check(Text(rows[0],"operation")==op&&Text(rows[1],"operation")==null,"Busy state leaked");
    Check(manager.AcceptRemote(Cmd(rows,0,"stop")).Status==409,"Concurrent command on same AS");
    var next=Text(rows[1],"state")=="running"?"pause":"resume";
    Success(manager.AcceptRemote(Cmd(rows,1,next)));
    var other=Rows()[1];
    Check(Text(other,"state")== (next=="pause"?"paused":"running"),"Other AS did not progress");
    Check(Pid(other)==100002,"Pause or resume changed the QEMU PID");
    Check(Fixture.Polls.GetValueOrDefault(900001)==polls,"Polled a busy monitor");
}
foreach(var op in new[]{"pause","resume","restart","stop","start","stop"})
    During(Cmd(Rows(),0,op),op+"-900001",()=>CheckOther(op));
Check(Pid(Rows()[0])==null,"QEMU PID retained after stop");
foreach(var (op,step) in new[]{("export","dialog"),("export","export"),("import","import"),("reset","delete")})
    During(Cmd(Rows(),0,op),step,()=>CheckOther(op));
During(Cmd(Rows(),0,"start"),"disk",()=>CheckOther("start"),fail:true);
Check(Rows()[0].GetProperty("canStart").GetBoolean(),"Reservation leaked after failure");
During(new("createTap"),"create3",()=>{
    Success(manager.Accept(Cmd(Rows(),0,"start")));
    Check(Tap(Rows()[0])==1,"Free TAP not reused during PnP operation");
});
Success(manager.Accept(Cmd(Rows(),0,"stop")));
Success(manager.Accept(Cmd(Rows(),1,"stop")));

// Controllare le prenotazioni anche senza il progetto in primo piano. Una PXC
// Siemens tiene occupato il selettore, ma non il pack che non sta usando.
void CheckPxcUse(bool selected,string phase){
    var before=Rows()[0];
    bool pending=phase=="start";
    Check((pending?Text(before,"operation"):Text(before,"state"))==phase,"Unexpected PXC phase "+phase);
    if(!selected){
        // Il primo import parte con il pack assente, anche durante l'avvio.
        Success(manager.Accept(importPxc));
        Success(manager.Accept(importPxc));
    }
    var info=Success(manager.Accept(new("status")));
    var pack=info.GetProperty("unofficialPacks").EnumerateArray().Single(row=>Text(row,"family")=="PXC");
    Check(info.GetProperty("pxcBusy").GetBoolean(),"PXC selector unlocked during "+phase);
    Check(pack.GetProperty("busy").GetBoolean()==selected,"Wrong PXC pack reservation during "+phase);
    Check(!manager.Accept(selected?selectOfficial:selectPxc).Ok,"Switched PXC profile during "+phase);
    Success(manager.Accept(exportPack with{Mode="PXC"}));
    if(selected){
        Check(!manager.Accept(importPxc).Ok&&!manager.Accept(removePxc).Ok,"Changed selected PXC pack during "+phase);
    }else{
        Success(manager.Accept(removePxc));
    }
    var after=Success(manager.Accept(status));
    var row=after.GetProperty("stations")[0];
    Check(Text(after,"pxcProfile")== (selected?"pxc":"siemens"),"Unexpected profile change during "+phase);
    Check(after.GetProperty("pxcBusy").GetBoolean()&&
        after.GetProperty("unofficialPacks").EnumerateArray().Any(p=>Text(p,"family")=="PXC")==selected,
        "PXC inventory diverged during "+phase);
    Check(Pid(before)==Pid(row)&&Text(before,"state")==Text(row,"state")&&Text(before,"operation")==Text(row,"operation"),
        "Pack operation disturbed a PXC during "+phase);
}
foreach(var selected in new[]{true,false}){
    if(!selected){
        Success(manager.Accept(selectOfficial));
        Success(manager.Accept(removePxc));
    }
    During(Cmd(Rows(),0,"start"),"source",()=>CheckPxcUse(selected,"start"));
    CheckPxcUse(selected,"running");
    Success(manager.Accept(Cmd(Rows(),0,"pause")));
    CheckPxcUse(selected,"paused");
    Success(manager.Accept(Cmd(Rows(),0,"stop")));
}
Success(manager.Accept(importPxc));
Success(manager.Accept(selectPxc));
Console.WriteLine("OK - Windows Siemens and pack PXC profiles, independent busy flags, pending/running/paused pack operations.");

Check(ProfileEditable(Rows()[0])&&Text(Rows()[0],"profileMode")=="default","PXC override unavailable");
Check(!manager.Accept(Choose(0,"unsupported")).Ok,"Unknown profile accepted");
var oldStation=Cmd(Rows(),0,"start");
Success(manager.AcceptRemote(Choose(0,"siemens")));
Check(!manager.Accept(oldStation).Ok,"Stale start survived station override");
Check(Text(Rows()[0],"profile")=="siemens"&&Text(Rows()[1],"profile")=="pxc","Override leaked to another station");
var otherProject=project with{Id=new string('B',64)};
var otherRows=Success(manager.Accept(status with{ProjectId=otherProject.Id,Snapshot=otherProject})).GetProperty("stations");
Check(Text(otherRows[0],"profileMode")=="default"&&Text(otherRows[0],"profile")=="pxc","Override leaked to another project");
During(importPxc,"pack-PXC",()=>{
    Success(manager.Accept(Cmd(Rows(),0,"start")));
    Check(!manager.Accept(Cmd(Rows(),1,"start")).Ok,"Default PXC started during pack update");
});
Check(Fixture.Profiles[900001]=="siemens"&&!ProfileEditable(Rows()[0]),"Worker ignored explicit Siemens");
Check(!manager.Accept(selectOfficial).Ok&&!manager.Accept(Choose(0,"pxc")).Ok,"Active profile changed");
Success(manager.Accept(removePxc));
Check(Text(Rows()[0],"profileMode")=="siemens"&&!ProfileEditable(Rows()[1]),"Siemens override deleted on pack removal");
Success(manager.Accept(importPxc));
Success(manager.Accept(Choose(1,"pxc")));
During(Cmd(Rows(),1,"start"),"source",()=>{
    Check(!manager.Accept(importPxc).Ok&&!manager.Accept(removePxc).Ok,"Pack changed during explicit PXC start");
});
Check(Fixture.Profiles[900002]=="pxc"&&Text(Rows()[0],"profile")=="siemens","Mixed worker profiles incorrect");
Success(manager.Accept(Cmd(Rows(),1,"pause")));
Check(!manager.Accept(removePxc).Ok&&!manager.Accept(Choose(1,"siemens")).Ok,"Paused explicit PXC changed");
using(var reopened=new Manager(testing:true)){
    var restored=Success(reopened.Accept(status));
    var persisted=restored.GetProperty("stations");
    Check(Text(persisted[0],"profile")=="siemens"&&Text(persisted[1],"profile")=="pxc"&&
        Text(persisted[1],"profileMode")=="pxc"&&!reopened.Accept(removePxc).Ok,"Active PXC override lost on Helper restart");
}
Success(manager.Accept(Cmd(Rows(),1,"stop")));
During(removePxc,"remove-PXC",()=>{
    Check(!manager.Accept(Cmd(Rows(),1,"start")).Ok,"Station started while its override was being reset");
},fail:true);
Check(Text(Rows()[1],"profileMode")=="pxc","Removal failure lost an override");
Success(manager.Accept(removePxc));
Success(manager.Accept(importPxc));
Check(Text(Rows()[1],"profileMode")=="default"&&Text(Rows()[1],"profile")=="siemens","Reimport silently reactivated PXC");
Success(manager.Accept(Cmd(Rows(),0,"stop")));
Success(manager.Accept(Choose(0,"default")));
Success(manager.Accept(selectPxc));
Check(Text(Rows()[0],"profile")=="pxc","Station did not follow default after reset");
Console.WriteLine("OK - Windows per-station profiles, persistence, mixed launches, pack guards, rollback and removal.");

Success(manager.Accept(Choose(0,"siemens")));
Success(manager.Accept(Cmd(Rows(),0,"pin") with{Mode="npcap"}));
Success(manager.Accept(Cmd(Rows(),1,"pin") with{Mode="npcap"}));
var before=Rows();
During(Cmd(before,0,"start") with{Force=true},"start-900001",()=>{
    var alternate=project with{Stations=[project.Stations[0],project.Stations[1] with{Ip=project.Stations[0].Ip}]};
    var other=Cmd(before,1,"start") with{Force=true};
    var conflict=manager.AcceptRemote(other with{Snapshot=alternate});
    Check(!conflict.Ok&&conflict.Error!.Contains("BACnet"),"Npcap conflict not detected");
    Success(manager.AcceptRemote(other));
});
Check(manager.Running()?.Length==2,"Expected two sessions");
Console.WriteLine("OK - Windows concurrent station operations, persistence, duplicate rejection, TAP and Npcap reservations.");

// Il registro e il login in Doubles.cs sono in memoria. Due sessioni Npcap
// sono ancora vive e la seconda è stata avviata da una GUI remota.
JsonElement Auto(Manager m)=>Success(m.Accept(new("status"))).GetProperty("autoStart");
int Count(Manager m)=>Auto(m).GetProperty("count").GetInt32();
string? Issue(Manager m)=>Text(Auto(m),"issue");
int Delay(Manager m)=>Auto(m).GetProperty("delaySeconds").GetInt32();
Request Interval(int? seconds)=>new("autoStartSet",Mode:"delay",Number:seconds,Protocol:3);
var on=new Request("autoStartSet",Mode:"on");
var off=on with{ Mode="off" };
Check(!Auto(manager).GetProperty("enabled").GetBoolean()&&Count(manager)==0,"Expected opt-in");
Check(Delay(manager)==3,"Wrong default delay");
var legacy=JsonSerializer.Deserialize<ManagerState>("""{"autoStart":true}""",new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
Check(legacy.AutoStart&&legacy.AutoStartDelaySeconds==3,"Missing delay on upgrade");
foreach(var bad in new[]{on with{Mode="wrong"},on with{Number=0},off with{Number=1},Interval(-1),Interval(null),Interval(301)})
    Check(!manager.Accept(bad).Ok&&!manager.AcceptRemote(bad with{Protocol=3}).Ok,"Invalid setting accepted");
Fixture.Step=step=>{if(step=="login")throw new InvalidOperationException("Delay changed login");};
Success(manager.AcceptRemote(Interval(0)));
Check(Delay(manager)==0&&!HelperLogin.Enabled&&Count(manager)==0,"Remote delay toggled startup");
Success(manager.Accept(Interval(300) with{Protocol=0}));
Check(Success(manager.AcceptRemote(status with{Protocol=3})).GetProperty("autoStart").GetProperty("delaySeconds").GetInt32()==300,
    "Remote status missing updated delay");
using(var persisted=new Manager(testing:true))Check(Delay(persisted)==300,"Delay not persisted");
Success(manager.AcceptRemote(Interval(3)));
Fixture.Step=_=>{};
Success(manager.AcceptRemote(Cmd(Rows(),1,"pause")));
Fixture.Step=step=>{if(step=="save")throw new IOException("synthetic save failure");};
Check(!manager.AcceptRemote(Interval(20)).Ok&&Delay(manager)==3,"Delay did not roll back");
Check(!manager.Accept(on).Ok&&!HelperLogin.Enabled&&Count(manager)==0,"Activation did not roll back");
Fixture.Step=_=>{};
Success(manager.AcceptRemote(on with{Protocol=3}));
Check(HelperLogin.Enabled&&Count(manager)==1,"Wrong running set at opt-in");
Success(manager.AcceptRemote(Cmd(Rows(),1,"resume")));
Check(Count(manager)==2,"Resume lost a remote AS");
Success(manager.Accept(Cmd(Rows(),0,"pause")));
Check(Count(manager)==1,"Pause retained a startup entry");
Success(manager.Accept(Cmd(Rows(),0,"restart")));
Check(Count(manager)==2,"Restart from pause did not resume tracking");
Success(manager.AcceptRemote(Cmd(Rows(),1,"stop")));
Check(Count(manager)==1,"Stop retained a startup entry");
Check(!manager.Accept(Cmd(Rows(),1,"start")).Ok&&Count(manager)==1,"Unconfirmed Npcap was remembered");
Success(manager.AcceptRemote(Cmd(Rows(),1,"start") with{Force=true}));
Check(Count(manager)==2,"New successful start missing");

using var db=new RegistryStore("test");
var running=db.Read();
var a=project.StationKey(project.Stations[0]);
var b=project.StationKey(project.Stations[1]);
var launches=new List<long>();
Fixture.Step=step=>{if(step.StartsWith("start-"))launches.Add(Environment.TickCount64);};
using(var attached=new Manager(testing:true)){
    var beforeAttach=Fixture.Polls[900001];
    await attached.RecoverAtStartup();
    Check(Fixture.Polls[900001]==beforeAttach+1,"Polled a live AS repeatedly during startup");
    Check(attached.Running()?.Length==2&&launches.Count==0&&Issue(attached)==null,"Duplicated a live VM");
}
// Il riavvio del PC rende invalidi i PID, mentre persiste la configurazione.
foreach(var slot in running.Slots.Values)slot.Active!.Worker=0;
db.Save(running);
Fixture.Profiles.Clear();
using(var restored=new Manager(testing:true)){
    Check(restored.Running()?.Length==0&&Count(restored)==2,"Reconcile lost startup entries");
    await restored.RecoverAtStartup();
    await restored.RecoverAtStartup();
    Check(launches.Count==2&&launches[1]-launches[0]>=3000,"Restores duplicated or too close");
    Check(Fixture.Profiles[900001]=="siemens"&&Fixture.Profiles[900002]=="pxc","Automatic restart lost mixed station profiles");
    var saved=db.Read();
    foreach(var (id,slot) in running.Slots){
        var vm=saved.Slots[id];
        Check(vm.Active?.Npcap==true&&vm.Generation==slot.Generation&&vm.Active.DeviceId==slot.Active!.DeviceId&&
            vm.Active.Instance==slot.Active.Instance&&vm.Active.Ip==slot.Active.Ip,"Disk or NIC changed");
    }
}
launches.Clear();
db.Save(running);
using(var retimed=new Manager(testing:true)){
    Success(retimed.AcceptRemote(Interval(300)));
    Check(Count(retimed)==2&&HelperLogin.Enabled,"Delay changed the startup plan");
    var task=retimed.RecoverAtStartup();
    Check(SpinWait.SpinUntil(()=>retimed.Running()?.Length==1,5000),"First launch delayed");
    await Task.Delay(2100);
    Check(Auto(retimed).GetProperty("busy").GetBoolean()&&retimed.Running()?.Length==1,"Missing wait");
    // Il nuovo intervallo decorre dalla fine del primo avvio, già trascorso.
    Success(retimed.AcceptRemote(Interval(2)));
    await task.WaitAsync(TimeSpan.FromMilliseconds(1500));
    Check(launches.Count==2&&Count(retimed)==2&&Delay(retimed)==2,"Queue not rescheduled");
    using var reopened=new Manager(testing:true);
    Check(Count(reopened)==2&&Delay(reopened)==2,"Schedule lost after restart");
}
launches.Clear();
db.Save(running);
using(var cancelled=new Manager(testing:true)){
    var task=cancelled.RecoverAtStartup();
    Check(SpinWait.SpinUntil(()=>cancelled.Running()?.Length==1,5000),"No first recovery");
    Check(Auto(cancelled).GetProperty("busy").GetBoolean(),"Missing busy status");
    Success(cancelled.AcceptRemote(Interval(300)));
    Success(cancelled.AcceptRemote(off with{Protocol=3}));
    await task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(launches.Count==1&&!HelperLogin.Enabled&&Count(cancelled)==0&&cancelled.Running()?.Length==1&&Delay(cancelled)==300,
        "Off did not cancel queue safely or changed delay");
}
HelperLogin.Enabled=true;
db.Save(running);
launches.Clear();
{
    var closing=new Manager(testing:true);
    var task=closing.RecoverAtStartup(()=>true);
    closing.Dispose();
    await task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(launches.Count==0,"Started during shutdown");
}
using(var interrupted=new Manager(testing:true)){
    var prior=Fixture.Step;
    Fixture.Step=step=>{
        if(step=="source")Success(interrupted.Accept(off));
        else prior(step);
    };
    await interrupted.RecoverAtStartup();
    Check(launches.Count==0&&Count(interrupted)==0&&Issue(interrupted)==null,"Disable during disk check ignored");
    HelperLogin.Enabled=true;
    db.Save(running);
    Fixture.Step=prior;
}

Fixture.MissingDisk=a;
using(var partial=new Manager(testing:true,archives:new())){
    await partial.RecoverAtStartup();
    Check(launches.Count==1&&Issue(partial)?.Contains("AS900001")==true&&Count(partial)==2,"Missing disk skipped incorrectly");
    var rows=Success(partial.Accept(status)).GetProperty("stations");
    Check(Pid(rows[0])==null&&Pid(rows[1])==100002,"Wrong VM after partial recovery");
    Fixture.MissingDisk=null;
    Success(partial.Accept(Cmd(rows,0,"import")));
    Check(Count(partial)==1&&Issue(partial)==null,"Import retained old startup entry");
}
db.Save(running);
var nic=NetworkOptions.Nic;
NetworkOptions.Nic=nic with{Id=Guid.NewGuid().ToString()};
launches.Clear();
using(var changed=new Manager(testing:true)){
    Success(changed.Accept(Cmd(Success(changed.Accept(status)).GetProperty("stations"),1,"reset")));
    Check(Count(changed)==1,"Reset retained a startup entry");
    await changed.RecoverAtStartup();
    Check(launches.Count==0&&Issue(changed)!=null,"Changed Npcap adapter accepted");
}
NetworkOptions.Nic=nic;
var duplicate=running.Slots[b].Startup!;
running.Slots[b].Startup=duplicate with{Ip=running.Slots[a].Startup!.Ip};
db.Save(running);
using(var conflict=new Manager(testing:true)){
    await conflict.RecoverAtStartup();
    Check(launches.Count==1&&Issue(conflict)?.Contains("BACnet")==true,"Automatic Npcap conflict ignored");
}

running.Slots.Remove(b);
var tapSlot=running.Slots[a];
tapSlot.Startup=tapSlot.Startup! with{NpcapDevice=null};
tapSlot.Npcap=false;
tapSlot.Pin=1;
db.Save(running);
launches.Clear();
using(var tap=new Manager(testing:true)){
    await tap.RecoverAtStartup();
    Check(launches.Count==1&&db.Read().Slots[a].Active?.Tap==1,"Wrong fixed TAP on recovery");
}
db.Save(running);
TapDevices.Block(1);
launches.Clear();
var creates=0;
Fixture.Step=step=>{if(step.StartsWith("create")||step=="disk"||step.StartsWith("start-"))creates++;};
using(var unavailable=new Manager(testing:true)){
    await unavailable.RecoverAtStartup();
    Check(creates==0&&Issue(unavailable)!=null&&Count(unavailable)==1,"Occupied TAP bypassed");
}
TapDevices.Remove(1,"");
using(var missing=new Manager(testing:true)){
    await missing.RecoverAtStartup();
    Check(creates==0&&Issue(missing)!=null,"Missing TAP recreated automatically");
}
Console.WriteLine("OK - Windows local/remote startup, delay validation and rescheduling, cancellation, disk, Npcap and TAP guards.");

Fixture.Step=_=>{};
Firmware.Arm64=true;
db.Save(new());
using(var packs=new Manager(testing:true)){
    Success(packs.Accept(importPack));
    Request Gateway(string op){
        var row=Success(packs.Accept(status with{Snapshot=catalog})).GetProperty("stations")[2];
        return new(op,catalog.Id,candidate.Id,Revision:Text(row,"revision"),Snapshot:catalog);
    }
    JsonElement GlobalTuning()=>Success(packs.Accept(status)).GetProperty("qemu").GetProperty("tuning");
    JsonElement GatewayTuning()=>Success(packs.Accept(status with{Snapshot=catalog})).GetProperty("stations")[2].GetProperty("tuning");
    Request Duration(int? minutes)=>new("qemuTune",Mode:"pxg3FinCacheMinutes",Number:minutes,Revision:Text(GlobalTuning(),"revision"));
    Request Tune(string choice)=>Gateway("setStationTuning") with{Mode="default,default,"+choice};
    var enable=new Request("qemuTune",Mode:"pxg3FinCache",Number:1,Revision:Text(GlobalTuning(),"revision"));
    Check(!GlobalTuning().GetProperty("pxg3FinCache").GetBoolean()&&Text(GatewayTuning(),"finCache")=="default","Unexpected FIN defaults");
    Check(GlobalTuning().GetProperty("pxg3FinCacheMinutes").GetInt32()==2 &&
        JsonSerializer.Deserialize<ManagerState>("{}")!.Pxg3FinCacheMinutes==2 &&
        JsonSerializer.Deserialize<Session>("{}")!.FinCacheMinutes==2,"Legacy FIN duration migration failed");
    foreach(var bad in new int?[]{null,-1,0,1441})
        Check(!packs.Accept(Duration(bad)).Ok,"Invalid FIN duration accepted");
    Check(!packs.AcceptRemote(Duration(60)).Ok,"Remote FIN duration accepted");
    Check(!packs.Accept(enable).Ok&&!packs.Accept(Tune("on")).Ok,"Enabled FIN with legacy pack");
    FinCatalog.Module=true;
    var staleFin=Tune("on");
    Check(!packs.AcceptRemote(enable).Ok,"Remote global tuning allowed");
    Success(packs.Accept(enable));
    Check(!packs.Accept(enable).Ok&&!packs.Accept(staleFin).Ok,"Stale tuning accepted");
    Check(!packs.Accept(Tune("on") with{Mode="off,on,on"}).Ok,"Unsupported TCG/affinity options accepted");
    var pxcRows=Success(packs.Accept(status)).GetProperty("stations");
    Check(!packs.Accept(Cmd(pxcRows,0,"setStationTuning") with{Mode="default,default,on"}).Ok,"FIN on PXC");
    Success(packs.Accept(Gateway("start")));
    Check(GatewayTuning().GetProperty("runningFinCache").GetBoolean(),"Missing global FIN option on launch");
    Check(GatewayTuning().GetProperty("runningFinCacheMinutes").GetInt32()==2,"Missing FIN duration on launch");
    Success(packs.Accept(Gateway("pause")));
    var beforeDuration=Tune("off");
    var change=Duration(1440);
    Success(packs.Accept(change));
    Check(!packs.Accept(change).Ok&&!packs.Accept(beforeDuration).Ok,"Stale duration allowed");
    Success(packs.AcceptRemote(Tune("off")));
    Check(GatewayTuning().GetProperty("runningFinCache").GetBoolean()&&Text(GatewayTuning(),"finCache")=="off",
        "Changed FIN in paused VM before a new launch");
    using(var reload=new Manager(testing:true)){
        var saved=Success(reload.Accept(status with{Snapshot=catalog})).GetProperty("stations")[2].GetProperty("tuning");
        Check(Text(saved,"finCache")=="off"&&saved.GetProperty("defaultFinCache").GetBoolean(),"Lost FIN settings");
        Check(saved.GetProperty("finCacheMinutes").GetInt32()==1440 &&
            saved.GetProperty("runningFinCacheMinutes").GetInt32()==2,"FIN duration not retained or changed while paused");
    }
    Check(!packs.Accept(removePxg).Ok&&!packs.Accept(importPack).Ok,"Paused PXG3 pack modified");
    Success(packs.Accept(importPxc));
    Success(packs.Accept(selectOfficial));
    Success(packs.Accept(selectPxc));
    Success(packs.Accept(removePxc));
    var snap=Success(packs.Accept(status with{Snapshot=catalog}));
    Check(Text(snap,"pxcProfile")=="siemens"&&Text(snap.GetProperty("stations")[2],"state")=="paused","Removing PXC changed PXG3 VM or retained profile");
    Success(packs.Accept(Gateway("stop")));
    Success(packs.Accept(Gateway("start")));
    Check(!GatewayTuning().GetProperty("runningFinCache").GetBoolean(),"Ignored FIN override");
    Check(GatewayTuning().GetProperty("runningFinCacheMinutes").ValueKind==JsonValueKind.Null,"Disabled FIN still has a duration");
    Success(packs.Accept(Gateway("stop")));
    Success(packs.Accept(Tune("default")));
    Success(packs.Accept(Duration(1)));
    Success(packs.Accept(Gateway("start")));
    Check(GatewayTuning().GetProperty("runningFinCacheMinutes").GetInt32()==1,"New FIN duration not applied");
    Success(packs.Accept(Gateway("stop")));
    FinCatalog.Module=false;
    Success(packs.Accept(Gateway("start")));
    Check(!GatewayTuning().GetProperty("runningFinCache").GetBoolean(),"FIN still active after downgrade");
    Success(packs.Accept(Gateway("stop")));
    Success(packs.Accept(removePxg));
}
Console.WriteLine("OK - Windows FIN defaults, overrides, revisions, persistence, pending changes and downgrade.");
Console.WriteLine("OK - Windows independent pack families, pending, running, paused and profile switch guards.");

// Il gruppo segue la sessione QEMU e il progetto originale, anche cambiando GUI.
db.Save(new(){AutoStartDelaySeconds=0});
using(var batch=new Manager(testing:true)){
    var groupProject=project with {Stations=[..project.Stations,
        new("Dev_C","AS900003","PXC7.E400L",900003,"192.0.2.3"),
        new("Dev_D","AS900004","PXC7.E400L",900004,"192.0.2.4")]};
    var other=project with {Id=new string('B',64), Name="QA2",Stations=[
        new("Dev_A","AS900005","PXC7.E400L",900005,"192.0.2.5")]};
    JsonElement Info(SimulationProject p)=>Success(batch.Accept(new("status",p.Id,Snapshot:p)));
    JsonElement Control()=>Info(groupProject).GetProperty("projectControl");
    Request GroupCommand(string op,string[]? ids=null)=>new(op,groupProject.Id,
        Revision:Text(Control(),op is "startProject" or "startAllProject"?"startRevision":"revision"),
        Snapshot:groupProject,StationIds:ids);
    string StateAt(int i)=>Text(Info(groupProject).GetProperty("stations")[i],"state")!;
    Request IndividualCommand(SimulationProject p,int i,string op){
        var row=Info(p).GetProperty("stations")[i];
        return new(op,p.Id,p.Stations[i].Id,Revision:Text(row,"revision"),Snapshot:p);
    }
    void Individual(SimulationProject p,int i,string op)=>Success(batch.Accept(IndividualCommand(p,i,op)));
    void One(int i,string op)=>Individual(groupProject,i,op);
    async Task<JsonElement> WaitForGroup(){
        for(int i=0;i<200;i++){
            var ctl=Control();
            if(Text(ctl,"operation")==null)return ctl;
            await Task.Delay(20);
        }
        throw new TimeoutException("Project request did not complete");
    }
    async Task<JsonElement> Group(string op){
        Success(batch.AcceptRemote(GroupCommand(op)));
        return await WaitForGroup();
    }
    Individual(other,0,"start");
    for(int i=0;i<4;i++)One(i,"start");
    var outdated=GroupCommand("pauseProject");
    One(3,"pause");
    Check(!batch.Accept(outdated).Ok,"Stale project revision accepted");
    var paused=await Group("pauseProject");
    Check(paused.GetProperty("remembered").GetInt32()==3&&Enumerable.Range(0,4).All(i=>StateAt(i)=="paused"),"Wrong pause list");
    Check(!batch.Accept(GroupCommand("pauseProject")).Ok,"Duplicate pause overwrote group");
    One(0,"resume");
    One(1,"stop");
    var resumed=await Group("resumeProject");
    Check(resumed.GetProperty("skipped").GetInt32()==2 && !Control().GetProperty("canResume").GetBoolean(),"Manual intervention not respected");
    Check(StateAt(0)=="running"&&StateAt(1)=="stopped"&&StateAt(2)=="running"&&StateAt(3)=="paused","Unexpected resume state");
    await Group("pauseProject");
    One(0,"stop"); One(0,"start"); One(0,"pause");
    One(2,"resume"); One(2,"pause");
    var replaced=await Group("resumeProject");
    Check(StateAt(0)=="paused"&&StateAt(2)=="running"&&replaced.GetProperty("skipped").GetInt32()==1
        &&replaced.GetProperty("remembered").GetInt32()==0,"Wrong session resumed or paused-again member lost");
    var restarted=await Group("restartProject");
    Check(restarted.GetProperty("total").GetInt32()==1&&StateAt(0)=="paused"&&StateAt(3)=="paused","Restart woke paused machine");
    One(0,"resume");
    Fixture.Step=step=>{if(step=="pause-900001")throw new InvalidOperationException("Synthetic failure");};
    var partial=await Group("pauseProject");
    Fixture.Step=_=>{};
    Check(partial.GetProperty("failed").GetInt32()==1&&StateAt(2)=="paused","Partial failure stopped other targets");
    await Group("resumeProject");
    using var entered=new ManualResetEventSlim();
    using var release=new ManualResetEventSlim();
    Fixture.Step=step=>{if(step=="pause-900001"){entered.Set();release.Wait(TimeSpan.FromSeconds(5));}};
    Success(batch.Accept(GroupCommand("pauseProject")));
    try{
        Check(entered.Wait(TimeSpan.FromSeconds(5)),"Group never reached worker");
        Check(!batch.Accept(GroupCommand("stopProject")).Ok,"Concurrent job accepted");
        One(2,"stop");
    }finally{release.Set();}
    var changed=await WaitForGroup();
    Fixture.Step=_=>{};
    Check(changed.GetProperty("skipped").GetInt32()==1&&StateAt(2)=="stopped","Target changed during batch");
    await Group("stopProject");
    Check(Enumerable.Range(0,4).All(i=>StateAt(i)=="stopped")&&!Control().GetProperty("canResume").GetBoolean(),"Project stop incomplete");

    // Riprendi si può ripetere anche se la risposta alla prima richiesta va persa.
    for(int i=0;i<4;i++)One(i,"start");
    await Group("pauseProject");
    var retry=GroupCommand("resumeProject");
    var continueA=IndividualCommand(groupProject,0,"resume");
    var continueB=IndividualCommand(groupProject,1,"resume");
    var singles=new List<string>();
    Fixture.Step=step=>{if(step.StartsWith("resume-")||step.StartsWith("start-"))singles.Add(step);};
    try{
        Success(batch.Accept(continueA));
        Success(batch.AcceptRemote(continueA));
        One(0,"resume");
        One(1,"stop");
        Success(batch.AcceptRemote(continueB));
        One(1,"resume");
    }finally{Fixture.Step=_=>{};}
    Check(singles.SequenceEqual(new[]{"resume-900001"}),"Redundant resume sent to running or stopped worker");
    Check(StateAt(0)=="running"&&StateAt(1)=="stopped","Resume replay changed a running or stopped VM");

    // A già ripresa, B spenta, C non raggiungibile, D ancora in pausa.
    // Non interrogare status dalla GUI durante l'operazione. Running esegue
    // un unico Reconcile solo dopo il completamento, senza scansione delle TAP.
    var trace=new System.Collections.Concurrent.ConcurrentQueue<string>();
    Fixture.Step=step=>{
        trace.Enqueue(step);
        if(step=="resume-900003")throw new IOException("Synthetic worker communication error");
    };
    try{
        Success(batch.AcceptRemote(retry));
        Check(SpinWait.SpinUntil(()=>batch.Running()!=null,5000),"Project resume did not finish");
    }finally{Fixture.Step=_=>{};}
    Check(!trace.Contains("scan")&&trace.Where(s=>s.StartsWith("status-")).Order().SequenceEqual(
        new[]{"status-900001","status-900003","status-900004","status-900005"}),"Unexpected extra inventory or status sweep");
    Check(trace.Where(s=>s.StartsWith("resume-")||s.StartsWith("start-")).Order().SequenceEqual(
        new[]{"resume-900003","resume-900004"}),"Wrong worker targets or retries after communication failure");
    var finished=Control();
    Check(finished.GetProperty("total").GetInt32()==4&&finished.GetProperty("completed").GetInt32()==4&&
        finished.GetProperty("skipped").GetInt32()==2&&finished.GetProperty("failed").GetInt32()==1&&
        Text(finished,"message")!.Contains("AS900003"),"Wrong resume results or missing communication failure");
    Check(finished.GetProperty("remembered").GetInt32()==0&&!finished.GetProperty("canResume").GetBoolean(),
        "Failed resume retained project pause");
    Check(StateAt(0)=="running"&&StateAt(1)=="stopped"&&StateAt(2)=="paused"&&StateAt(3)=="running",
        "Resume retry or failure changed another station");
    await Group("pauseProject");
    One(0,"resume");
    One(3,"stop");
    var allSkipped=await Group("resumeProject");
    Check(allSkipped.GetProperty("skipped").GetInt32()==2&&allSkipped.GetProperty("failed").GetInt32()==0&&
        allSkipped.GetProperty("remembered").GetInt32()==0&&StateAt(0)=="running"&&StateAt(2)=="paused"&&StateAt(3)=="stopped",
        "Project resume with only no-ops failed or reactivated an unrelated paused VM");
    var stoppedSet=await Group("stopProject");
    Check(stoppedSet.GetProperty("stopped").GetInt32()==2 && stoppedSet.GetProperty("canStart").GetBoolean() &&
        stoppedSet.GetProperty("canStartAll").GetBoolean() && stoppedSet.GetProperty("startableIds").GetArrayLength()==4,
        "Stop set does not include exactly the running and paused VMs");
    Check(!Info(other).GetProperty("projectControl").GetProperty("canStart").GetBoolean(),"Stop set leaked to another project");
    var restored=await Group("startProject");
    Check(restored.GetProperty("failed").GetInt32()==0 && !restored.GetProperty("canStart").GetBoolean() &&
        StateAt(0)=="running" && StateAt(1)=="stopped" && StateAt(2)=="running" && StateAt(3)=="stopped",
        "Did not restore only VMs stopped by the last project stop");
    var selection=new[]{groupProject.Stations[1].Id};
    var beforePin=GroupCommand("startAllProject",selection);
    Success(batch.Accept(IndividualCommand(groupProject,1,"pin") with{Mode="npcap"}));
    Check(!batch.AcceptRemote(beforePin with{Force=true}).Ok,"Changed network accepted with a stale selection");
    var unconfirmed=batch.AcceptRemote(GroupCommand("startAllProject",selection));
    if(unconfirmed.Ok)Check((await WaitForGroup()).GetProperty("failed").GetInt32()==1,"Unconfirmed Npcap start not reported");
    Check(StateAt(1)=="stopped","Started Npcap without confirmation");
    Success(batch.AcceptRemote(GroupCommand("startAllProject",selection) with{Force=true}));
    var started=await WaitForGroup();
    Check(started.GetProperty("total").GetInt32()==1 && started.GetProperty("failed").GetInt32()==0 &&
        StateAt(1)=="running" && StateAt(3)=="stopped" &&
        started.GetProperty("startableIds").Deserialize<string[]>()!.SequenceEqual([groupProject.Stations[3].Id]),
        "Remote selection did not respect Npcap confirmation or changed unselected VM");
    await Group("stopProject");
    Check(Text(Info(other).GetProperty("stations")[0],"state")=="running","Changed another project");
    Individual(other,0,"stop");
}
Console.WriteLine("OK - Project stop/start, Npcap selection, pause membership, session reuse, concurrency, failures and isolation.");
