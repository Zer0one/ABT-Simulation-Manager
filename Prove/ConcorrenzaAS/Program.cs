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

var initial=Success(manager.AcceptRemote(status)).GetProperty("stations");
Check(Pid(initial[0])==null,"Stopped VM exposes a PID");
var first=Cmd(initial,0,"start");
var second=Cmd(initial,1,"start");
During(first,"disk",()=>{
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
    Success(manager.AcceptRemote(second));
    rows=Rows();
    Check(Tap(rows[1])==2&&Text(rows[1],"state")=="running","Concurrent start failed");
});
Check(Tap(Rows()[0])==1&&Tap(Rows()[1])==2,"Lost reservation");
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
