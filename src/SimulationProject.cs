using System.Net;
using System.Text.RegularExpressions;

namespace AbtSim;

// Il progetto di simulazione contiene gli stessi dati delle AS su Host e Guest.
// Nessun percorso, archivio, file di progetto o riferimento al catalogo della GUI.
internal sealed record SimulationProject(string Id,string Name,string Version,List<Station> Stations)
{
    internal const string Sessions="sessions";
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyArchiveId { get; init; }
    internal string StationKey(Station station)=>Id==Sessions?station.Id:Local.Hash(Id+"/"+station.Id);
    internal string StationKey(Station station,Func<string,bool> registered)
    {
        if(Id!=Sessions && LegacyArchiveId!=null){
            var previous=Local.Hash(LegacyArchiveId+"/"+station.Id);
            if(registered(previous))return previous;
        }
        return StationKey(station);
    }
    // Stessa identità per tooltip, QEMU, switch e trasferimento del disco.
    internal static string VmMac(string key){
        var b=Convert.FromHexString(key);
        return "02:"+string.Join(":",b.Take(5).Select(o=>o.ToString("x2")));
    }
    internal const string RemotePrefix="remote:";
    internal const string Unavailable=RemotePrefix+"unavailable";
    internal static bool IsRemote(string? id)=>id?.StartsWith(RemotePrefix,StringComparison.Ordinal)==true;

    // Il testo mostrato in tabella può cambiare senza cambiare la AS controllata.
    internal bool SameConfigurationAs(SimulationProject other)
    {
        if(Id!=other.Id||LegacyArchiveId!=other.LegacyArchiveId||
            Name!=other.Name||Version!=other.Version||Stations.Count!=other.Stations.Count)return false;
        for(int i=0;i<Stations.Count;i++){
            var a=Stations[i];
            var b=other.Stations[i];
            if(a!=b&&a!=(b with{Description=a.Description}))return false;
        }
        return true;
    }

    internal void Validate(string? selected)
    {
        Check(Id is {Length:64} && Id==selected && Id.All(char.IsAsciiHexDigit) &&
            Id==Id.ToUpperInvariant() && Text(Name) && Text(Version,32,true));
        Check(LegacyArchiveId==null || LegacyArchiveId is {Length:64} &&
            LegacyArchiveId==LegacyArchiveId.ToUpperInvariant() && LegacyArchiveId.All(char.IsAsciiHexDigit));
        CheckStations(Stations);
    }

    static void Check(bool ok)=>Local.Require(ok,"Dati delle stazioni non validi. Aggiornare il progetto nella GUI.");
    static bool Text(string? s,int max=256,bool empty=false)=>
        s!=null&&s.Length<=max&&(empty||s.Trim().Length!=0)&&!s.Any(char.IsControl);

    internal static void CheckStations(List<Station> stations)
    {
        Check(stations is {Count:<=2048});
        var nodes=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in stations)
        {
            Check(s!=null&&Text(s.Code)&&Text(s.Model,128,true)&&Text(s.Id,68)&&
                (s.Description==null||Text(s.Description,Projects.MaxDescription))&&
                Regex.IsMatch(s.Id,@"\ADev_[a-zA-Z0-9_-]{1,64}\z",RegexOptions.IgnoreCase)&&nodes.Add(s.Id)&&
                (s.Model.Equals("PXG3.W100-2",StringComparison.OrdinalIgnoreCase)||
                    !s.Model.StartsWith("PXG",StringComparison.OrdinalIgnoreCase)&&
                    (s.Model.StartsWith("PXC",StringComparison.OrdinalIgnoreCase)||s.Code.StartsWith("AS",StringComparison.OrdinalIgnoreCase)))&&
                s.Instance is null or (>=0 and <4194303)&&
                s.UdpPort is null or (>0 and <=65535)&&
                (s.Ip==null||IPAddress.TryParse(s.Ip,out var ip)&&ip.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork&&ip.ToString()==s.Ip));
        }
    }
}
