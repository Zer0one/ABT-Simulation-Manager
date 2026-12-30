using System.Text.Json;
using AbtSim;

var project=new SimulationProject(Local.Hash("project"),"Test","6.1",[
    new("Dev_1","AS1",RuntimeStore.Pxc,1,null),new("Dev_2","AS2",RuntimeStore.Pxc,2,null),
    new("Dev_3","AS3",RuntimeStore.Pxc,3,null),new("Dev_4","AS4",RuntimeStore.Pxc,4,null),
    new("Dev_5","WS5","PXG3.W100-2",5,null)]);
var other=project with {Id=Local.Hash("other"),Name="Other"};
var helper=new Engine();

static void Check(bool ok,string detail){if(!ok)throw new InvalidOperationException(detail);}
static JsonElement Ok(Answer answer){
    Check(answer.Ok,answer.Error??"Request failed");
    return JsonSerializer.SerializeToElement(answer.Data,Local.Json);
}
JsonElement Status(SimulationProject? p=null,bool remote=false){
    p??=project;
    return Ok(helper.Execute(new("status",p.Id,Snapshot:p),remote));
}
JsonElement Row(int index,SimulationProject? p=null)=>Status(p).GetProperty("stations")[index];
string State(int i)=>Row(i).GetProperty("state").GetString()!;
Request Cmd(int index,string op,string? mode=null)=>new(op,project.Id,project.Stations[index].Id,
    Revision:Row(index).GetProperty("revision").GetString(),Snapshot:project,Mode:mode);
void Act(int index,string op,string? mode=null)=>Ok(helper.Execute(Cmd(index,op,mode)));
Task<Answer> Contended(Request command){
    using var requested=new ManualResetEventSlim();
    lock(helper.TestGate){
        var task=Task.Factory.StartNew(()=>{requested.Set();return helper.Execute(command);},
            TaskCreationOptions.LongRunning);
        Check(requested.Wait(2000),"Missing "+command.Op);
        var blocked=Task.Factory.StartNew(()=>helper.Execute(new("status",project.Id,Snapshot:project),remote:true),
            TaskCreationOptions.LongRunning).Result;
        Check(blocked.Status==409 && JsonSerializer.SerializeToElement(blocked.Data).GetProperty("helperBusy").GetBoolean(),
            "Unmarked status contention");
        // Per Ferma superare anche il limite precedente di tre secondi.
        Check(!task.Wait(command.Op=="start"?100:2800),command.Op+" rejected during inventory contention");
        return task;
    }
}
void Profile(int i,string mode,string current,bool editable){
    var row=Row(i);
    Check(row.GetProperty("profileMode").GetString()==mode && row.GetProperty("profile").GetString()==current &&
        row.GetProperty("canChangeProfile").GetBoolean()==editable,$"Unexpected profile for AS {i}");
}
void Pack(string op,bool allowed=true,string mode="PXC"){
    try{helper.ManageUnofficial(op,"PXC",mode);Check(allowed,"Unexpected pack action "+op);}
    catch(OperatorError){Check(!allowed,"Pack action blocked "+op);}
}
bool PackBusy()=>Status().GetProperty("unofficialPacks").EnumerateArray()
    .Single(p=>p.GetProperty("family").GetString()=="PXC").GetProperty("busy").GetBoolean();
JsonElement Group(string op,string? rev=null,int? expectedResumes=null,string[]? ids=null){
    bool start=op is "startProject" or "startAllProject";
    rev??=Status().GetProperty("projectControl").GetProperty(start?"startRevision":"revision").GetString();
    VmHost.Calls.Clear();
    Ok(helper.Execute(new(op,project.Id,Revision:rev,Snapshot:project,StationIds:ids),remote:start));
    helper.WaitForGroup();
    if(op=="resumeProject"){
        Check(!VmHost.Calls.Any(c=>c.Op=="status" && c.Id!=VmHost.FailResume),"Unexpected VM scan on resume");
        Check(VmHost.Calls.All(c=>c.Op is "resume" or "status"),"Unexpected command on resume");
        Check(VmHost.Calls.Count(c=>c.Op=="resume")==expectedResumes,"Wrong number of worker resume calls");
    }
    return Status().GetProperty("projectControl");
}
JsonElement WaitStatus(Func<JsonElement,bool> ready){
    for(int i=0;i<200;i++){
        var status=Status();
        if(ready(status))return status;
        Thread.Sleep(10);
    }
    throw new TimeoutException("Timed out waiting for operation");
}

