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
JsonElement Group(string op){
    var rev=Status().GetProperty("projectControl").GetProperty("revision").GetString();
    Ok(helper.Execute(new(op,project.Id,Revision:rev,Snapshot:project)));
    return WaitStatus(s=>s.GetProperty("projectControl").GetProperty("operation").ValueKind==JsonValueKind.Null)
        .GetProperty("projectControl");
}
JsonElement WaitStatus(Func<JsonElement,bool> ready){
    for(int i=0;i<200;i++){
        var status=Status();
        if(ready(status))return status;
        Thread.Sleep(10);
    }
    throw new TimeoutException("Timed out waiting for operation");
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
        var task=Task.Run(()=>helper.Execute(start));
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
    Act(0,"stop");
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
    Act(0,"resume");
    Act(1,"stop");
    var result=Group("resumeProject");
    Check(result.GetProperty("skipped").GetInt32()==2 && State(0)=="running" && State(1)=="stopped" &&
          State(2)=="running" && State(3)=="paused","Unexpected resume");
    Group("pauseProject");
    Act(0,"stop");
    Act(0,"start");
    Act(0,"pause");
    Group("resumeProject");
    Check(State(0)=="paused","Resumed replacement session");
    Group("restartProject");
    Check(State(3)=="paused" && State(0)=="paused" && State(2)=="running","Restarted paused station");
    Group("stopProject");
    Check(VmHost.Active.Count==0,"Active after project stop");
    Console.WriteLine("OK - Automatic startup, project pause/resume, manual commands and replacement sessions.");
} finally {
    helper.Dispose();
    Directory.Delete(Local.Root,true);
}
