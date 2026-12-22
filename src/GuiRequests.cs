namespace AbtSim;

// La selezione del progetto e del destinatario è condivisa dai browser della
// stessa GUI. Terminata la preparazione, l'attesa dell'Helper è indipendente.
internal sealed class GuiRequests : IDisposable
{
    readonly SemaphoreSlim prepare=new(1,1);
    int commands;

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
