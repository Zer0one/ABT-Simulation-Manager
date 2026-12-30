namespace AbtSim;

// La prenotazione viene scritta prima di contattare systemd. Il PID serve
// soltanto alla GUI. Per comandare QEMU servono sia l'ID sia il token di avvio.
internal sealed record VmLease(int Tap, string Token, Station Station, bool Creating, string? Bridge=null, string? Profile=null,
    bool Cache256=false, int? CpuSlot=null, int? SecondCpuSlot=null, bool FinCache=false,
    int FinCacheMinutes=2); // Le prenotazioni precedenti hanno il modulo da 120 secondi.

internal sealed class VmControl(string id, VmLease lease)
{
    internal const int Protocol=1;
    internal int Tap=>lease.Tap;
    internal Station Station=>lease.Station;
    internal bool Creating=>lease.Creating;
    internal string State { get; private set; }="fault";
    internal int? Pid { get; private set; }
    internal bool ForceStop { get; private set; }
    internal string? Issue { get; private set; }="In attesa del processo della AS.";

    // Un timeout, una risposta incompleta o un'identità diversa non autorizzano
    // il rilascio del disco e della TAP. Solo uno stato fermo confermato lo fa.
    bool Accept(VmReply reply)
    {
        if(!reply.Ok || reply.Protocol!=Protocol)return false;
        if(reply.State=="stopped"){
            if(reply.Pid!=0 || reply.Token!=null || reply.Id!=null)return false;
            Pid=null;
        }else{
            if(reply.Token!=lease.Token || reply.Id!=id || reply.Pid<=0 ||
                reply.State is not ("running" or "paused" or "fault"))return false;
            Pid=reply.Pid;
        }
        State=reply.State;
        ForceStop=reply.ForceStop && State!="stopped";
        Issue=null;
        return true;
    }

    internal void Refresh()
    {
        try {
            if(Accept(VmHost.Call(Tap,new("status",lease.Token,id))))return;
        }catch(Exception e) when(e is IOException or OperatorError or TimeoutException or OperationCanceledException
            or System.Net.Sockets.SocketException or System.Text.Json.JsonException or UnauthorizedAccessException){ }
        State="fault";
        ForceStop=false;
        Issue="Controllo AS non raggiungibile. Disco e TAP restano riservati.";
    }

    internal void Act(string op,string? model=null,string? key=null)
    {
        var answer=VmHost.Call(Tap,new(op,lease.Token,id,model,key));
        if(!Accept(answer))throw new OperatorError(answer.Error??"Il processo della AS non ha confermato il comando.");
        Local.Require(op switch {
            "stop" or "forceStop"=>State=="stopped",
            "pause"=>State=="paused",
            "resume"=>State is "running" or "stopped",
            "start" or "restart"=>State=="running",
            _=>false
        },"Stato inatteso della AS. Verificare la VM prima di riprovare.");
    }
}
