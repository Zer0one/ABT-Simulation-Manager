using System.Diagnostics;
using System.Security.Cryptography;

namespace AbtSim;

// Il processo GUI possiede il server HTTP, non il browser. Il token della
// WebApp rimane nel processo che l'ha generato anche alla seconda apertura.
internal sealed class GuiControl
{
    internal sealed record Status(int Pid, long Started=0, bool Stopping=false, string? Error=null)
    {
        internal bool Active => Pid>0 && !Stopping;
        internal static readonly Status Off = new(0);
        internal static readonly Status Unknown = new(-1);
    }
    sealed record Command(string Op, long Started);
    readonly string endpoint;
    string Instance => @"Local\" + endpoint;
    string Pipe(bool launcher) => endpoint + (launcher ? ".Open" : ".Control");

    internal GuiControl(string? testScope=null)
    {
        using var self = Process.GetCurrentProcess();
        endpoint = (testScope ?? Channels.Main) + ".Gui." + self.SessionId;
    }

    // Il mutex indica la presenza dell'istanza. Il suo handle vive fino alla
    // chiusura del server, senza dipendere dal thread che esegue le continuazioni.
    internal Mutex? TryClaim()
    {
        var instance = new Mutex(false, Instance, out bool first);
        if(first) return instance;
        instance.Dispose();
        return null;
    }

    Task<Status> Ask(string op, Status? target=null, bool launcher=false, int connectMs=1200) =>
        Channels.Call<Status>(Pipe(launcher), new Command(op,target?.Started??0),
            connectMs+6000, target?.Pid, connectMs, peer:Channels.GuiExe);

    internal async Task<Status> Inspect(Status? cached=null)
    {
        try {
            if(!Mutex.TryOpenExisting(Instance, out var mutex)) return Status.Off;
            mutex.Dispose();
            // Evitare due riletture dell'eseguibile dalla cartella condivisa a
            // ogni tick. All'apertura del menu interrogare sempre il server.
            if(cached is {Active:true}) {
                try {
                    using var p=Process.GetProcessById(cached.Pid);
                    if(!p.HasExited && p.StartTime.ToUniversalTime().Ticks==cached.Started) return cached;
                } catch(ArgumentException) { }
            }
            return await Ask("status");
        }
        catch { return Status.Unknown; }
    }

    // Un secondo avvio manuale chiede alla prima istanza di riaprire la WebApp.
    // La pipe dedicata al launcher non offre il comando di arresto.
    internal async Task Reopen()
    {
        var reply = await Ask("open", launcher:true, connectMs:12000);
        if(reply.Error!=null) throw new OperatorError(reply.Error);
    }

    internal async Task OpenOrStart()
    {
        var state = await Inspect();
        if(state.Active) {
            var reply = await Ask("open", state);
            if(reply.Error!=null) throw new OperatorError(reply.Error);
            return;
        }
        Local.Require(state.Pid==0,"GUI in avvio o in chiusura. Riprova tra qualche secondo.");
        string path = Path.Combine(AppContext.BaseDirectory,Channels.GuiExe);
        using var file = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        Local.Require(Convert.ToHexString(SHA256.HashData(file))==Local.FileHash(Environment.ProcessPath!),
            "ABTSimGui.exe e ABTSimHelper.exe devono essere della stessa versione.");
        using var child = Process.Start(new ProcessStartInfo(path){
            UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=AppContext.BaseDirectory
        }) ?? throw new OperatorError("Avvio GUI non riuscito.");
        // Se due lanci si incrociano, il titolare del mutex può essere l'altro.
        var ready = await Ask("status",connectMs:12000);
        Local.Require(ready.Active,"GUI non disponibile.");
    }

    internal async Task Stop(Status state)
    {
        Local.Require(state.Active,"Verificare lo stato della GUI prima di chiuderla.");
        using var process = Process.GetProcessById(state.Pid);
        // Conservare l'handle anche se il client restituisce il controllo dopo
        // l'uscita del server. In questo modo WaitForExitAsync osserva quella GUI.
        _ = process.Handle;
        Local.Require(process.StartTime.ToUniversalTime().Ticks==state.Started,
            "Processo GUI cambiato. Riaprire il menu.");
        var reply = await Ask("stop",state);
        if(reply.Error!=null) throw new OperatorError(reply.Error);
        Local.Require(reply.Stopping,"Chiusura della GUI non confermata.");
        // Non terminare mai a forza un processo individuato tramite il PID.
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }

    readonly object gate = new();
    int reads, writes;
    long lastSeen = Environment.TickCount64;
    bool stopping;

    internal bool Enter(bool read)
    {
        lock(gate) {
            if(stopping) return false;
            if(read) reads++; else writes++;
            return true;
        }
    }

    internal void Leave(bool read)
    {
        lock(gate) {
            if(read) reads--; else writes--;
            lastSeen = Environment.TickCount64;
        }
    }

    // Solo questo processo può aprire il proprio URL nel browser. La risposta
    // contiene esclusivamente identità, stato ed eventuale messaggio operativo.
    internal async Task Run(Action open,Func<bool>? keepAlive=null)
    {
        using var self = Process.GetCurrentProcess();
        var identity = new Status(self.Id,self.StartTime.ToUniversalTime().Ticks);
        using var ending = new CancellationTokenSource();

        Status Handle(Command command, bool launcher)
        {
            lock(gate) {
                if(stopping) return identity with {Stopping=true,Error="GUI in chiusura."};
                if(launcher && command.Op!="open" || !launcher && command.Op!="status" && command.Started!=identity.Started)
                    return identity with {Error="Identità GUI cambiata. Riaprire il menu."};
                if(command.Op=="status") return identity;
                if(command.Op=="stop") {
                    if(writes>0) return identity with {Error="Operazione in corso. Riprovare al termine."};
                    stopping=true;
                    return identity with {Stopping=true};
                }
                if(command.Op!="open") return identity with {Error="Comando GUI non disponibile."};
                lastSeen=Environment.TickCount64;
            }
            try { open(); return identity; }
            catch { return identity with {Error="Impossibile aprire la WebApp nel browser predefinito."}; }
        }

        async Task Listen(bool launcher)
        {
            while(!ending.IsCancellationRequested) {
                using var server = Channels.Server(Pipe(launcher));
                await server.WaitForConnectionAsync(ending.Token);
                bool stop=false;
                await Channels.Serve<Command>(server,launcher?Channels.GuiExe:Channels.HelperExe,command=>{
                    var reply = Handle(command,launcher);
                    stop = reply.Stopping && reply.Error==null;
                    return reply;
                });
                // Il client deve aver letto l'esito prima di arrestare Kestrel.
                if(stop) return;
            }
        }

        var control=Listen(false);
        var activate=Listen(true);
        try {
            open();
            while(true) {
                var ready=await Task.WhenAny(control,activate,Task.Delay(15000));
                if(ready==control || ready==activate) { await ready; break; }
                lock(gate) {
                    if(!stopping && writes==0 && reads==0 && Environment.TickCount64-lastSeen>=600000&&keepAlive?.Invoke()!=true) {
                        stopping=true;
                        break;
                    }
                }
            }
        }
        finally {
            ending.Cancel();
            try { await Task.WhenAll(control,activate); }
            catch(OperationCanceledException) { }
        }
    }
}