// Il coordinatore deve inoltrare Riprendi per ogni voce originale. È il
// comando della AS a distinguere una pausa ancora valida da un no-op.
void CheckResumeDispatch(){
    var control=new ProjectControl();
    var gate=new object();
    var expected=project.Stations.Take(3).Select(s=>s.Id).ToArray();
    var seen=new List<string>();
    ProjectControl.Vm Read(Station s)=>new(s,s.Id,expected.Contains(s.Id)?"running":"paused",false);
    JsonElement Info()=>JsonSerializer.SerializeToElement(control.Status(project,Read),Local.Json);
    void Await(){
        while(control.Busy)Check(Monitor.Wait(gate,5000),"Project dispatch timeout");
    }
    lock(gate){
        string? Revision()=>Info().GetProperty("revision").GetString();
        control.Begin(gate,new("pauseProject",project.Id,Revision:Revision()),project,0,Read,(_,op)=>op=="pause");
        Await();
        control.Begin(gate,new("resumeProject",project.Id,Revision:Revision()),project,0,
            _=>throw new InvalidOperationException("Unexpected status read"),(vm,op)=>{
                Check(op=="resume" && vm.Session==vm.Station.Id,"Wrong command or session");
                seen.Add(vm.Station.Id);
                return vm.Station.Id==expected[2]; // AS1 già ripresa, AS2 ferma, AS3 in pausa.
            });
        Await();
        Check(seen.Count==expected.Length && seen.Order().SequenceEqual(expected.Order()) &&
            Info().GetProperty("skipped").GetInt32()==2,"Resume did not dispatch the original set");
    }
    control.Close();
}

// Il coordinatore distingue le AS fermate dal comando da quelle che
// risultano ferme per una causa diversa, anche dopo uno stop parziale.
void CheckStartDispatch(){
    var control=new ProjectControl();
    var gate=new object();
    var ids=project.Stations.Select(s=>s.Id).ToArray();
    var rows=project.Stations.Select((s,i)=>new ProjectControl.Vm(s,s.Id,i==1?"paused":"running",false))
        .ToDictionary(vm=>vm.Station.Id);
    ProjectControl.Vm Read(Station s)=>rows[s.Id];
    JsonElement Info()=>JsonSerializer.SerializeToElement(control.Status(project,Read),Local.Json);
    Request Command(string op,string[]? selection=null)=>new(op,project.Id,
        Revision:Info().GetProperty(op=="stopProject"?"revision":"startRevision").GetString(),StationIds:selection);
    JsonElement Run(Request request,Func<ProjectControl.Vm,string,bool> execute,int delay=0){
        control.Begin(gate,request,project,delay,Read,execute);
        while(control.Busy)Check(Monitor.Wait(gate,5000),"Project start timeout");
        return Info();
    }
    void Reject(Request request){
        try{Run(request,(_,_)=>false);}
        catch(OperatorError){return;}
        throw new InvalidOperationException("Accepted invalid request "+request.Op);
    }
    lock(gate){
        rows[ids[4]]=new(project.Stations[4],null,"stopped",false,false);
        Reject(Command("stopProject") with{Force=true});
        var stopped=Run(Command("stopProject"),(vm,op)=>{
            string id=vm.Station.Id;
            Check(op=="stop","Unexpected stop action");
            rows[id]=new(vm.Station,null,"stopped",false,true,"ready");
            if(id==ids[2])throw new IOException("Synthetic stop error");
            return id!=ids[3];
        });
        Check(stopped.GetProperty("stopped").GetInt32()==2 && stopped.GetProperty("failed").GetInt32()==1 &&
            stopped.GetProperty("skipped").GetInt32()==1 && stopped.GetProperty("canStart").GetBoolean(),
            "Failed or skipped stops included in project start");
        Reject(Command("startProject",[ids[0]]));
        Reject(Command("startAllProject"));
        Reject(Command("startAllProject",[]));
        Reject(Command("startAllProject",[ids[2],ids[2]]));
        Reject(Command("startAllProject",[ids[2],"unknown"]));
        Reject(Command("startAllProject",[ids[2],ids[4]]));

        var starts=new List<string>();
        bool Start(ProjectControl.Vm vm,string op){
            string id=vm.Station.Id;
            Check(op=="start" && vm.Session==null && vm.Revision=="ready","Wrong action or stale station revision");
            starts.Add(id);
            if(starts.Count==1)throw new IOException("Synthetic startup error");
            rows[id]=new(vm.Station,id,"running",false);
            return true;
        }
        var partial=Run(Command("startProject"),Start);
        Check(starts.Order().SequenceEqual(ids.Take(2).Order()) && partial.GetProperty("failed").GetInt32()==1 &&
            partial.GetProperty("canStart").GetBoolean() &&
            partial.GetProperty("rememberedIds").Deserialize<string[]>()!.SequenceEqual([starts[0]]),
            "Failed start lost or other AS not started");
        rows[starts[0]]=rows[starts[0]] with{CanStart=false};
        Check(!Info().GetProperty("canStart").GetBoolean() && Info().GetProperty("canStartAll").GetBoolean(),
            "Unavailable remembered VM enabled project start");
        rows[starts[0]]=rows[starts[0]] with{CanStart=true};
        var retry=Run(Command("startProject"),Start);
        Check(starts.Count==3 && starts[2]==starts[0] && retry.GetProperty("failed").GetInt32()==0 &&
            !retry.GetProperty("canStart").GetBoolean(),"Retry did not start only the failed AS");
        Reject(Command("startProject"));
        Reject(Command("startAllProject",[ids[0],ids[2]]));
        // La quinta AS è ancora avviabile ma la configurazione cambia dopo la conferma.
        rows[ids[4]]=rows[ids[4]] with{CanStart=true,Revision="ready"};
        var times=new List<long>();
        var selected=Run(Command("startAllProject",[ids[2],ids[3],ids[4]]),(vm,op)=>{
            rows[ids[4]]=rows[ids[4]] with{Revision="changed"};
            times.Add(Environment.TickCount64);
            return Start(vm,op);
        },delay:1);
        Check(selected.GetProperty("failed").GetInt32()==0 && times.Count==2 && times[1]-times[0]>=900 &&
            selected.GetProperty("skipped").GetInt32()==1 &&
            selected.GetProperty("startableIds").Deserialize<string[]>()!.SequenceEqual([ids[4]]),
            "Missing startup delay or changed revision started");
    }
    control.Close();
}

