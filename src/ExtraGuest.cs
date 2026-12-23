using System.Diagnostics;
using System.Text;

namespace AbtSim;

// I profili sono definiti nel Manager. Il pacchetto non fornisce mai
// eseguibili Windows/Linux, comandi, argomenti o dispositivi di rete.
internal static class ExtraGuest
{
    internal const long Size = 2L * 1024 * 1024 * 1024;
    // Campo riservato del solo profilo sintetico validato in UnofficialPack.
    // Non è un offset da applicare a un'immagine Siemens o a un disco esistente.
    const long SerialOffset = 207508934;
    const string SerialSlot = "PXGSERIAL0";

    internal static string InitialSerial(string mac)
    {
        var fields = mac.Split(':');
        if (fields.Length != 6 || fields[0] != "02" ||
            fields.Any(s => s.Length != 2 || !s.All(Uri.IsHexDigit)))
            throw new OperatorError("MAC della VM non valido.");
        return "20" + string.Join("", fields, 2, 4).ToUpperInvariant();
    }

    // Una sola volta, prima di pubblicare il nuovo differenziale. Come per le
    // PXC, il seriale resta sul disco anche se in seguito cambia il MAC.
    internal static void InitializeSerial(ExtraProfile profile, string newLayer, string mac)
    {
        string serial = InitialSerial(mac);
        using (var source = File.OpenRead(profile.BaseDisk)) {
            source.Position = SerialOffset;
            Span<byte> slot = stackalloc byte[SerialSlot.Length + 1];
            source.ReadExactly(slot);
            if (profile.Model != UnofficialPack.Model || slot[^1] != 0 ||
                Encoding.ASCII.GetString(slot[..^1]) != SerialSlot)
                throw new OperatorError("La base PXG3 non contiene il campo per il seriale della VM.");
        }
#if ABT_LINUX
        const string io = "/usr/bin/qemu-io";
#else
        string io = Local.Binary("qemu-io");
#endif
        if (!File.Exists(io)) throw new OperatorError("Per creare un disco PXG3 occorre qemu-io.");
        string dir = Path.GetDirectoryName(Path.GetFullPath(newLayer))!;
        string name = Guid.NewGuid().ToString("N") + ".serial";
        string input = Path.Combine(dir, name);
        var data = new FileStream(input, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try {
            using (data) data.Write(Encoding.ASCII.GetBytes(serial));
            var range = FormattableString.Invariant($"{SerialOffset} {SerialSlot.Length}");
            var start = new ProcessStartInfo(io) {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "-f", "qcow2", "-c", $"write -q -s {name} {range}",
                    "-c", $"read -v {range}", Path.GetFullPath(newLayer) }
            };
            using var p = Process.Start(start) ?? throw new OperatorError("Avvio di qemu-io non riuscito.");
            var output = p.StandardOutput.ReadToEndAsync();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(30000)) {
                p.Kill();
                p.WaitForExit();
                throw new OperatorError("Tempo scaduto durante la creazione del seriale PXG3.");
            }
            if (p.ExitCode != 0 || !output.GetAwaiter().GetResult().Contains(serial, StringComparison.Ordinal))
                throw new OperatorError("Verifica del seriale sul nuovo disco PXG3 non riuscita.");
        } finally {
            File.Delete(input);
        }
    }
    internal static string[] Arguments(ExtraProfile profile, string layer, string qmp)
    {
        if (profile.Model != "PXG3.W100-2") throw new OperatorError("Profilo aggiuntivo non supportato.");
        static string Escape(string value) => value.Replace(",", ",,");
        // virt-7.2 enumera i dispositivi virtio-blk in ordine inverso.
        // vda è il disco della stazione, vdb la EEPROM vuota, vdc il driver RTC.
        return [
            "-S", "-machine", "virt-7.2,gic-version=3", "-m", "2048M", "-cpu", "cortex-a35", "-smp", "2",
            // Restart da ABT Site deve riavviare il guest. Ferma continua a usare QMP quit.
            "-nodefaults", "-no-user-config", "-action", "reboot=reset", "-display", "none", "-monitor", "none",
            // Il profilo PXG3 legge il PL031 in UTC prima dell'avvio di SystemOne.
            "-rtc", "base=utc,clock=host",
            "-qmp", qmp, "-serial", "null", "-kernel", profile.Kernel,
            "-append", "root=/dev/vda1 rootfstype=ext4 rw rootwait console=ttyAMA0,115200 earlycon=pl011,mmio,0x09000000 loglevel=7 systemd.show_status=yes systemd.log_target=console systemd.log_level=info vd_mode=standalone vd_id=PXG3.W100-2 vd_orderinfo=PXG3.W100-2 systemd.mask=rtc-simulator.service",
            "-blockdev", "driver=file,node-name=parentfile,filename="+Escape(profile.BaseDisk)+",read-only=on",
            "-blockdev", "driver=raw,node-name=parentdisk,file=parentfile,read-only=on",
            "-blockdev", "driver=file,node-name=asfile,filename="+Escape(layer),
            "-blockdev", "driver=qcow2,node-name=disk0,file=asfile,backing=parentdisk",
            "-blockdev", "driver=file,node-name=emptyfile,filename="+Escape(profile.Eeprom)+",read-only=on",
            "-blockdev", "driver=raw,node-name=blankdisk,file=emptyfile,read-only=on",
            "-blockdev", "driver=file,node-name=rtcf,filename="+Escape(profile.Clock)+",read-only=on",
            "-blockdev", "driver=raw,node-name=rtcdisk,file=rtcf,read-only=on",
            "-device", "virtio-blk-device,drive=rtcdisk",
            "-device", "virtio-blk-device,drive=blankdisk",
            "-device", "virtio-blk-device,drive=disk0",
            "-device", "virtio-rng-device"
        ];
    }
}
