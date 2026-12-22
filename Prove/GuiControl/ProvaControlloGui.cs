// Da PowerShell nella cartella del Manager, con SDK .NET 8 per Windows
// dotnet run --project .\Prove\GuiControl\GuiControl.csproj -c Release
// Aggiungere -- --inattivita per verificare anche la durata oltre la vecchia soglia.
// Le due copie di questa prova usano i nomi richiesti da Channels.Check.
// L'entry point non chiama il Manager, il browser, QEMU o il server HTTP.
using System.Diagnostics;

namespace AbtSim;

internal static class ProvaControlloGui
{
    const string Variabile = "ABTSIM_PROVA_CONTROLLO_GUI";
    static string Nome(string id) => "ABTSim.ProvaGUI." + id;
    static string Evento(string id,string quale) => @"Local\" + Nome(id) + "." + quale;

    static void Verifica(bool ok,string messaggio)
    {
        if(!ok) throw new InvalidOperationException(messaggio);
    }

    static async Task<int> Server(string id, bool inattivita)
    {
        using var aperta = EventWaitHandle.OpenExisting(Evento(id,"aperta"));
        using var sblocca = EventWaitHandle.OpenExisting(Evento(id,"sblocca"));
        using var libera = EventWaitHandle.OpenExisting(Evento(id,"libera"));
        var gui = new GuiControl(Nome(id));
        using var istanza = gui.TryClaim();
        if(istanza==null) {
            await gui.Reopen();
            return 0;
        }
        // Simuliamo un comando ancora in corso, poi un controllo di stato.
        Verifica(gui.Enter(false),"Comando iniziale non accettato");
        var servizio = gui.Run(()=>aperta.Set());
        if(!sblocca.WaitOne(30000)) return 3;
        gui.Leave(false);
        if(!inattivita) Verifica(gui.Enter(true),"Lettura iniziale non accettata");
        libera.Set();
        await servizio.WaitAsync(TimeSpan.FromSeconds(inattivita ? 680 : 30));
        if(!inattivita) gui.Leave(true);
        Verifica(!gui.Enter(false),"Richiesta accettata durante la chiusura");
        return 0;
    }

