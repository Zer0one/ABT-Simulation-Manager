using Microsoft.Win32;
using System.Text.Json;

namespace AbtSim;

// L'Helper registra solo se stesso nel profilo interattivo che custodisce la chiave.
internal static class HelperLogin
{
    const string Run=@"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name="ABT Simulation Manager Helper";
    const string Failure="Windows non consente di configurare l’avvio dell’Helper all’accesso.";

    // Installazione da terminale. Passa dallo stesso canale autenticato della GUI
    // senza cambiare il progetto aperto o la connessione a un eventuale altro PC.
    internal static async Task<int> ConfigureLocal(string mode)
    {
        var request=mode=="status"?new Request("status"):new Request("autoStartSet",Mode:mode);
        var reply=await Channels.Call<Answer>(Channels.Main,request,45000,connectMs:10000);
        if(!reply.Ok || reply.Data is not JsonElement data)throw new OperatorError(reply.Error??"Helper non disponibile.");
        var state=mode=="status"?data.GetProperty("autoStart"):data;
        Console.WriteLine(state.GetRawText());
        return mode=="status" || state.GetProperty("enabled").GetBoolean()==(mode=="on") ? 0 : 1;
    }

    internal static string Command(string? path)
    {
        Local.Require(!string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) &&
            string.Equals(Path.GetFileName(path),Channels.HelperExe,StringComparison.OrdinalIgnoreCase) &&
            !path.Contains('"'),"Percorso dell’Helper non valido.");
        var command=$"\"{path}\" --from-login";
        Local.Require(command.Length<=260,"Percorso troppo lungo per l’avvio di Windows. Sposta il Manager in una cartella più vicina alla radice.");
        return command;
    }

    internal static void Set(bool enabled)
    {
        try {
            using var run=Registry.CurrentUser.CreateSubKey(Run,true);
            if(enabled)run.SetValue(Name,Command(Environment.ProcessPath),RegistryValueKind.String);
            else run.DeleteValue(Name,throwOnMissingValue:false);
        } catch(OperatorError){throw;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException){
            throw new OperatorError(Failure);
        }
    }

    internal static string? Issue()
    {
        try {
            using var run=Registry.CurrentUser.OpenSubKey(Run);
            return string.Equals(run?.GetValue(Name) as string,Command(Environment.ProcessPath),StringComparison.OrdinalIgnoreCase)
                ? null : "Avvio all’accesso assente o percorso cambiato. Disattiva e riattiva l’opzione da questa installazione.";
        } catch(OperatorError e){return e.Message;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException){
            return "Impossibile verificare l’avvio dell’Helper all’accesso.";
        }
    }
}