JsonElement TuningInfo()=>Status().GetProperty("qemu").GetProperty("tuning");
Request Tune(string mode,int number)=>new("qemuTune",Mode:mode,Number:number,
    Revision:TuningInfo().GetProperty("revision").GetString());
VmLease Lease(int i)=>helper.CurrentLease(project.StationKey(project.Stations[i]));

void CheckQemuTuning(){
    void Expect(bool cache,bool affinity,bool pxg,bool pxgAffinity=false){
        var s=TuningInfo();
        Check(s.GetProperty("pxcCache").GetBoolean()==cache &&
              s.GetProperty("pxcAffinity").GetBoolean()==affinity &&
              s.GetProperty("pxg3Cache").GetBoolean()==pxg &&
              s.GetProperty("pxg3Affinity").GetBoolean()==pxgAffinity,"Unexpected tuning settings");
    }

    Expect(false,false,false);
    Check(Status(remote:true).GetProperty("qemu").ValueKind==JsonValueKind.Null,"Remote QEMU settings");
    var pending=Tune("pxcCache",1);
    Check(helper.Execute(pending,remote:true).Status==403 &&
          helper.Execute(pending with {Protocol=3}).Status==403,"Remote tuning accepted");
    foreach(var bad in new[]{pending with {Mode="unknown"},pending with {Mode=null},
        pending with {Number=null},pending with {Number=-1},pending with {Number=2},pending with {Revision=null}})
        Check(!helper.Execute(bad).Ok,"Invalid tuning accepted");
    Ok(helper.Execute(Tune("pxg3Cache",1)));
    Check(!helper.Execute(pending).Ok,"Stale tuning accepted");
    Expect(false,false,true);
    helper.AddPxgDisk(project,project.Stations[4]);
    Act(4,"start");
    var pxg=Lease(4);
    Check(pxg is {Cache256:true,CpuSlot:null,SecondCpuSlot:null},"Wrong PXG3 settings");
    Ok(helper.Execute(Tune("pxcAffinity",1)));
    Act(0,"start");
    Act(0,"pause");
    var first=Lease(0);
    Check(first is {Cache256:false,CpuSlot:0,SecondCpuSlot:null},"Wrong first PXC settings");
    Ok(helper.Execute(Tune("pxcCache",1)));
    Ok(helper.Execute(Tune("pxg3Cache",0)));
    Expect(true,true,false);
    Check(Lease(0)==first && Lease(4)==pxg,"Changed active or paused VM");
    Act(1,"start");
    Check(Lease(1) is {Cache256:true,CpuSlot:1},"Reused paused CPU slot");
    Act(4,"stop");
    Act(4,"start");
    Check(Lease(4) is {Cache256:false,CpuSlot:null,SecondCpuSlot:null},"PXC settings applied to PXG3");

    helper.Dispose();
    helper=new Engine();
    WaitStatus(s=>!s.GetProperty("autoStart").GetProperty("busy").GetBoolean());
    Expect(true,true,false);
    Check(Lease(0)==first && Lease(1).CpuSlot==1,"Lost active settings on Helper restart");
    Act(0,"stop");
    Act(2,"start");
    Check(Lease(2) is {Cache256:true,CpuSlot:0},"CPU slot was not released");
    Ok(helper.Execute(Tune("pxcAffinity",0)));
    Act(3,"start");
    Check(Lease(3) is {Cache256:true,CpuSlot:null} && Lease(2).CpuSlot==0,"Cache without affinity");
    Group("stopProject");

    // Migrazione dalla 0.1.27. L'affinità PXC non abilita quella dei PXG3.
    helper.Dispose();
    PrivateSettings.Save(Path.Combine(Local.Root,"qemu-tuning.json"),
        new {pxcCache=true,pxcAffinity=true,pxg3Cache=true});
    helper=new Engine();
    Expect(true,true,true);
    Check(TuningInfo().GetProperty("pxg3FinCacheMinutes").GetInt32()==2,"Legacy settings lost FIN default");
    Act(4,"start");
    Check(Lease(4) is {Cache256:true,CpuSlot:null,SecondCpuSlot:null},"Legacy settings pinned PXG3");
    Ok(helper.Execute(Tune("pxg3Affinity",1)));
    Check(Lease(4) is {CpuSlot:null,SecondCpuSlot:null},"Changed running PXG3");
    Act(4,"stop");
    Act(0,"start");
    Act(4,"start");
    var pinned=Lease(4);
    Check(Lease(0) is {CpuSlot:0,SecondCpuSlot:null} &&
          pinned is {Cache256:true,CpuSlot:1,SecondCpuSlot:2},"CPU sharing across PXC and PXG3");

    helper.Dispose();
    helper=new Engine();
    WaitStatus(s=>!s.GetProperty("autoStart").GetProperty("busy").GetBoolean());
    Expect(true,true,true,true);
    Check(Lease(4)==pinned,"Lost PXG3 CPU pair on Helper restart");
    Act(1,"start");
    Act(2,"start");
    Act(3,"start");
    Check(Lease(1).CpuSlot==3 && Lease(2).CpuSlot==0 && Lease(3).CpuSlot==1,
        "CPU sharing ignored PXG3 slot or load");
    Act(4,"stop");
    Act(4,"start");
    Check(Lease(4) is {CpuSlot:2,SecondCpuSlot:1},"Expected least used CPU then first tied CPU");
    Group("stopProject");

    Ok(helper.Execute(Tune("pxcAffinity",0)));
    Ok(helper.Execute(Tune("pxg3Cache",0)));
    Expect(true,false,false,true);
    Act(0,"start");
    Check(Lease(0) is {CpuSlot:null,SecondCpuSlot:null},"PXG3 affinity applied to PXC");
    CpuAffinity.Capacity=1;
    try {
        Check(!helper.Execute(Cmd(4,"start")).Ok && State(4)=="stopped" && VmHost.Active.Count==1,
            "Started a pinned PXG3 on one CPU");
    } finally { CpuAffinity.Capacity=4; }
    Act(4,"start");
    Check(Lease(4) is {Cache256:false,CpuSlot:0,SecondCpuSlot:1},"PXG3 affinity without cache");
    Ok(helper.Execute(Tune("pxg3Affinity",0)));
    Check(Lease(4) is {CpuSlot:0,SecondCpuSlot:1},"Unpinned a running PXG3");
    Act(4,"stop");
    Act(4,"start");
    Check(Lease(4) is {CpuSlot:null,SecondCpuSlot:null},"PXG3 affinity not disabled");
    Group("stopProject");
    helper.Dispose();
    helper=new Engine();
    Expect(true,false,false);
}

