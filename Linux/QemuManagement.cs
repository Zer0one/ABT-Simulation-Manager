namespace AbtSim;

internal sealed partial class Engine
{
    bool qemuBusy;
    string qemuRevision=NewRevision();
    QemuChoice[] qemuOptions=[];
    Task<QemuChoice[]>? qemuScan;
    long qemuExpires;

    static bool IsQemuCommand(string op)=>op is "qemuInstall" or "qemuRemove" or "qemuTune";

    void LoadQemu()
    {
        qemuOptions=QemuPackages.Read();
        qemuExpires=Environment.TickCount64+60000;
    }

    // Rileva anche i cambiamenti effettuati dalla shell senza bloccare il polling.
    void RefreshQemu()
    {
        if(qemuBusy)return;
        if(qemuScan is {IsCompleted:true}){
            if(qemuScan.IsCompletedSuccessfully && !qemuOptions.SequenceEqual(qemuScan.Result)){
                qemuOptions=qemuScan.Result;
                qemuRevision=NewRevision();
            }
            qemuExpires=Environment.TickCount64+60000;
            qemuScan=null;
        }
        if(qemuScan==null && Environment.TickCount64>=qemuExpires)
            qemuScan=Task.Run(QemuPackages.Read);
    }

    string? QemuIssue()
    {
        if(qemuBusy)return "Operazione APT in corso.";
        var installed=qemuOptions.FirstOrDefault(c=>c.Installed);
        return installed==null?"QEMU ARM assente. Installarla nella scheda QEMU dell’Helper.":installed.Reason;
    }

    object QemuInfo()
    {
        var selected=qemuOptions.FirstOrDefault(c=>c.Installed)?.Id;
        var options=active.Count==0 ? qemuOptions :
            qemuOptions.Select(c=>c with {Removable=false,Installable=false}).ToArray();
        string? packageVersion=models.Length>0?RuntimeStore.QemuVersion:null;
        return new {selected,options,issue=QemuIssue(),busy=qemuBusy,
            revision=qemuRevision,packageVersion,tuning=TuningInfo(),
            recommendedId=selected==null?QemuMatch.Suggest(packageVersion,options,null):null};
    }

    object ChangeQemu(Request req)
    {
        CheckIdle();
        Local.Require(slots.Values.All(s=>s.Lease==null),"Controllare le sessioni delle AS.");
        RefreshQemu();
        Local.Require(req.Revision==qemuRevision,"Elenco QEMU cambiato. Aggiornare la vista.");
        bool install=req.Op=="qemuInstall";
        var item=qemuOptions.SingleOrDefault(x=>x.Id==req.DeviceId);
        Local.Require(item!=null && (install ? item.Installable : item.Removable),
            "Operazione QEMU non disponibile. Controllare versione e AS in uso.");
        qemuBusy=true;
        qemuScan=null;
        try{
            Outside(()=>QemuPackages.Change(install,item!.Id));
        }finally{
            try{qemuOptions=Outside(QemuPackages.Read);}
            finally{
                qemuBusy=false;
                qemuRevision=NewRevision();
                qemuExpires=Environment.TickCount64+60000;
                Monitor.PulseAll(gate);
            }
        }
        if(install && QemuIssue() is string error)
            throw new OperatorError("Verifica dopo l’installazione. "+error);
        return new {qemu=QemuInfo()};
    }
}
