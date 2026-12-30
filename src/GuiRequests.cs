using System.Text.Json;

namespace AbtSim;

// La selezione del progetto e del destinatario è condivisa dai browser della
// stessa GUI. Terminata la preparazione, l'attesa dell'Helper è indipendente.
internal sealed class GuiRequests : IDisposable
{
    readonly SemaphoreSlim prepare=new(1,1);
    int commands;

    // Solo per l'inventario. I vecchi Helper usano lo stesso 409 anche
    // per altri conflitti, per esempio una versione non compatibile.
    internal static bool InventoryBusy(Answer reply) => reply.Status switch {
        504 => true,
        409 => reply.Data is JsonElement { ValueKind:JsonValueKind.Object } data &&
               data.TryGetProperty("helperBusy",out var flag) && flag.ValueKind==JsonValueKind.True ||
               reply.Error is "Helper occupato. Riprovare." or "Helper occupato. Riprovare dopo l’aggiornamento.",
        _ => false
    };

    internal async Task<Lease?> Enter(CancellationToken cancel)
        => await prepare.WaitAsync(1000,cancel) ? new Lease(this) : null;

    internal sealed class Lease(GuiRequests owner) : IDisposable
    {
        bool released,command;
        internal bool CanSwitch => Volatile.Read(ref owner.commands)==0;

        // A questo punto destinazione e snapshot sono stati acquisiti.
        // Si può selezionare un altro progetto senza deviare le richieste.
        internal void Forward(bool write)
        {
            if(released)throw new InvalidOperationException();
            if(write)Interlocked.Increment(ref owner.commands);
            released=true;
            command=write;
            owner.prepare.Release();
        }

        public void Dispose()
        {
            if(!released)owner.prepare.Release();
            else if(command)Interlocked.Decrement(ref owner.commands);
            released=true;
            command=false;
        }
    }

    public void Dispose()=>prepare.Dispose();
}
