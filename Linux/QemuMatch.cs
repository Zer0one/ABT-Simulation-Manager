namespace AbtSim;

// Tutti i campi riguardano il PC dell'Helper, mai il PC del browser.
// L'archivio può proporre una versione. Non può scegliere un pacchetto da installare.
internal sealed record QemuChoice(string Id,string Label,string? Version,bool Available,
    string? Reason,bool Installed,bool Installable,bool Removable);

internal static class QemuMatch
{
    internal static string? Suggest(string? package,IEnumerable<QemuChoice> choices,string? active)
    {
        if(!Version.TryParse(package,out var target))return null;
        // Vicinanza numerica per major, minor, patch. Non presumere che una
        // versione APT senza patch dichiarata sia la patch zero.
        return choices.Where(c=>c.Available||c.Installable)
            .Select(c=>(choice:c,v:Version.TryParse(c.Version,out var release)?release:null))
            .Where(item=>item.v!=null)
            .OrderBy(item=>Math.Abs((long)item.v!.Major-target.Major))
            .ThenBy(item=>Math.Abs((long)item.v!.Minor-target.Minor))
            .ThenBy(item=>item.v!.Build<0?long.MaxValue:Math.Abs((long)item.v.Build-target.Build))
            .ThenByDescending(item=>item.choice.Id==active)
            .ThenByDescending(item=>item.choice.Available)
            .ThenByDescending(item=>item.v)
            .Select(item=>item.choice.Id).FirstOrDefault();
    }
}
