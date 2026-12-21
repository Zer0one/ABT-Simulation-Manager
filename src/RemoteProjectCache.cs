namespace AbtSim;

// L'alias identifica la selezione nella GUI. Dischi, prenotazioni e sessioni
// continuano a usare l'ID del progetto originale e l'ID della stazione.
internal sealed record RemoteProjectCopy(string Id,SimulationProject Project);

// Accesso serializzato dall'Helper. Solo uno status remoto autenticato e
// validato può sostituire la copia. I dati operativi si leggono sempre dal vivo.
internal sealed class RemoteProjectCache
{
    readonly Action<RemoteProjectCopy?> persist;
    readonly Func<long> clock;
    long? updated;
    public RemoteProjectCopy? Current {get;private set;}

    public RemoteProjectCache(Func<RemoteProjectCopy?> load,Action<RemoteProjectCopy?> persist,Func<long>? clock=null)
    {
        this.persist=persist;
        this.clock=clock??(()=>Environment.TickCount64);
        try {
            var saved=load();
            if(saved?.Id==null || !SimulationProject.IsRemote(saved.Id) ||
               !Guid.TryParseExact(saved.Id[SimulationProject.RemotePrefix.Length..],"N",out _) ||
               saved.Project?.Id==null || saved.Project.Stations==null) return;
            saved.Project.Validate(saved.Project.Id);
            Current=saved;
        } catch(Exception e) when (e is IOException or UnauthorizedAccessException or
                  System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or
                  OperatorError or ArgumentException or InvalidDataException) {
            // Una copia illeggibile non deve impedire di aprire Sessioni e riserve.
        }
    }

    public object? Description()=>Current==null?null:new {
        Current.Id,Current.Project.Name,Current.Project.Version,
        cached=updated is not long last || clock()-last>=15000
    };

    public void Publish(SimulationProject? project)
    {
        if(project==null || project.Id==SimulationProject.Sessions) { updated=null; return; }
        bool same=Current!=null && Current.Project.SameConfigurationAs(project);
        if(!same || !Current!.Project.Stations.SequenceEqual(project.Stations)){
            var alias=same?Current!.Id:SimulationProject.RemotePrefix+Guid.NewGuid().ToString("N");
            var next=new RemoteProjectCopy(alias,project with {Stations=project.Stations.ToList()});
            persist(next);
            Current=next;
        }
        updated=clock();
    }

    public void Clear()
    {
        persist(null);
        Current=null;
        updated=null;
    }
}
