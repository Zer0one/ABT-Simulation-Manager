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

    (bool Cache,bool Affinity) FamilyTuning(bool extra) =>
        extra ? (tuning.Pxg3Cache,tuning.Pxg3Affinity) : (tuning.PxcCache,tuning.PxcAffinity);

    static string Choice(bool? value) => value switch {true=>"on", false=>"off", null=>"default"};

    static bool? Override(string choice) => choice switch {
        "default"=>null, "on"=>true, "off"=>false,
        _=>throw new OperatorError("Ottimizzazione della AS non valida.")
    };

    object StationTuning(Slot? slot,bool extra)
    {
        var defaults=FamilyTuning(extra);
        return new {
            cache=Choice(slot?.CacheOverride),affinity=Choice(slot?.AffinityOverride),
            defaultCache=defaults.Cache,defaultAffinity=defaults.Affinity,
            runningCache=slot?.Lease?.Cache256,
            runningAffinity=slot?.Lease is { } lease ? lease.CpuSlot.HasValue : (bool?)null
        };
    }

    bool CanTuneStation(SimulationProject project,Station station,Slot? slot) =>
        project.Id!=SimulationProject.Sessions && !project.Version.StartsWith("5.") &&
        (station.Model.StartsWith("PXC",StringComparison.OrdinalIgnoreCase) || UnofficialPack.IsCustom(station.Model)) &&
        (slot?.Firmware==null || string.Equals(slot.Model,station.Model,StringComparison.OrdinalIgnoreCase)) &&
        !qemuBusy && !ChangingPack(project.StationKey(station,slots.ContainsKey),station.Model);

    // Le due preferenze riguardano il prossimo processo. La prenotazione in
    // uso, comprese le CPU della VM in pausa, resta invariata fino a Ferma.
    void SetStationTuning(Request req,SimulationProject project,Station station,string id,Slot slot)
    {
        Local.Require(CanTuneStation(project,station,slot),
            "Ottimizzazioni non modificabili per questa AS.");
        if(req.Number!=null || req.Mode is not {Length: <=15} mode || mode.Split(',') is not [var cache,var affinity])
            throw new OperatorError("Specificare cache e affinità della AS.");
        var next=slot with {
            Model=slot.Firmware==null?station.Model:slot.Model,
            CacheOverride=Override(cache),AffinityOverride=Override(affinity)
        };
        if(next!=slot)Save(id,next);
    }

    // Chiamato sotto gate insieme alla prenotazione della TAP. Le due famiglie
    // condividono le CPU disponibili, comprese le prenotazioni delle VM in pausa.
    (int? First,int? Second) NextCpuSlots(bool extra,bool affinity)
    {
        if(!affinity)return (null,null);
        int count=CpuAffinity.Capacity;
        Local.Require(!extra || count>=2,"Servono due CPU disponibili. Disattiva l’affinità per questo PXG3.");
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
