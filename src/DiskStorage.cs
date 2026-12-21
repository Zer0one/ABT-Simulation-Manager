namespace AbtSim;

// Nessun disco esistente viene ricalcolato rispetto a una nuova base.
internal static class DiskStorage
{
    internal static string DefaultPath=>Path.Combine(Local.Root,"Disks");

    static bool Within(string path,string parent)=>path.Equals(parent,StringComparison.OrdinalIgnoreCase)||
        path.StartsWith(Path.TrimEndingDirectorySeparator(parent)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);

    internal static string CheckFolder(string? path)
    {
        Local.Require(!string.IsNullOrWhiteSpace(path)&&Path.IsPathFullyQualified(path)&&
            !path.StartsWith(@"\\")&&!path.AsSpan(2).Contains(':'),"Scegli una cartella su un disco locale dell’Helper.");
        var dir=new DirectoryInfo(path!);
        Local.Require(dir.Exists,"Cartella dati non disponibile. Verificare che il disco sia accessibile.");
        Local.Require(new DriveInfo(dir.Root.FullName).DriveType is DriveType.Fixed or DriveType.Removable,
            "Scegli un disco locale dell’Helper.");
        string folder=Path.TrimEndingDirectorySeparator(dir.FullName);
        Local.Require(!Within(folder,Local.OriginalSiemens)&&!Within(folder,RuntimePackage.Destination),
            "Usare una cartella esterna al simulatore e all’installazione Siemens.");
        for(DirectoryInfo? current=dir;current!=null;current=current.Parent)
            Local.Require((current.Attributes&FileAttributes.ReparsePoint)==0,"Scegliere la cartella reale, senza collegamenti.");
        return folder;
    }
}
