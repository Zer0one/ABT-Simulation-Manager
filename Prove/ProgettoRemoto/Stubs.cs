namespace AbtSim;

// Questa prova non deve aprire immagini, avviare processi o enumerare le TAP.
internal sealed record TapDevice(int Number,string Name,string Guid,string Status,string? Reason);
internal static class TapDevices
{
    internal const string InUse="occupata";
    internal static List<TapDevice> Scan()=>[];
    internal static TapDevice Create(int n)=>throw new NotSupportedException();
    internal static void Remove(int n,string guid)=>throw new NotSupportedException();
}

internal static class Firmware
{
    internal static string[] Models()=>[];
    internal static bool Installed=>false;
    internal static bool Arm64=>false;
    internal static bool HasQemuIo=>false;
    internal static bool Current=>false;
    internal static string BaseHash=>throw new NotSupportedException();
    internal static bool BootTested(string model)=>throw new NotSupportedException();
    internal static string Fingerprint(string model)=>throw new NotSupportedException();
    internal static string Mac(string id)=>throw new NotSupportedException();
    internal static long VirtualSize()=>throw new NotSupportedException();
    internal static void CheckSource(string model)=>throw new NotSupportedException();
    internal static string Layer(string id,string gen,string? root)=>throw new NotSupportedException();
    internal static void CreateLayer(string id,string gen,string model,string? root)=>throw new NotSupportedException();
    internal static void CheckLayer(string id,string gen,string? root)=>throw new NotSupportedException();
    internal static void DeleteLayer(string id,string gen,string? root)=>throw new NotSupportedException();
}

internal sealed class Guest:IDisposable
{
    internal Guest(string layer,string mac,string? tap,string model,int? networkPort=null,string? stationProfile=null)=>throw new NotSupportedException();
    internal int Pid=>throw new NotSupportedException();
    internal long Started=>throw new NotSupportedException();
    internal bool Done=>throw new NotSupportedException();
    internal bool CanForceStop=>throw new NotSupportedException();
    internal void Act(string op)=>throw new NotSupportedException();
    internal string State()=>throw new NotSupportedException();
    public void Dispose(){}
}
