using System.Text;
using System.Text.Json;

namespace AbtSim;

// Windows nasconde il percorso assoluto di una cartella trascinata sul browser.
// Solo i metadati strettamente necessari possono arrivare dall'area di rilascio.
internal sealed record DirectoryDrop(string Name,List<DroppedProject> Items,int Skipped);
internal sealed record DroppedProject(string Folder,string Uid,string Version,string Name,List<Station> Stations);

internal sealed class ProjectCatalog
{
    internal string PathLabel {get;private set;}="";
    internal bool Automatic {get;private set;}
    internal string? Notice {get;set;}
    internal bool MissingSelection {get;set;}
    internal List<ProjectInfo> Items {get;}=new();
    internal Dictionary<string,List<Station>> Snapshots {get;}=new();
    internal DirectoryDrop? Drop {get;private set;}
    internal object Description(string? error)=>new {
        path=PathLabel,automatic=Automatic,temporary=Drop!=null,
        notice=error??Notice,count=Items.Count(p=>p.Kind is "site" or "drop")
    };

    static void Check(bool condition)=>Local.Require(condition,"Metadati della cartella non validi. Usare il percorso completo.");
    static bool Text(string? s, int max=256, bool empty=false)=>s!=null&&s.Length<=max&&(empty||s.Trim().Length!=0)&&!s.Any(char.IsControl);
    internal static ProjectCatalog Open(string? custom)
    {
        bool automatic=string.IsNullOrEmpty(custom);
        var path=Projects.RootPath(automatic?Projects.SiteRoot():custom!);
        var result=new ProjectCatalog{PathLabel=path,Automatic=automatic};
        result.Items.AddRange(Projects.Discover(path,out var skipped));
        if(skipped>0)result.Notice=$"Cartelle non leggibili o con metadati incompleti: {skipped}.";
        return result;
    }

    internal static ProjectCatalog FromDrop(string? json)
    {
        Local.Require(json!=null&&Encoding.UTF8.GetByteCount(json)<=900*1024,"Cartella troppo grande da trascinare. Indicare il percorso completo.");
        DirectoryDrop? data;
        try{data=JsonSerializer.Deserialize<DirectoryDrop>(json!,Local.Json);}
        catch(JsonException){throw new OperatorError("Impossibile leggere i metadati trascinati.");}
        return FromDrop(data??throw new InvalidDataException("Dati cartella assenti."));
    }
    static ProjectCatalog FromDrop(DirectoryDrop data)
    {
        Check(Text(data.Name)&&data.Items is {Count:<=256}&&data.Skipped>=0);
        var result=new ProjectCatalog{PathLabel=data.Name,Drop=data};
        if(data.Skipped>0)result.Notice=$"Progetti incompleti ignorati: {data.Skipped}.";
        var unique=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var p in data.Items)
        {
            Check(p!=null&&Text(p.Name)&&Text(p.Version,32,true)&&Text(p.Uid)&&Text(p.Folder,4096,true)&&p.Stations is {Count:<=2048});
            SimulationProject.CheckStations(p!.Stations);
            Check(unique.Add(p.Folder));
            // Uno snapshot non deve poter puntare a un percorso o disco di un progetto diretto.
            var id=Local.Hash(JsonSerializer.Serialize(new[]{"drop",data.Name,p.Folder,p.Uid,p.Version},Local.Json));
            result.Items.Add(new(id,p.Name,"","drop",p.Folder.Replace('/','\\'),p.Version,p.Uid));
            result.Snapshots.Add(id,p.Stations.OrderBy(a=>a.Code,StringComparer.OrdinalIgnoreCase).ToList());
        }
        // L’ordine per data dei metadati corrisponde a quello del catalogo diretto.
        return result;
    }

    internal static ProjectCatalog Restore(ProjectSelection saved)
    {
        ProjectCatalog result;
        try {result=saved.Dropped!=null?FromDrop(saved.Dropped):Open(saved.RootOverride);}
        catch(Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException or OperatorError or ArgumentException)
        {
            result=new ProjectCatalog{PathLabel=saved.RootOverride??"",Automatic=saved.RootOverride==null,
                Notice="Origine del catalogo non disponibile. Scegliere una cartella o riprovare con ABT Site."};
        }
        if(saved.ArchivePath!=null){
            try{
                var a=Projects.FromPath(saved.ArchivePath);
                if(a.Kind=="archive" && saved.LastProjectId!=null &&
                    (a.Id==saved.LastProjectId || a.ArchiveStamp==saved.LastProjectId)){
                    saved.LastProjectId=a.Id;
                    result.Items.Add(a);
                }
            }catch{ /* Resta accessibile il selettore delle cartelle. */ }
        }
        if(saved.LastProjectId!=null&&!result.Items.Any(p=>p.Id==saved.LastProjectId)){
            result.MissingSelection=true;
            result.Notice="Ultimo progetto non disponibile. Controllare la cartella o scegliere un altro progetto.";
        }
        return result;
    }
}