    static async Task Prova(string id, bool inattivita)
    {
        using var aperta = new EventWaitHandle(false,EventResetMode.AutoReset,Evento(id,"aperta"));
        using var sblocca = new EventWaitHandle(false,EventResetMode.ManualReset,Evento(id,"sblocca"));
        using var libera = new EventWaitHandle(false,EventResetMode.AutoReset,Evento(id,"libera"));
        var gui = new GuiControl(Nome(id));
        Verifica((await gui.Inspect()).Pid==0,"Stato iniziale inatteso");
        try {
            await gui.OpenOrStart();
            Verifica(aperta.WaitOne(5000),"Avvio non ricevuto");
            var prima = await gui.Inspect();
            Verifica(prima.Active && prima.Pid!=Environment.ProcessId,"Processo GUI di prova mancante");
            using var processo = Process.GetProcessById(prima.Pid);
            _ = processo.Handle;
            await gui.OpenOrStart();
            Verifica(aperta.WaitOne(5000) && await gui.Inspect()==prima,"Apri WebApp non ha riusato il server");
            Console.WriteLine("OK  Avvio dalla SysTray e riuso del processo attivo");

            // Un doppio clic avvia una seconda copia che deve delegare l'apertura e uscire.
            var path = Path.Combine(AppContext.BaseDirectory,Channels.GuiExe);
            using(var doppio = Process.Start(new ProcessStartInfo(path){UseShellExecute=false,CreateNoWindow=true})!) {
                await doppio.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Verifica(doppio.ExitCode==0 && aperta.WaitOne(3000) && await gui.Inspect()==prima,
                    "La seconda copia non ha delegato l'apertura");
            }
            Console.WriteLine("OK  Secondo lancio manuale senza secondo server");

            async Task Rifiuta(GuiControl.Status stato,string atteso) {
                try { await gui.Stop(stato); }
                catch(OperatorError e) when(e.Message.Contains(atteso,StringComparison.OrdinalIgnoreCase)) { return; }
                throw new InvalidOperationException("Chiusura accettata per errore");
            }
            await Rifiuta(prima with {Started=prima.Started-1},"cambiato");
            await Rifiuta(prima,"in corso");
            Verifica(await gui.Inspect()==prima,"GUI terminata durante un comando");
            Console.WriteLine("OK  Rifiuto di identità obsoleta e arresto durante un comando");

            sblocca.Set();
            Verifica(libera.WaitOne(5000),"Comando non completato");
            if(inattivita) {
                Console.WriteLine("Attesa di 625 secondi senza richieste, con accesso LAN disattivato");
                await Task.Delay(TimeSpan.FromSeconds(625));
                Verifica(!processo.HasExited && await gui.Inspect()==prima,"GUI chiusa per inattività");
                await gui.OpenOrStart();
                Verifica(aperta.WaitOne(5000) && await gui.Inspect()==prima,"Riapertura dopo inattività fallita");
                Console.WriteLine("OK  Stessa GUI disponibile oltre i dieci minuti");
            }
            await gui.Stop(prima);
            Verifica(processo.HasExited && processo.ExitCode==0 && (await gui.Inspect()).Pid==0,
                "Arresto della GUI non verificato");
            Console.WriteLine("OK  Chiusura ordinata della GUI, Helper ancora attivo");

            await gui.OpenOrStart();
            Verifica(aperta.WaitOne(5000) && libera.WaitOne(5000),"Riavvio non ricevuto");
            var seconda=await gui.Inspect();
            Verifica(seconda.Active && seconda!=prima,"Identità non rinnovata");
            await gui.Stop(seconda);
            Verifica((await gui.Inspect()).Pid==0,"Seconda GUI ancora attiva");
            Console.WriteLine("OK  Riavvio e seconda chiusura senza processi GUI residui");
        }
        finally {
            sblocca.Set();
            var residua=await gui.Inspect();
            if(residua.Active) {
                libera.WaitOne(2000);
                await gui.Stop(residua);
            }
        }
    }

    public static async Task<int> Main(string[] args)
    {
        try {
            var exe = Path.GetFileName(Environment.ProcessPath);
            var id = Environment.GetEnvironmentVariable(Variabile);
            if(exe==Channels.GuiExe) {
                if(!Guid.TryParseExact(id,"N",out _))return 2;
                return await Server(id!,Environment.GetEnvironmentVariable(Variabile+"_ATTESA")=="1");
            }
            Verifica(exe==Channels.HelperExe && id==null,"Avviare la prova tramite dotnet run");
            var path=Path.Combine(@"C:\Simulazione AS",Channels.HelperExe);
            Verifica(HelperLogin.Command(path)=="\""+path+"\" --from-login","Percorso di avvio senza virgolette");
            foreach(var bad in new[]{Channels.HelperExe,@"C:\Test\ABTSimGui.exe",@"C:\"+new string('x',245)+@"\ABTSimHelper.exe"}){
                try{HelperLogin.Command(bad);throw new InvalidOperationException("Percorso di avvio non valido accettato");}
                catch(OperatorError){}
            }
            id=Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable(Variabile,id);
            bool inattivita=args is ["--inattivita"];
            Environment.SetEnvironmentVariable(Variabile+"_ATTESA",inattivita?"1":null);
            try { await Prova(id,inattivita); }
            finally {
                Environment.SetEnvironmentVariable(Variabile,null);
                Environment.SetEnvironmentVariable(Variabile+"_ATTESA",null);
            }
            return 0;
        }
        catch(Exception e) {
            Console.Error.WriteLine(e is InvalidOperationException ? e.Message : Local.Error(e));
            return 1;
        }
    }
}
