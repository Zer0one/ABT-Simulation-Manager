using System.Xml;

namespace AbtSim;

internal static class ProjectStore
{
    // Il server genera il nome del file temporaneo. Il nome fornito dal browser
    // è solo un'etichetta e non viene mai usato come percorso o argomento di 7z.
    internal static SimulationProject Read(string path, string name)
    {
        var label = Path.GetFileName(name.Replace('\\', '/')).Trim();
        if (label.EndsWith(".ABTArchive", StringComparison.OrdinalIgnoreCase))
            label = Path.GetFileNameWithoutExtension(label).Trim();
        Local.Require(label.Length is > 0 and <= 256 && !label.Any(char.IsControl),
            "Nome progetto non valido.");
        try
        {
            var file = new FileInfo(path);
            Local.Require(file.Exists && file.Length > 0 && file.LinkTarget == null &&
                file.Extension.Equals(".ABTArchive", StringComparison.OrdinalIgnoreCase),
                "Scegli un archivio .ABTArchive.");
            using var input = File.OpenRead(path);
            // Il percorso di upload cambia a ogni importazione. Lo stesso archivio
            // deve riaprire gli stessi dischi anche se il browser lo ha rinominato.
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
            var source = Projects.FromPath(file.FullName);
            var stations = Projects.Load(source);
            Local.Require(stations.Count > 0, "Nessuna stazione di automazione trovata nell’archivio.");
            var project = new SimulationProject(id, label, source.Version, stations);
            project.Validate(id);
            return project;
        }
        catch (FileNotFoundException)
        {
            throw new OperatorError("Archivio o 7-Zip non disponibile. Verificare p7zip-full.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException
            or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new OperatorError("Impossibile leggere le stazioni. Verificare l’archivio ABT e 7-Zip.");
        }
    }
}
