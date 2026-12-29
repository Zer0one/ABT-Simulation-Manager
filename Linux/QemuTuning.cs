namespace AbtSim;

internal sealed partial class Engine
{
    sealed record Tuning(bool PxcCache=false, bool PxcAffinity=false, bool Pxg3Cache=false);
    static string TuningFile => Path.Combine(Local.Root,"qemu-tuning.json");
    Tuning tuning=new();
    string tuningRevision=NewRevision();

    void LoadTuning() => tuning=PrivateSettings.Load<Tuning>(TuningFile) ?? new();
    object TuningInfo() => new {tuning.PxcCache,tuning.PxcAffinity,tuning.Pxg3Cache,revision=tuningRevision};

    object TuneQemu(Request req)
    {
        Local.Require(!qemuBusy,"Operazione APT in corso.");
        Local.Require(req.Revision==tuningRevision,"Ottimizzazioni QEMU cambiate. Aggiorna la vista.");
        Local.Require(req.Number is 0 or 1,"Selezione non valida.");
        bool value=req.Number==1;
        var next=req.Mode switch {
            "pxcCache" => tuning with {PxcCache=value},
            "pxcAffinity" => tuning with {PxcAffinity=value},
            "pxg3Cache" => tuning with {Pxg3Cache=value},
            _ => throw new OperatorError("Ottimizzazione QEMU non disponibile.")
        };
        if(next!=tuning){
            PrivateSettings.Save(TuningFile,next);
            tuning=next;
            tuningRevision=NewRevision();
        }
        return new {tuning=TuningInfo()};
    }

    // Chiamato sotto gate insieme alla prenotazione della TAP. Anche le PXC in
    // avvio, in pausa o riagganciate dopo un aggiornamento occupano uno slot.
    int? NextCpuSlot(bool extra)
    {
        if(extra || !tuning.PxcAffinity)return null;
        var used=slots.Values.Select(s=>s.Lease?.CpuSlot).ToHashSet();
        int index=0;
        while(used.Contains(index))index++;
        return index;
    }
}
