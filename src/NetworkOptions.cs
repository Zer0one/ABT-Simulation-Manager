using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace AbtSim;

internal sealed record LanDevice(string Id, string Name, string Detail, bool Up, string Mac);

internal sealed record NetworkOptions(string Mode, string? DeviceId, string? DeviceName,
    LanDevice[] Devices, string Revision, string? Issue)
{
    public object[] Users { get; init; } = [];

    internal static bool UsesNpcap(ManagerState store, Slot? slot) =>
        slot?.Active?.Npcap ?? (slot?.Npcap == true || (slot?.Pin == null && store.DefaultNpcap));

    internal static NetworkOptions Read(ManagerState store)
    {
        var devices = Scan();
        var nic = devices.SingleOrDefault(x => x.Id == store.NetworkDevice);
        var mode = store.DefaultNpcap ? "npcap" : "tap";
        string? issue = nic == null
            ? store.NetworkDevice == null ? "Seleziona un’interfaccia per Npcap." : "Interfaccia Npcap non trovata."
            : !nic.Up ? "L’interfaccia selezionata non è connessa." : null;
        var driver = WindowsPcap.Availability(nic?.Id);
        if (driver != null) issue = issue == null ? driver : issue + " " + driver;
        string? name = nic?.Name ?? store.NetworkName;
        var revision = Local.Hash($"{mode}|{store.NetworkDevice}|{name}|{nic?.Mac}|{issue}");
        return new(mode, store.NetworkDevice, name, devices, revision, issue);
    }

    internal static LanDevice RequireOnline(string id)
    {
        var nic = Scan().SingleOrDefault(x => x.Id == id && x.Up)
            ?? throw new OperatorError("Interfaccia Npcap assente o scollegata.");
        if (WindowsPcap.Availability(id) is string issue) throw new OperatorError(issue);
        return nic;
    }

    // Le schede PCI di VMware sono Ethernet dal punto di vista di Windows.
    // NCF_PHYSICAL esclude i miniport TAP, i tunnel e il bridge Microsoft.
    internal static LanDevice[] Scan()
    {
        try {
            var physical = new HashSet<Guid>();
            using var root = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}");
            if (root == null) return [];
            foreach (var key in root.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsAsciiDigit))) {
                using var item = root.OpenSubKey(key);
                if (item?.GetValue("Characteristics") is not int flags || (flags & 4) == 0 ||
                    !Guid.TryParse(item.GetValue("NetCfgInstanceId") as string, out var guid)) continue;
                using var linkage=item.OpenSubKey("Linkage");
                if(linkage?.GetValue("UpperBind") is not string[] bindings ||
                    !bindings.Contains("Tcpip",StringComparer.OrdinalIgnoreCase) ||
                    bindings.Intersect(new[]{"NdisImPlatform","MsBridge","vms_pp","VMSMP","ms_implat"},
                        StringComparer.OrdinalIgnoreCase).Any()) continue;
                physical.Add(guid);
            }
            List<LanDevice> result = [];
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet ||
                    !Guid.TryParse(nic.Id, out var id) || !physical.Contains(id)) continue;
                var mac = nic.GetPhysicalAddress().GetAddressBytes();
                if (mac.Length != 6 || (mac[0] & 1) != 0 || !mac.Any(b => b != 0)) continue;
                var ips = nic.GetIPProperties().UnicastAddresses
                    .Where(x => x.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(x => $"{x.Address}/{x.PrefixLength}");
                string detail = string.Join(", ", ips);
                result.Add(new(id.ToString("D"), nic.Name, detail.Length == 0 ? nic.Description : detail,
                    nic.OperationalStatus == OperationalStatus.Up, Convert.ToHexString(mac)));
            }
            return result.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or NetworkInformationException or
            IOException or System.Security.SecurityException) { return []; }
    }
}
