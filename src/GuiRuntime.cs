namespace AbtSim;

// Tutti i selettori si aprono sul PC della GUI. Solo il percorso scelto
// nella finestra nativa arriva attraverso la pipe locale all’Helper.
internal static class GuiRuntime
{
    const string Title="ABT Simulation Manager";
    internal static T ArchiveDialog<T>(Func<Form,T> action)
    {
        T result=default!;
        Exception? error=null;
        var thread=new Thread(()=>{
            try{
                using var owner=new Form{ShowInTaskbar=false,Size=new Size(2,2),Opacity=0,TopMost=true};
                owner.Show();result=action(owner);
            }catch(Exception e){error=e;}
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();thread.Join();
        if(error!=null)throw new OperatorError("Impossibile aprire la finestra nella GUI locale.");
        return result;
    }

    internal static async Task<Answer> Run(bool export,Func<Request,Task<Answer>> local,bool unofficial=false,string? family=null)
    {
        if(!export&&!unofficial){
            Local.Require(!File.Exists(Path.Combine(Local.OriginalSiemens,"virtualdevice-image.qcow2")),
                "Sul PC è già presente la base Siemens. L’installazione originale resta invariata.");
        }
        var file=ArchiveDialog(owner=>{
            using FileDialog dlg=export
                ?new SaveFileDialog{FileName=$"Simulatore_ABT_{DateTime.Now:yyyyMMdd_HHmmss}.abtruntime",OverwritePrompt=false}
                :new OpenFileDialog{CheckFileExists=true,Multiselect=false};
            dlg.Title=export?"Esporta il simulatore in un nuovo file":"Importa il simulatore su questo PC";
            if(unofficial){
                dlg.Title=export?$"Esporta Unofficial Pack {family}":"Importa Unofficial Pack";
                if(export)dlg.FileName=$"Unofficial_Pack_{family}_{DateTime.Now:yyyyMMdd_HHmmss}.abtruntime";
            }
            dlg.DefaultExt="abtruntime";dlg.Filter="Simulatore ABT (*.abtruntime)|*.abtruntime";
            dlg.RestoreDirectory=true;dlg.AddExtension=true;
            if(dlg.ShowDialog(owner)!=DialogResult.OK)return null;
            if(!export && MessageBox.Show(owner,unofficial?
                $"Importare il firmware sperimentale da «{dlg.FileName}»? Un pack della stessa tipologia verrà aggiornato. Procedi solo se conosci la provenienza del pacchetto.":
                $"Il pacchetto contiene eseguibili. Procedi solo se conosci e ritieni attendibile la provenienza del file.\n\nImportare «{dlg.FileName}» per questo utente?",
                "Importa simulatore",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return null;
            return dlg.FileName;
        });
        if(file==null)return new(true,new{message="Operazione annullata."});
        if(unofficial)return await local(new(export?"exportUnofficial":"deployUnofficial",Mode:export?family:null,Value:file));
        if(export){
            var result=await local(new("exportRuntime",Value:file));
            return result.Ok?new(true,new{message="Pacchetto esportato."}):result;
        }
        var imported=await local(new("deployRuntime",Value:file));
        if(!imported.Ok)return imported;
        const string ready="Simulatore importato. Configura la chiave su questo PC e verifica Npcap prima di avviare le AS.";
        ArchiveDialog(owner=>MessageBox.Show(owner,ready,Title,MessageBoxButtons.OK,MessageBoxIcon.Information));
        return new(true,new{message=ready});
    }
}