void CheckFinDuration(){
    const string mode="pxg3FinCacheMinutes";
    JsonElement Info()=>Row(4).GetProperty("tuning");
    Check(TuningInfo().GetProperty(mode).GetInt32()==2 &&
        Row(0).GetProperty("tuning").GetProperty("finCacheMinutes").ValueKind==JsonValueKind.Null,
        "Unexpected family FIN duration defaults");
    var change=Tune(mode,1);
    foreach(var bad in new int?[]{null,-1,0,1441})
        Check(!helper.Execute(change with{Number=bad}).Ok,"Invalid FIN duration accepted");
    Check(helper.Execute(change,remote:true).Status==403,"Remote FIN duration accepted");
    Act(4,"setStationTuning","default,default,on");
    var start=Cmd(4,"start");
    Ok(helper.Execute(change));
    Check(!helper.Execute(change).Ok && !helper.Execute(start).Ok,"Stale FIN settings accepted");
    Act(4,"start");
    Check(Lease(4) is {FinCache:true,FinCacheMinutes:1},"Per-station FIN override ignored duration");
    var old=JsonSerializer.SerializeToNode(Lease(4),Local.Json)!.AsObject();
    old.Remove("finCacheMinutes");
    Check(old.Deserialize<VmLease>(Local.Json)!.FinCacheMinutes==2,"Legacy active FIN duration migration failed");
    Act(4,"pause");
    Ok(helper.Execute(Tune(mode,1440)));
    helper.Dispose();
    helper=new Engine();
    WaitStatus(s=>!s.GetProperty("autoStart").GetProperty("busy").GetBoolean());
    Check(Info().GetProperty("finCacheMinutes").GetInt32()==1440 &&
          Info().GetProperty("runningFinCacheMinutes").GetInt32()==1,"Changed paused lease or lost FIN duration");
    Act(4,"stop");
    Act(4,"start");
    Check(Lease(4) is {FinCache:true,FinCacheMinutes:1440},"New FIN duration not applied");
    Act(4,"stop");
    Act(4,"setStationTuning","default,default,default");
    Act(4,"start");
    Check(Info().GetProperty("runningFinCacheMinutes").ValueKind==JsonValueKind.Null,"Disabled FIN exposed duration");
    Act(4,"stop");
}

