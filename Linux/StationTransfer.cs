namespace AbtSim;

internal sealed partial class Engine
{
    // Execute riserva le chiavi della AS e protegge le impostazioni del
    // simulatore fino al commit. Le altre stazioni restano utilizzabili.
    void TransferDisk(Request req,string file,string id,Slot slot,Station station,SimulationProject project)
    {
        Local.Require(slot.Lease==null && project.Id!=SimulationProject.Sessions && !project.Version.StartsWith("5."),
            "Selezionare una AS ferma nel progetto originale.");
        string model=station.Model.ToUpperInvariant();
        var (archiveId,size)=Outside(()=>{
            Local.Require(models.Contains(model,StringComparer.Ordinal) &&
                RuntimeStore.Models().Contains(model,StringComparer.Ordinal),
                "Il modello non è disponibile nel simulatore installato.");
            string kernel=Local.FileHash(RuntimeStore.Kernel);
            Local.Require(Local.FileHash(RuntimeStore.BaseDisk)==imageId && Local.Hash(imageId+"/"+kernel)==firmware,
                "La base o il kernel sono cambiati. Verificare il simulatore.");
            // Windows calcola l'impronta per modello. Il registro Linux esistente
            // conserva invece base/kernel e modello separati.
            using var basis=File.OpenRead(RuntimeStore.BaseDisk);
            long length=ModelCatalog.ArchiveBaseSize(basis);
            Local.Require(length>0,"Base del simulatore non valida.");
            return (Local.Hash(imageId+"|"+kernel+"|"+model),length);
        });
        string? moveFrom=null;
        if(req.Op=="import"){
            Local.Require(new FileInfo(file).LinkTarget==null,"Scegliere un archivio AS valido.");
            // Una preferenza salvata prima del primo disco non vincola il MAC.
            // Spostarla solo dopo la verifica dell'archivio, nello stesso commit.
            if(slot is { Pin:null, Firmware:null, ProfileMode:null, DiskRoot:null, Restore:null } && !File.Exists(Disk(id))){
                string target=Outside(()=>StationArchive.ImportKey(file,project,station,id,size));
                if(target!=id){
                    Local.Require(operations.ContainsKey(target) && !slots.ContainsKey(target) && !active.ContainsKey(target),
                        "L’identità della AS precedente è già in uso.");
                    if(slots.ContainsKey(id))moveFrom=id;
                    id=target;
                }
            }
        }
        string path=Disk(id);
        var directory=Path.GetDirectoryName(path)!;
        // Il riferimento resta associato alla cartella del disco anche
        // durante i successivi spostamenti della cartella dati dell'Helper.
        // QEMU usa sempre il nodo esplicito, della stessa impronta, in sola lettura.
        var diskBase=Path.Combine(Path.GetDirectoryName(directory)!,"Runtime","VirtualDevice",Path.GetFileName(RuntimeStore.BaseDisk));
        Local.Require(new DirectoryInfo(directory).LinkTarget==null && new FileInfo(path).LinkTarget==null,
            "Il disco deve essere un file locale della AS.");
        bool exists=File.Exists(path);
        if(req.Op=="export"){
            Local.Require(exists && slot.Firmware==firmware && string.Equals(model,slot.Model,StringComparison.OrdinalIgnoreCase),
                "Disco o modello non compatibile con il simulatore installato.");
            Outside(()=>{
                using var disk=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None);
                var header=ModelCatalog.ExportHeader(disk,size,diskBase);
                StationArchive.SaveLayer(file,project.Name,station.Code,id,model,archiveId,disk,size,header,overwrite:false);
            });
            return;
        }

        Local.Require(key.Length!=0,keyIssue??"Chiave della base mancante.");
        Local.Require(!exists || slot.Firmware!=null,"Il disco esistente non appartiene al registro della AS.");
        Local.Require(!exists || req.Force,"Confermare la sostituzione del disco esistente della AS.");
        string copy=path+"."+NewRevision()+".import";
        try {
            Outside(()=>{
                StationArchive.RestoreLayer(file,id,model,copy,size,archiveId,disk=>ModelCatalog.ImportHeader(disk,diskBase));
                Vm.CheckArchive(copy,model,SimulationProject.VmMac(id),key);
            });
            // Il file temporaneo è accanto al disco finale, anche se l'archivio
            // ricevuto si trova su un altro volume. Il pin della TAP è invariato.
            CommitLayer(copy,path,exists,()=>Save(id,slot with {
                Code=station.Code,Project=project.Name,Model=model,Firmware=firmware,Restore=null
            },moveFrom));
        } finally { File.Delete(copy); }
        bacnet.Forget(id);
    }

    internal static void CommitLayer(string copy,string path,bool replace,Action save)
    {
        string previous=path+"."+NewRevision()+".previous";
        using var locked=replace?File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None):null;
        if(replace)File.Replace(copy,path,previous);
        else File.Move(copy,path);
        try { save(); }
        catch {
            if(replace)File.Move(previous,path,overwrite:true);
            else File.Delete(path);
            throw;
        }
        if(replace){
            try { File.Delete(previous); }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
                throw new OperatorError("Importazione riuscita. Non è stato possibile rimuovere la copia del disco precedente.");
            }
        }
    }
}
