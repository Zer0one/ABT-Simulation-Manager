using System.IO.Pipes;
using System.Reflection;
using System.Threading;

namespace AbtSim;
internal sealed class Tray:ApplicationContext, IArchiveDialogs
{
    readonly Control dispatcher=new();
    readonly CancellationTokenSource ending=new();
    readonly NotifyIcon icon;
    readonly Icon artwork;
    readonly Manager manager;
    readonly System.Windows.Forms.Timer heartbeat=new(){Interval=2200};
    volatile bool closing;
    bool disposed;
    readonly bool readOnly;
    readonly ToolStripMenuItem currentIp=new("IP · —"){Enabled=false};
    readonly HelperAccess? access;
    readonly GuiControl gui=new();
    readonly ToolStripMenuItem guiLabel=new(){Enabled=false};
    readonly ToolStripMenuItem guiToggle=new();
    readonly ToolStripMenuItem openWeb=new("Apri WebApp");
    readonly ToolStripMenuItem closeBoth=new("Chiudi GUI e Helper");
    readonly ToolStripMenuItem closeHelper=new("Chiudi Helper");
    GuiControl.Status guiState=GuiControl.Status.Unknown;
    bool changingGui, checkingGui;
    int guiRevision;
    const string Title="ABT Simulation Manager";
    public Tray(bool test){
        readOnly=test;
        _=dispatcher.Handle;
        manager=new Manager(test,this);
        var menu=new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]{guiLabel,openWeb,guiToggle,
            new ToolStripSeparator(),currentIp,
            new ToolStripSeparator(),closeHelper,closeBoth});
        if(!test)access=new HelperAccess(req=>closing||disposed?new Answer(false,null,"Helper in chiusura.",409):manager.AcceptRemote(req),manager.ClearRemote);
        menu.Opening+=(_,_)=>{currentIp.Text="IP · "+(access?.DisplayIp()??"—");RefreshGui(true);};
        openWeb.Click+=(_,_)=>ChangeGui(false);
        guiToggle.Click+=(_,_)=>ChangeGui(guiState.Active);
        closeHelper.Click+=(_,_)=>CloseRequested();
        closeBoth.Click+=(_,_)=>CloseManager(true);
        using var img=Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico")!;
        artwork=new Icon(img,32,32);
        icon=new NotifyIcon{Icon=artwork,Text=manager.Tooltip,ContextMenuStrip=menu,Visible=true};
        icon.DoubleClick+=(_,_)=>ChangeGui(false);
        ShowGuiState();
        RefreshGui();
        heartbeat.Tick+=(_,_)=>{
            ShowGuiState();
            RefreshGui();
            if(!ending.IsCancellationRequested)_=Task.Run(manager.Refresh);
        };
        heartbeat.Start();
        if(!test)_=manager.RecoverAtStartup(()=>closing);
        _=Task.Run(manager.Refresh);
        _=Task.Run(Listen);
        if(test){
            Console.WriteLine("HELPER_READY");
            _=Task.Run(async()=>{
                await Task.WhenAny(Task.Run(()=>Console.ReadLine()),Task.Delay(90000));
                if(!ending.IsCancellationRequested)dispatcher.BeginInvoke(ExitThread);
            });
        }
    }
    void ShowGuiState(){
        bool ready=!readOnly&&!closing&&!changingGui;
        string state=readOnly?"di prova":changingGui?"in aggiornamento":
            guiState.Stopping?"in chiusura":guiState.Active?"attiva":guiState.Pid==0?"ferma":"in verifica";
        guiLabel.Text="GUI "+state+(guiState.Active&&!changingGui?" · PID "+guiState.Pid:"");
        guiToggle.Text=guiState.Active?"Ferma GUI":"Avvia GUI";
        openWeb.Enabled=guiToggle.Enabled=ready&&(guiState.Pid==0||guiState.Active);
        closeBoth.Enabled=ready&&guiState.Active;
        closeHelper.Enabled=!closing&&!changingGui;
        var lines=manager.Tooltip.Split('\n',3);
        var text=lines.Length==3 ? $"{lines[0]}\nGUI {state}"+
            (guiState.Active?" · "+lines[1]:"")+"\n"+lines[2] : manager.Tooltip;
        icon.Text=text.Length>126?text[..126]:text;
    }

    async void RefreshGui(bool verify=false){
        if(readOnly||disposed||closing||checkingGui||changingGui)return;
        checkingGui=true;
        var rev=guiRevision;
        var before=verify?null:guiState;
        try{
            var value=await Task.Run(()=>gui.Inspect(before));
            if(!disposed&&!closing&&rev==guiRevision){guiState=value;ShowGuiState();}
        }finally{checkingGui=false;}
    }

    static void GuiError(Exception e){
        string message=e switch{
            OperatorError => e.Message,
            FileNotFoundException => "ABTSimGui.exe non trovato nella cartella dell’Helper.",
            TimeoutException => "GUI senza risposta. Verificarne lo stato prima di riprovare.",
            _ => "Impossibile controllare la GUI. Verificare che gli eseguibili siano della stessa versione."
        };
        MessageBox.Show(message,Title,MessageBoxButtons.OK,MessageBoxIcon.Warning);
    }

    async void ChangeGui(bool stop){
        if(disposed||readOnly||closing||changingGui)return;
        changingGui=true;guiRevision++;
        var target=guiState;
        ShowGuiState();
        try{
            await Task.Run(()=>stop?gui.Stop(target):gui.OpenOrStart());
            if(stop)guiState=GuiControl.Status.Off;
        }catch(Exception e){if(!disposed)GuiError(e);}
        finally{
            changingGui=false;
            if(!disposed){ShowGuiState();RefreshGui(true);}
        }
    }

    T ArchiveDialog<T>(Func<Form,T> action) => (T)dispatcher.Invoke(new Func<T>(()=>{
        using var owner=new Form{ShowInTaskbar=false,Size=new Size(2,2),Opacity=0,TopMost=true};
        owner.Show();
        return action(owner);
    }))!;

    string? IArchiveDialogs.Choose(bool export,string code) => ArchiveDialog(owner=>{
        var safe=new string(code.Where(c=>!Path.GetInvalidFileNameChars().Contains(c)).Take(80).ToArray());
        using FileDialog dialog=export
            ? new SaveFileDialog {OverwritePrompt=true,FileName=$"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.abtsim"}
            : new OpenFileDialog {CheckFileExists=true,Multiselect=false};
        dialog.Title=(export?"Esporta disco di ":"Importa disco per ")+code;
        dialog.Filter="Simulazione AS (*.abtsim)|*.abtsim";
        dialog.DefaultExt="abtsim";
        dialog.AddExtension=true;
        dialog.RestoreDirectory=true;
        return dialog.ShowDialog(owner)==DialogResult.OK ? dialog.FileName : null;
    });

    bool IArchiveDialogs.Confirm(string project,string code,DateTimeOffset saved,bool replace) =>
        ArchiveDialog(owner=>MessageBox.Show(owner,
            $"{project}\n{code} · Archivio del {saved.ToLocalTime():dd/MM/yyyy HH:mm}\n\n"+
            (replace?"Il disco attuale verrà sostituito. Le modifiche successive all’esportazione andranno perse.\n\n":"")+
            "La AS resterà ferma e manterrà l’associazione TAP. Usa solo archivi di provenienza sicura.\n\nImportare il disco?",
            "Importa simulazione", MessageBoxButtons.YesNo,
            replace?MessageBoxIcon.Warning:MessageBoxIcon.Question, MessageBoxDefaultButton.Button2)==DialogResult.Yes);

    async Task Listen(){
        while(!ending.IsCancellationRequested){
            NamedPipeServerStream? s=null;
            try{
                s=Channels.Server(Channels.Main);
                await s.WaitForConnectionAsync(ending.Token);
                var accepted=s;
                s=null;
                _=Task.Run(()=>Channels.Serve<Request>(accepted,Channels.GuiExe,request=>
                    closing?new Answer(false,null,"Chiusura in corso.",409):
                    readOnly&&request.Op is not ("status" or "keyGet")?new Answer(false,null,"Prova di sola lettura.",403):
                    request.Op=="helperFolder"?access!.ChangeFolder(()=>manager.Accept(request)):
                    request.Op is "accessInfo" or "accessSet" or "accessCode"?access!.Execute(request):manager.Accept(request)));
            }catch(OperationCanceledException){return;}
            catch{await Task.Delay(500);}
            finally{s?.Dispose();}
        }
    }
    void CloseRequested()=>CloseManager(false);
    async void CloseManager(bool both){
        if(closing||changingGui||both&&(readOnly||!guiState.Active))return;
        var target=guiState;
        closing=true;
        string[]? active;
        try{active=await Task.Run(manager.Running);}
        catch{closing=false;MessageBox.Show("Inventario non disponibile. Riprova dopo l’aggiornamento.",Title);return;}
        if(disposed)return;
        if(active==null){
            closing=false;MessageBox.Show("Operazione in corso. Riprovare al termine.",Title);return;
        }
        string question=both?"Chiudere la GUI e l’Helper?":"Chiudere l’Helper lasciando aperta l’eventuale GUI?";
        if(active.Length!=0 && MessageBox.Show("Le seguenti VM resteranno attive.\n\n"+
           string.Join("\n",active)+"\n\n"+question,Title,MessageBoxButtons.OKCancel,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.OK){
            closing=false;ShowGuiState();return;
        }
        if(both){
            try{await Task.Run(()=>gui.Stop(target));}
            catch(Exception e){
                closing=false;
                if(!disposed){GuiError(e);RefreshGui(true);}
                return;
            }
        }
        if(!disposed)ExitThread();
    }
    protected override void ExitThreadCore(){
        closing=true;ending.Cancel();heartbeat.Stop();icon.Visible=false;
        base.ExitThreadCore();
    }
    protected override void Dispose(bool disposing){
        if(disposed)return;
        disposed=true;
        if(disposing){
            access?.Dispose();
            ending.Cancel();heartbeat.Dispose();icon.Visible=false;icon.ContextMenuStrip?.Dispose();icon.Dispose();artwork.Dispose();
            dispatcher.Dispose();manager.Dispose();ending.Dispose();
        }
        base.Dispose(disposing);
    }
}