void CheckStationTuning(){
    const string op="setStationTuning";
    void Expect(int i,string mode,bool cache,bool affinity,bool? runningCache=null,bool? runningAffinity=null){
        var row=Row(i);
        var t=row.GetProperty("tuning");
        Check(row.GetProperty("canChangeTuning").GetBoolean() &&
              t.GetProperty("cache").GetString()+","+t.GetProperty("affinity").GetString()==mode &&
              t.GetProperty("defaultCache").GetBoolean()==cache &&
              t.GetProperty("defaultAffinity").GetBoolean()==affinity &&
              t.GetProperty("runningCache").Deserialize<bool?>()==runningCache &&
              t.GetProperty("runningAffinity").Deserialize<bool?>()==runningAffinity,
              $"Unexpected tuning for {project.Stations[i].Code}: {t}");
    }
    void Reload(bool host=false){
        helper.Dispose();
        if(host){VmHost.Active.Clear();VmHost.Started.Clear();}
        helper=new Engine();
        WaitStatus(s=>!s.GetProperty("autoStart").GetProperty("busy").GetBoolean());
    }
    // Il test precedente lascia la sola cache PXC attiva. Prova anche
    // un'AS senza disco, riserva TAP o profilo esplicito.
    Act(1,"reset");
    Expect(1,"default,default",true,false);
    Expect(4,"default,default",false,false);
    foreach(var bad in new string?[]{null,"","on","on,","off,invalid","unknown,on","on,off,on"})
        Check(!helper.Execute(Cmd(1,op,bad)).Ok,"Invalid station tuning accepted");
    var stale=Cmd(1,op,"on,on");
    Check(!helper.Execute(stale with {Number=1}).Ok,"Mixed family and station tuning accepted");
    Ok(helper.Execute(Cmd(1,op,"off,default"),remote:true));
    Check(!helper.Execute(stale).Ok,"Stale station tuning accepted");
    Act(4,op,"default,on");
    Check(Row(1,other).GetProperty("tuning").GetProperty("cache").GetString()=="default",
        "Tuning override affected a different project");
    var beforeDefaultChange=Cmd(1,"start");
    Ok(helper.Execute(Tune("pxcAffinity",1)));
    Check(!helper.Execute(beforeDefaultChange).Ok,"Stale start ignored changed family defaults");
    Ok(helper.Execute(Tune("pxg3Cache",1)));
    Reload();
    Expect(1,"off,default",true,true);
    Expect(2,"default,default",true,true);
    Expect(4,"default,on",true,false);
    var ids=new[]{1,2,4}.Select(i=>project.Stations[i].Id).ToArray();
    Check(Group("startAllProject",ids:ids).GetProperty("failed").GetInt32()==0,"Project startup failed");
    var pxc=Lease(1);
    var pxg=Lease(4);
    Check(pxc is {Cache256:false,CpuSlot:not null,SecondCpuSlot:null} &&
          Lease(2) is {Cache256:true,CpuSlot:not null} &&
          pxg is {Cache256:true,CpuSlot:not null,SecondCpuSlot:not null} && pxg.CpuSlot!=pxg.SecondCpuSlot,
          "Project startup did not combine overrides and family defaults");

    var sessions=Ok(helper.Execute(new("status",SimulationProject.Sessions))).GetProperty("stations");
    var recovery=sessions[0];
    Check(!recovery.GetProperty("canChangeTuning").GetBoolean() &&
          !helper.Execute(new(op,SimulationProject.Sessions,recovery.GetProperty("id").GetString(),
              Revision:recovery.GetProperty("revision").GetString(),Mode:"off,off")).Ok,
          "Recovery view changed station tuning");

    Act(1,"pause");
    Act(1,op,"default,off");
    Expect(1,"default,off",true,true,false,true);
    Act(1,"resume");
    Ok(helper.Execute(Cmd(4,op,"off,off"),remote:true));
    Act(4,"restart");
    Reload();
    Expect(1,"default,off",true,true,false,true);
    Expect(4,"off,off",true,false,true,true);
    Check(Lease(1)==pxc && Lease(4)==pxg,"Tuning changed an existing VM");

    Reload(host:true);
    Check(Lease(1) is {Cache256:true,CpuSlot:null} && Lease(2) is {Cache256:true,CpuSlot:not null} &&
          Lease(4) is {Cache256:false,CpuSlot:null,SecondCpuSlot:null},"Auto start ignored station tuning");
    Act(1,op,"default,default");
    Act(4,op,"default,default");
    Group("stopProject");
    Reload();
    Expect(1,"default,default",true,true);
    Expect(4,"default,default",true,false);
    Act(1,"start");
    Act(4,"start");
    Check(Lease(1) is {Cache256:true,CpuSlot:not null} &&
          Lease(4) is {Cache256:true,CpuSlot:null,SecondCpuSlot:null},"Family defaults not restored");
    Group("stopProject");
}

