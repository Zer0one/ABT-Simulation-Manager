namespace AbtSim;

internal sealed partial class Engine
{
    sealed record Tuning(bool PxcCache=false, bool PxcAffinity=false, bool Pxg3Cache=false, bool Pxg3Affinity=false);
    static string TuningFile => Path.Combine(Local.Root,"qemu-tuning.json");
    Tuning tuning=new();
    string tuningRevision=NewRevision();

    void LoadTuning() => tuning=PrivateSettings.Load<Tuning>(TuningFile) ?? new();
    object TuningInfo() => new {tuning.PxcCache,tuning.PxcAffinity,tuning.Pxg3Cache,tuning.Pxg3Affinity,revision=tuningRevision};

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
            "pxg3Affinity" => tuning with {Pxg3Affinity=value},
            _ => throw new OperatorError("Ottimizzazione QEMU non disponibile.")
        };
        if(next!=tuning){
            PrivateSettings.Save(TuningFile,next);
            tuning=next;
            tuningRevision=NewRevision();
        }
        return new {tuning=TuningInfo()};
    }

    // Chiamato sotto gate insieme alla prenotazione della TAP. Le due famiglie
    // condividono le CPU disponibili, comprese le prenotazioni delle VM in pausa.
    (int? First,int? Second) NextCpuSlots(bool extra)
    {
        if(!(extra ? tuning.Pxg3Affinity : tuning.PxcAffinity))return (null,null);
        int count=CpuAffinity.Capacity;
        Local.Require(!extra || count>=2,"Servono due CPU disponibili. Disattiva l’affinità PXG3 nella scheda QEMU.");
        var usage=new int[count];
        foreach(var slot in slots.Values){
            // Le sessioni 0.1.27 possono usare indici superiori al numero di CPU.
            if(slot.Lease?.CpuSlot is >=0 and int first)usage[first%count]++;
            if(slot.Lease?.SecondCpuSlot is >=0 and int second)usage[second%count]++;
        }
        var selected=Enumerable.Range(0,count).OrderBy(i=>usage[i]).Take(extra?2:1).ToArray();
        return (selected[0],extra?selected[1]:null);
    }
}
