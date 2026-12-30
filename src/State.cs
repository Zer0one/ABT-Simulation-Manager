namespace AbtSim;
internal sealed class ManagerState
{
    public Dictionary<string,Slot> Slots{get;set;}=new();
    public bool AutoStart{get;set;}
    public int AutoStartDelaySeconds{get;set;}=3;
    public bool DefaultNpcap{get;set;}
    public bool Pxg3FinCache{get;set;}
    public int Pxg3FinCacheMinutes{get;set;}=FinCatalog.DefaultMinutes;
    public string? NetworkDevice{get;set;}
    public string? NetworkName{get;set;}
    public string? DiskRoot{get;set;}
    // Conserva inalterate le proprietà delle versioni precedenti fino alla
    // prima lettura del vecchio profilo da parte della GUI, anche se parte prima l'Helper.
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string,System.Text.Json.JsonElement>? Legacy{get;set;}
}
internal sealed class Slot
{
    public string Code{get;set;}="";
    public string Project{get;set;}="";
    public string Model{get;set;}="";
    // null segue il profilo generale dell'Helper, anche per gli avvii automatici.
    public string? ProfileMode{get;set;}
    public bool? FinCacheOverride{get;set;}
    public string? LastRun{get;set;}
    public int? Pin{get;set;}
    public bool Npcap{get;set;}
    public string? Generation{get;set;}
    public string? DiskRoot{get;set;}
    public string? FirmwareId{get;set;}
    public Session? Active{get;set;}
    public AutoStartPlan? Startup{get;set;}
}
// I dati minimi per riaprire lo stesso disco, anche senza il progetto nella GUI.
// La conferma Npcap è legata alla scheda dell'ultimo avvio riuscito.
internal sealed record AutoStartPlan(string Generation,string? Ip,int? Instance,int? UdpPort,string? NpcapDevice);
internal sealed class Session
{
    public string? Profile{get;set;}
    public bool FinCache{get;set;}
    // Le sessioni già attive prima della durata configurabile usano il modulo da 120 secondi.
    public int FinCacheMinutes{get;set;}=2;
    public string Token{get;set;}=Guid.NewGuid().ToString("N");
    public int? Tap{get;set;}
    public string? NetworkName{get;set;}
    public bool Npcap{get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string? LinkIssue{get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string? CurrentIp{get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string? PrimaryHint{get;set;}
    [System.Text.Json.Serialization.JsonIgnore] public string? SerialNumber{get;set;}
    public bool ForceStop{get;set;}
    public string DeviceId{get;set;}="";
    public int Worker{get;set;}
    public long Created{get;set;}
    public string? WorkerHash{get;set;}
    public int WorkerProtocol{get;set;}
    public int Pid{get;set;}
    public long Started{get;set;}
    public long BootUtc{get;set;}
    public string? Ip{get;set;}
    public int? Instance{get;set;}
    public int? UdpPort{get;set;}
}