try {
    Profile(0,"default","siemens",false);
    Check(!helper.Execute(Cmd(0,"setStationProfile","pxc")).Ok,"Accepted missing pack");
    Pack("deployUnofficial");
    Profile(4,"pxg3","pxg3",false);
    Check(!helper.Execute(Cmd(4,"setStationProfile","siemens")).Ok,"Editable PXG3");
    Check(!helper.Execute(Cmd(0,"setStationProfile","invalid")).Ok,"Bad mode");
    var stale=Cmd(0,"setStationProfile","siemens");
    Ok(helper.Execute(Cmd(0,"setStationProfile","pxc"),remote:true));
    Check(!helper.Execute(stale).Ok,"Stale command accepted");
    Profile(0,"pxc","pxc",true);
    Check(Row(0,other).GetProperty("profile").GetString()=="siemens","Other project affected");
    Act(1,"setStationProfile","siemens");
    helper.Dispose();
    helper=new Engine();
    Profile(0,"pxc","pxc",true);
    Profile(1,"siemens","siemens",true);
    var start=Cmd(0,"start");
    using(var entered=new ManualResetEventSlim())
    using(var release=new ManualResetEventSlim()){
        BridgeControl.BeforeQuery=()=>{entered.Set();Check(release.Wait(5000),"Bridge timeout");};
        var task=Contended(start);
        try{
            Check(entered.Wait(5000),"Pending startup");
            Pack("removeUnofficial",false);
            Pack("setPxcProfile",false,"pxc");
        }finally{BridgeControl.BeforeQuery=null;release.Set();}
        Ok(task.GetAwaiter().GetResult());
    }
    Profile(0,"pxc","pxc",false);
    Check(VmHost.Started[project.StationKey(project.Stations[0])]=="pxc","Wrong lease profile");
    Check(PackBusy(),"PXC pack free during override");
    Check(!helper.Execute(Cmd(0,"setStationProfile","default")).Ok,"Changed active profile");
    Act(0,"pause");
    Pack("deployUnofficial",false);
    Pack("removeUnofficial",false);
    Pack("exportUnofficial");
    helper.Dispose();
    helper=new Engine();
    Profile(0,"pxc","pxc",false);
    Check(State(0)=="paused" && PackBusy(),"Lost active reservation");
    Ok(Contended(Cmd(0,"stop")).GetAwaiter().GetResult());
    Check(State(0)=="stopped","Stop after inventory contention failed");
    Pack("setPxcProfile",true,"pxc");
    Profile(2,"default","pxc",true);
    Act(1,"start");
    Check(!PackBusy() && Status().GetProperty("pxcBusy").GetBoolean(),"Siemens exception should only block global");
    Check(VmHost.Started[project.StationKey(project.Stations[1])]=="siemens","Wrong Siemens lease");
    Pack("setPxcProfile",false,"siemens");
    Pack("deployUnofficial");
    UnofficialPack.RejectRemoval=true;
    Pack("removeUnofficial",false);
    Profile(0,"pxc","pxc",true);
    UnofficialPack.RejectRemoval=false;
    Pack("removeUnofficial");
    Profile(0,"default","siemens",false);
    Profile(1,"siemens","siemens",false);
    Pack("deployUnofficial");
    Profile(0,"default","siemens",true);
    Act(1,"stop");
    Act(1,"setStationProfile","default");
    Profile(1,"default","siemens",true);
    Console.WriteLine("OK - Profile persistence, worker leases, pack interlocks, removal and project isolation.");

    Act(0,"setStationProfile","pxc");
    Ok(helper.Execute(new("autoStartSet",Mode:"delay",Number:0)));
    Ok(helper.Execute(new("autoStartSet",Mode:"on")));
    for(int i=0;i<4;i++)Act(i,"start");
    helper.Dispose();
    VmHost.Active.Clear();
    VmHost.Started.Clear();
    helper=new Engine();
    WaitStatus(s=>!s.GetProperty("autoStart").GetProperty("busy").GetBoolean());
    Check(VmHost.Started.Count==4 && VmHost.Started[project.StationKey(project.Stations[0])]=="pxc","Auto profile");
    Act(3,"pause");
    Check(Group("pauseProject").GetProperty("remembered").GetInt32()==3,"Wrong paused set");
    var pauseRevision=Status().GetProperty("projectControl").GetProperty("revision").GetString();
    var resume=Cmd(0,"resume");
    VmHost.Calls.Clear();
    Ok(helper.Execute(resume));
    Ok(helper.Execute(resume));
    Check(VmHost.Calls.Count==1 && VmHost.Calls.Single().Op=="resume","Repeated resume sent another VM command");
    Check(State(0)=="running","Paused VM did not resume");
    Act(0,"resume");
    var beforeStop=Cmd(1,"resume");
    Act(1,"stop");
    var stopped=Cmd(1,"resume");
    VmHost.Calls.Clear();
    Ok(helper.Execute(beforeStop));
    Ok(helper.Execute(stopped));
    Ok(helper.Execute(stopped));
    Check(VmHost.Calls.IsEmpty && State(1)=="stopped","Resume on a stopped VM was not a no-op");
    var result=Group("resumeProject",pauseRevision,expectedResumes:1);
    Check(result.GetProperty("total").GetInt32()==3 && result.GetProperty("failed").GetInt32()==0 &&
          result.GetProperty("skipped").GetInt32()==2 && State(0)=="running" && State(1)=="stopped" &&
          State(2)=="running" && State(3)=="paused","Unexpected resume");
    Group("pauseProject");
    Act(0,"stop");
    Act(0,"start");
    Act(0,"pause");
    result=Group("resumeProject",expectedResumes:1);
    Check(result.GetProperty("skipped").GetInt32()==1 && State(0)=="paused","Resumed replacement session");
    Act(0,"resume");
    Check(Group("pauseProject").GetProperty("remembered").GetInt32()==2,"Wrong set before failure");
    VmHost.FailResume=project.StationKey(project.Stations[0]);
    try { result=Group("resumeProject",expectedResumes:2); }
    finally { VmHost.FailResume=null; }
    Check(result.GetProperty("failed").GetInt32()==1 && result.GetProperty("skipped").GetInt32()==0 &&
        result.GetProperty("remembered").GetInt32()==0 && !result.GetProperty("canResume").GetBoolean() &&
        State(0)=="paused" && State(2)=="running","Resume error was lost, retried or blocked another AS");
    CheckResumeDispatch();
    Console.WriteLine("OK - Idempotent resume, no extra VM scan, failed command reporting and consumed pause set.");
    Group("restartProject");
    Check(State(3)=="paused" && State(0)=="paused" && State(2)=="running","Restarted paused station");
    var stoppedGroup=Group("stopProject");
    Check(VmHost.Active.Count==0,"Active after project stop");
    Console.WriteLine("OK - Automatic startup, project pause/resume, manual commands and replacement sessions.");

    CheckStartDispatch();
    var ids=project.Stations.Select(s=>s.Id).ToArray();
    Check(stoppedGroup.GetProperty("stopped").GetInt32()==3 &&
        stoppedGroup.GetProperty("startableIds").Deserialize<string[]>()!.Order().SequenceEqual(ids.Take(4).Order()) &&
        !Status(other).GetProperty("projectControl").GetProperty("canStart").GetBoolean(),
        "Wrong stop set, project or unavailable PXG3 included");
    Act(0,"start");
    Act(0,"pause");
    Act(2,"start");
    var restored=Group("startProject");
    Check(restored.GetProperty("failed").GetInt32()==0 && !restored.GetProperty("canStart").GetBoolean() &&
        VmHost.Calls.Where(c=>c.Op=="start").Select(c=>c.Id).SequenceEqual([project.StationKey(project.Stations[3])]) &&
        State(0)=="paused" && State(1)=="stopped" && State(2)=="running" && State(3)=="running",
        "Started a manually stopped VM, replaced a live session or missed the paused VM");
    var selected=Group("startAllProject",ids:[ids[1]]);
    Check(!selected.GetProperty("canStartAll").GetBoolean() && State(1)=="running" && State(4)=="stopped",
        "Wrong selection or unavailable PXG3 counted");
    Group("stopProject");
    helper.Dispose();
    helper=new Engine();
    var fresh=Status().GetProperty("projectControl");
    Check(!fresh.GetProperty("canStart").GetBoolean() && fresh.GetProperty("canStartAll").GetBoolean() &&
        fresh.GetProperty("stopped").GetInt32()==0 && VmHost.Active.IsEmpty,"Remembered stop survived Helper restart");
    VmHost.Started.Clear();
    var subset=Group("startAllProject",ids:[ids[0],ids[3]]);
    Check(subset.GetProperty("failed").GetInt32()==0 && VmHost.Started.Count==2 &&
        VmHost.Started[project.StationKey(project.Stations[0])]=="pxc" &&
        VmHost.Started[project.StationKey(project.Stations[3])]=="siemens" &&
        State(1)=="stopped" && State(2)=="stopped","Wrong Linux selection or per-station profile");
    Group("stopProject");
    Console.WriteLine("OK - Project start, partial stops, retries, selection, delay and volatile state.");
    CheckQemuTuning();
    Console.WriteLine("OK - QEMU settings, PXC and PXG3 leases, persistence, CPU allocation and reuse.");
    CheckFinDuration();
    Console.WriteLine("OK - FIN duration, legacy leases, station override, pending changes and persistence.");
    CheckStationTuning();
    Console.WriteLine("OK - Per-station tuning, partial overrides, active sessions, auto start and inheritance.");
} finally {
    helper.Dispose();
    Directory.Delete(Local.Root,true);
}
