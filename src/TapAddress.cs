using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace AbtSim;

// Lettura passiva della cache IPv4 dell'Helper, senza richieste ARP.
internal static class TapAddress
{
    const int Probe = 2, Delay = 3, Stale = 4, Reachable = 5; // NL_NEIGHBOR_STATE

    [DllImport("iphlpapi.dll")] static extern uint GetIpNetTable2(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll")] static extern void FreeMibTable(IntPtr table);

    internal static string? Read(string deviceId, string mac) => Read(deviceId, mac, false);

    // Anche su Npcap un vicino scaduto può suggerire l'IP DHCP dopo il riavvio
    // dell'Helper. Resta un candidato da verificare su questa scheda.
    internal static string? PrimaryHint(string deviceId, string mac) => Read(deviceId, mac, true);

    static string? Read(string deviceId, string mac, bool hint)
    {
        try {
            if (!Guid.TryParse(deviceId, out var guid) || !Environment.Is64BitProcess) return null;
            var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.OperationalStatus == OperationalStatus.Up && Guid.TryParse(n.Id, out var id) && id == guid);
            if (nic == null || !nic.Supports(NetworkInterfaceComponent.IPv4)) return null;
            var props = nic.GetIPProperties();
            int index = props.GetIPv4Properties().Index;
            if (index <= 0 || GetIpNetTable2((ushort)AddressFamily.InterNetwork, out var table) != 0 ||
                table == IntPtr.Zero) return null;
            try {
                var ip = Select(index, mac, Rows(table, index), hint);
                return ip != null && !props.UnicastAddresses.Any(a => a.Address.ToString() == ip) ? ip : null;
            } finally { FreeMibTable(table); }
        } catch (Exception) {
            // Una TAP rimossa o una cache non accessibile non altera lo stato di QEMU.
            return null;
        }
    }

    static IEnumerable<(int Index, string Mac, IPAddress Ip, int State)> Rows(IntPtr table, int index)
    {
        // MIB_IPNET_TABLE2 x64: contatore e padding, poi MIB_IPNET_ROW2 da 88 byte.
        int count = Marshal.ReadInt32(table);
        var row = table + 8;
        var address = new byte[4];
        var mac = new byte[6];
        for (int i = 0; i < count; i++, row += 88) {
            if (Marshal.ReadInt32(row, 28) != index || Marshal.ReadInt16(row) != (short)AddressFamily.InterNetwork ||
                Marshal.ReadInt32(row, 72) != 6 || (Marshal.ReadByte(row, 80) & 2) != 0) continue;
            Marshal.Copy(row + 40, mac, 0, mac.Length);
            Marshal.Copy(row + 4, address, 0, address.Length);
            yield return (index, BitConverter.ToString(mac).Replace('-', ':'), new IPAddress(address), Marshal.ReadInt32(row, 76));
        }
    }

    internal static string? Select(int index, string mac, IEnumerable<(int Index, string Mac, IPAddress Ip, int State)> rows,
        bool hint=false)
    {
        if (index <= 0 || string.IsNullOrEmpty(mac)) return null;
        IPAddress? best = null;
        int priority = 0;
        bool ambiguous = false;
        foreach (var row in rows) {
            if (row.Index != index || (row.State != Reachable && !(hint && row.State is Stale or Delay or Probe)) ||
                !mac.Equals(row.Mac, StringComparison.OrdinalIgnoreCase) ||
                row.Ip.AddressFamily != AddressFamily.InterNetwork) continue;
            var b = row.Ip.GetAddressBytes();
            if (b[0] is 0 or 127 or >= 224) continue;
            bool autoIp = b[0] == 169 && b[1] == 254;
            if (autoIp && (hint || b[2] is 0 or 255)) continue;
            int rank = autoIp || row.State != Reachable ? 1 : 2;
            if (rank > priority) {
                best = row.Ip;
                priority = rank;
                ambiguous = false;
            } else if (rank == priority && !row.Ip.Equals(best)) ambiguous = true;
        }
        return ambiguous ? null : best?.ToString();
    }
}
