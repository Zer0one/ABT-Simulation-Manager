#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace AbtSim;

public sealed record TapDevice(int Number, string Name, string Guid, string Status, string? Reason);

/// <summary>Inventario Windows e operazioni PnP. Le riserve delle AS spettano al gestore delle sessioni.</summary>
public static class TapDevices
{
    const string Prefix = "ABTSimTAP";
    internal const string InUse = "TAP in uso o collegamento non disponibile.";
    const string OwnersPath = @"SOFTWARE\ABTSimulationManager\TAPs";
    const string SystemRoot = @"SYSTEM\CurrentControlSet\";
    const string NetClass = "{4d36e972-e325-11ce-bfc1-08002be10318}";
    const string Connections = SystemRoot + @"Control\Network\" + NetClass;
    const string PipePrefix = "ABTSim.TapAdmin.";
    const int MaxNumber = 9999;
    const StringComparison CI = StringComparison.OrdinalIgnoreCase;
    static readonly StringComparer IgnoreCase = StringComparer.OrdinalIgnoreCase;
    static readonly object NetmanLock = new();

    sealed record Owner(Guid Id, string Instance);
    sealed record Adapter(Guid Id, string Name, string Instance);
    sealed record Link(int Status, uint Flags);

    static string NameFor(int number) => Prefix + number.ToString("D2", CultureInfo.InvariantCulture);

    static bool IsNumber(int n) => n is > 0 and <= MaxNumber;

    static bool IsSlot(string name, out int n)
    {
        n = 0;
        return name.StartsWith(Prefix, CI)
            && int.TryParse(name.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out n)
            && IsNumber(n) && name.Equals(NameFor(n), CI);
    }

    static bool NetRoot(string id)
        => id.StartsWith(@"ROOT\NET\", CI) && id.Length == 13 && id.AsSpan(9).IndexOfAnyExceptInRange('0', '9') < 0;

    static Dictionary<int, Owner> Owners()
    {
        var result = new Dictionary<int, Owner>();
        // HKLM è scrivibile solo dall'operazione amministrativa. Il nome di una TAP
        // o un record dello stato utente non conferiscono il diritto di rimuoverla.
        using var keys = Registry.LocalMachine.OpenSubKey(OwnersPath);
        if (keys == null) return result;
        foreach (var name in keys.GetValueNames())
        {
            if (!IsSlot(name, out int n)) continue;
            var value = keys.GetValue(name) as string[];
            if (value is not { Length: 2 } || !Guid.TryParseExact(value[0], "D", out var id)
                || id == Guid.Empty || !NetRoot(value[1]) || result.Values.Any(a => a.Id == id))
                throw new InvalidOperationException("Registro TAP incoerente. Verificare " + NameFor(n) + ".");
            result.Add(n, new(id, value[1]));
        }
        return result;
    }

    static List<Adapter> Adapters()
    {
        var list = new List<Adapter>();
        using var net = Registry.LocalMachine.OpenSubKey(Connections)
            ?? throw new InvalidOperationException("Inventario delle schede di rete non disponibile.");
        foreach (string key in net.GetSubKeyNames())
        {
            if (!Guid.TryParseExact(key, "B", out var id)) continue;
            using var conn = net.OpenSubKey(key + @"\Connection");
            if (conn != null)
                list.Add(new(id, conn.GetValue("Name") as string ?? "", conn.GetValue("PnpInstanceID") as string ?? ""));
        }
        return list;
    }

    // Verifica bidirezionale GUID -> nodo PnP -> driver -> GUID anche in caso di rinomina.
    static bool IsTapV9(Adapter a, out bool isolated)
    {
        isolated = false;
        if (!NetRoot(a.Instance)) return false;
        using var node = Registry.LocalMachine.OpenSubKey(SystemRoot + @"Enum\" + a.Instance);
        if (node == null || !IgnoreCase.Equals(node.GetValue("Service") as string, "tap0901")
            || node.GetValue("HardwareID") is not string[] hardware || !hardware.Contains("tap0901", IgnoreCase)
            || node.GetValue("Driver") is not string driver || !driver.StartsWith(NetClass + "\\", CI)
            || driver.Length != NetClass.Length + 5 || driver.AsSpan(NetClass.Length + 1).IndexOfAnyExceptInRange('0','9') >= 0)
            return false;
        using var device = Registry.LocalMachine.OpenSubKey(SystemRoot + @"Control\Class\" + driver);
        if (device == null || !IgnoreCase.Equals(device.GetValue("ComponentId") as string, "tap0901")
            || !IgnoreCase.Equals(device.GetValue("DriverDesc") as string, "TAP-Windows Adapter V9")
            || !Guid.TryParse(device.GetValue("NetCfgInstanceId") as string, out var guid) || guid != a.Id)
            return false;
        using var linkage = device.OpenSubKey("Linkage");
        isolated = linkage?.GetValue("UpperBind") is string[] bindings
            && bindings.Contains("Tcpip", IgnoreCase)
            && !bindings.Intersect(new[] { "NdisImPlatform", "MsBridge", "vms_pp", "VMSMP", "ms_implat" }, IgnoreCase).Any()
            && Convert.ToString(device.GetValue("MediaStatus", 0), CultureInfo.InvariantCulture) == "0";
        return true;
    }

    static string? BlockReason(Adapter a, Owner owner, NetworkInterface? nic, Link? link)
    {
        if (a.Id != owner.Id || !a.Instance.Equals(owner.Instance, CI) || !IsTapV9(a, out bool isolated))
            return "Identità PnP o driver TAP-Windows V9 non confermati.";
        if (string.IsNullOrWhiteSpace(a.Name) || a.Name.Equals("ABTSimulation", CI)
            || a.Name.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
            return "Nome riservato o incompatibile con QEMU.";
        if (CM_Locate_DevNodeW(out var dev, a.Instance, 0) != 0
            || CM_Get_DevNode_Status(out uint flags, out _, dev, 0) != 0
            || (flags & 0x8) == 0 || (flags & 0x400) != 0) // DN_STARTED, DN_HAS_PROBLEM
            return "TAP disabilitata o dispositivo non pronto.";
        if (nic == null || !a.Name.Equals(nic.Name, CI) || link == null)
            return "Configurazione di rete non verificata.";
        if (!isolated || (link.Flags & (0x100 | 0x200 | 0x2000)) != 0)
            return "TAP nel bridge, condivisa o non adatta alla simulazione IPv4 isolata.";
        // Nessun tentativo di apertura in inventario. Il driver V9 resetta lo stato
        // all'apertura. QEMU deve ottenere l'accesso esclusivo al momento dell'avvio.
        if (nic.OperationalStatus != OperationalStatus.Down || link.Status is not (0 or 7))
            return InUse;
        return null;
    }

    public static List<TapDevice> Scan()
    {
        var owners = Owners();
        var devices = Adapters();
        var result = new SortedDictionary<int, TapDevice>();
        foreach (var a in devices)
        {
            if (IsSlot(a.Name, out int n) && (!owners.TryGetValue(n, out var own) || own.Id != a.Id))
                result[n] = new(n, NameFor(n), "", "blocked", "Nome già assegnato a un’altra scheda di Windows.");
        }
        if (owners.Count == 0) return result.Values.ToList();

        var nics = NetworkInterface.GetAllNetworkInterfaces();
        Dictionary<Guid, Link> links;
        try { links = ReadConnections(); }
        catch (COMException)
        {
            // Conserva l'inventario ma non considerare libera una scheda con stato incerto.
            links = new();
        }
        foreach (var (n, own) in owners)
        {
            if (result.ContainsKey(n)) continue;
            string id = own.Id.ToString("D");
            var a = devices.FirstOrDefault(x => x.Id == own.Id);
            var nic = nics.FirstOrDefault(x => Guid.TryParse(x.Id, out var gid) && gid == own.Id);
            if (a == null)
            {
                bool absent = nic == null && links.Count != 0 && !links.ContainsKey(own.Id)
                    && CM_Locate_DevNodeW(out _, own.Instance, 0) == 0x0D; // CR_NO_SUCH_DEVNODE
                result[n] = absent
                    ? new(n, NameFor(n), id, "missing", "Interfaccia mancante.")
                    : new(n, NameFor(n), id, "blocked", "Identità della scheda non verificata.");
                continue;
            }
            string? why = IsSlot(a.Name, out int other) && other != n
                ? "Il nome della scheda coincide con il numero di un’altra TAP."
                : BlockReason(a, own, nic, links.GetValueOrDefault(own.Id));
            result[n] = new(n, a.Name, id, why == null ? "free" : "blocked", why);
        }
        return result.Values.ToList();
    }

    public static TapDevice Create(int number)
    {
        ValidateRequest(number, Guid.Empty);
        Elevate(number, Guid.Empty);
        return Scan().FirstOrDefault(d => d.Number == number && d.Status == "free")
            ?? throw new InvalidOperationException("Creazione completata ma TAP non pronta. Aggiornare l’inventario.");
    }

    public static void Remove(int number, string guid)
    {
        if (!Guid.TryParse(guid, out var id) || id == Guid.Empty)
            throw new InvalidOperationException("GUID TAP mancante o non valido.");
        ValidateRequest(number, id);
        Elevate(number, id);
    }

    static void ValidateRequest(int number, Guid remove)
    {
        if (!IsNumber(number)) throw new InvalidOperationException("Numero TAP fuori intervallo.");
        var slot = Scan().FirstOrDefault(t => t.Number == number);
        if (remove == Guid.Empty)
        {
            if (slot != null && slot.Status != "missing")
                throw new InvalidOperationException(slot.Reason ?? "La TAP esiste già.");
        }
        else if (slot == null || slot.Status != "free" || !IgnoreCase.Equals(slot.Guid, remove.ToString("D")))
            throw new InvalidOperationException("La TAP non risulta libera o la sua identità è cambiata.");
    }

    // Unico messaggio ammesso: progressivo Int32 + GUID. GUID vuoto significa
    // creazione. L'argomento CLI identifica solo la pipe, mai un comando o un nodo PnP.
    static void Elevate(int number, Guid remove)
    {
        string action = (remove == Guid.Empty ? "Creazione " : "Rimozione ") + NameFor(number);
        string phase = "apertura del canale locale";
        try
        {
            string nonce = Guid.NewGuid().ToString("N");
            using var pipe = new NamedPipeServerStream(PipePrefix + nonce, PipeDirection.Out, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            // Un'unità mappata (es. Z:) può mancare dopo il consenso UAC.
            // La risolviamo nella sessione dell'Helper, prima di chiedere l'elevazione.
            phase = "individuazione dell’Helper";
            string path = Projects.Canonical(Environment.ProcessPath!);
            if (!File.Exists(path))
                throw new InvalidOperationException("Eseguibile non accessibile. Avvia la GUI dal percorso UNC.");
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { "--tap-admin", nonce }
            };
            phase = "avvio dell’operazione con UAC";
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("Processo amministrativo non avviato.");
            phase = "connessione al processo amministrativo";
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var connect = pipe.WaitForConnectionAsync(timeout.Token);
            var exited = worker.WaitForExitAsync(timeout.Token);
            bool sent = false;
            try
            {
                if (System.Threading.Tasks.Task.WhenAny(connect, exited).GetAwaiter().GetResult() == connect)
                {
                    connect.GetAwaiter().GetResult();
                    if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != worker.Id)
                        throw new InvalidOperationException("Processo amministrativo inatteso.");
                    phase = "invio della richiesta TAP";
                    var message = new byte[20];
                    BitConverter.TryWriteBytes(message, number);
                    remove.TryWriteBytes(message.AsSpan(4));
                    pipe.Write(message);
                    sent = true;
                }
                else exited.GetAwaiter().GetResult();
            }
            catch (IOException) when (worker.WaitForExit(1500) && worker.ExitCode != 0)
            {
                // Il rifiuto del processo elevato può precedere la scrittura sulla pipe.
                // Conservare la causa specifica, anche se Windows ha già chiuso il canale.
            }
            phase = "configurazione di Windows";
            if (!worker.WaitForExit(90000))
                throw new InvalidOperationException("Configurazione ancora in corso. Aggiorna l’inventario prima di riprovare.");
            if (worker.ExitCode != 0) throw new InvalidOperationException(worker.ExitCode switch
            {
                11 => "Richiesta TAP non confermata dall’Helper.",
                12 => "Identità o disponibilità della TAP cambiate durante la richiesta.",
                13 => "Driver TAP-Windows V9 assente. Nessun pacchetto installato.",
                14 => "Configurazione della nuova interfaccia TAP non riuscita.",
                15 => "Impossibile rimuovere la TAP. Verificare se è ancora in uso.",
                16 => "Windows richiede un riavvio per completare l’operazione sulla TAP.",
                17 => "Operazione TAP già in corso.",
                18 => "Verificare il nodo TAP appena creato. Ripristino automatico non riuscito.",
                19 => "Identità del processo Helper non confermata dopo UAC. Verifica il percorso di avvio.",
                20 => "Registrazione della nuova TAP in Windows non riuscita.",
                21 => "Installazione dell’istanza del driver TAP-Windows V9 non riuscita.",
                22 => "Windows non ha reso disponibile la nuova TAP per la rinomina.",
                23 => "Windows non ha rinominato la nuova interfaccia.",
                24 => "La nuova TAP non risulta pronta per l’uso isolato.",
                25 => "Registrazione della proprietà della nuova TAP non riuscita.",
                _ => $"Il processo amministrativo è terminato con codice {worker.ExitCode}."
            });
            if (!sent) throw new InvalidOperationException("Richiesta non trasmessa all’operazione amministrativa.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException($"{action} annullata nella richiesta UAC.", ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new InvalidOperationException($"{action} — tempo scaduto durante {phase}.", ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            int code = ex is Win32Exception w ? w.NativeErrorCode : ex.HResult & 0xFFFF;
            throw new InvalidOperationException($"{action} — {phase} non riuscita (Windows {code}).", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException($"{action} — {ex.Message}", ex);
        }
    }

    // Confrontare i due eseguibili come li identifica il kernel. Il nome DOS
    // può essere Z:\... per un processo e \\vmware-host\... per l'altro.
    static string NativePath(Process process)
    {
        int length = 32768;
        var path = new StringBuilder(length);
        if (!QueryFullProcessImageNameW(process.Handle, 1, path, ref length) || length <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return path.ToString();
    }

    public static int RunElevated(string[] args)
    {
        try
        {
            if (args.Length != 2 || args[0] != "--tap-admin" || !Guid.TryParseExact(args[1], "N", out _))
                return 11;
            using var me = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator)) return 11;
            using var client = new NamedPipeClientStream(".", PipePrefix + args[1], PipeDirection.In,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            client.Connect(5000);
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out var parentId)) return 11;
            using var parent = Process.GetProcessById(parentId);
            using var self = Process.GetCurrentProcess();
            if (parent.SessionId != self.SessionId || parent.HasExited ||
                !IgnoreCase.Equals(NativePath(parent), NativePath(self))) return 19;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var msg = new byte[20];
            client.ReadExactlyAsync(msg, timeout.Token).AsTask().GetAwaiter().GetResult();
            int n = BitConverter.ToInt32(msg);
            var remove = new Guid(msg.AsSpan(4));
            if (!IsNumber(n)) return 11;

            using var gate = new Mutex(false, @"Global\ABTSimulationManager.TapDevices");
            try { if (!gate.WaitOne(0)) return 17; }
            catch (AbandonedMutexException) { }
            try
            {
                ValidateRequest(n, remove);
                return remove == Guid.Empty ? Install(n) : Uninstall(n, remove);
            }
            finally { gate.ReleaseMutex(); }
        }
        catch (InvalidOperationException) { return 12; }
        catch { return 11; }
    }

    static int Install(int n)
    {
        var prior = Adapters();
        // Dopo la disinstallazione da Gestione dispositivi, Control\Network può
        // conservare la connessione. SetupAPI può riusare il numero ROOT\NET.
        // Fotografare i nodi PRIMA di registrarne uno. Un errore di lettura non
        // vale come assenza. I GUID delle connessioni pregresse restano esclusi.
        using var root = Registry.LocalMachine.OpenSubKey(SystemRoot + @"Enum\ROOT\NET");
        if (root == null) return 20;
        var existingNodes = root.GetSubKeyNames().Select(id => @"ROOT\NET\" + id).ToHashSet(IgnoreCase);
        foreach (var a in prior)
            if (NetRoot(a.Instance) && CM_Locate_DevNodeW(out _, a.Instance, 0) != 0x0D)
                existingNodes.Add(a.Instance);
        if (!prior.Any(a => IsTapV9(a, out _))) return 13;
        string alias = NameFor(n);
        Guid cls = new(NetClass);
        var set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == -1) return 14;
        DeviceInfo info = new();
        bool undo = false, rollbackFailed = false;
        int result = 14, phase = 20;
        try
        {
            Require(SetupDiCreateDeviceInfoW(set, "net", ref cls, alias, IntPtr.Zero, 1, ref info));
            byte[] hw = Encoding.Unicode.GetBytes("tap0901\0\0");
            Require(SetupDiSetDeviceRegistryPropertyW(set, ref info, 1, hw, hw.Length)); // SPDRP_HARDWAREID
            Require(SetupDiCallClassInstaller(0x19, set, ref info)); // DIF_REGISTERDEVICE
            undo = true;
            var instance = new StringBuilder(512);
            Require(SetupDiGetDeviceInstanceIdW(set, ref info, instance, instance.Capacity, out _));
            string pnp = instance.ToString();
            Require(NetRoot(pnp) && !existingNodes.Contains(pnp));
            // Il driver deve essere già nello store. Mai aggiornare le altre istanze.
            phase = 21;
            Require(DiInstallDevice(IntPtr.Zero, set, ref info, IntPtr.Zero, 0, out var reboot));
            if (reboot) result = 16;
            else
            {
                // La voce in Control\Network può precedere la connessione Netman.
                // Attendere la disponibilità di entrambe prima della rinomina.
                phase = 22;
                var fresh = WaitForAdapter(a => a.Instance.Equals(pnp, CI)
                    && !prior.Any(old => old.Id == a.Id) && IsTapV9(a, out _)
                    && ReadConnections().TryGetValue(a.Id, out var link) && (link.Flags & 8) != 0);
                Require(!fresh.Name.Equals("ABTSimulation", CI));
                phase = 23;
                RenameNewTap(fresh, n);
                phase = 24;
                var owner = new Owner(fresh.Id, pnp);
                WaitForAdapter(a => a.Id == fresh.Id && a.Name == alias && a.Instance.Equals(pnp, CI)
                    && BlockReason(a, owner, NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(
                            nic => Guid.TryParse(nic.Id, out var id) && id == fresh.Id),
                        ReadConnections().GetValueOrDefault(fresh.Id)) == null);
                phase = 25;
                using var keys = Registry.LocalMachine.CreateSubKey(OwnersPath, true);
                keys.SetValue(alias, new[] { fresh.Id.ToString("D"), pnp }, RegistryValueKind.MultiString);
                undo = false;
                result = 0;
            }
        }
        catch { result = phase; }
        finally
        {
            // Il rollback usa esclusivamente l'elemento appena registrato in questo set.
            if (undo) rollbackFailed = !SetupDiCallClassInstaller(5, set, ref info);
            SetupDiDestroyDeviceInfoList(set);
        }
        return rollbackFailed ? 18 : result;
    }

    static Adapter WaitForAdapter(Func<Adapter, bool> predicate)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(25))
        {
            try
            {
                if (Adapters().FirstOrDefault(predicate) is { } a) return a;
            }
            catch (COMException) { } // Netman continua a inizializzare il nuovo dispositivo.
            Thread.Sleep(400);
        }
        throw new TimeoutException();
    }

    static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Verifica del dispositivo TAP non riuscita.");
    }

    static int Uninstall(int n, Guid target)
    {
        if (!Owners().TryGetValue(n, out var own) || own.Id != target) return 12;
        Guid cls = new(NetClass);
        var set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == -1) return 15;
        try
        {
            DeviceInfo info = new();
            if (!SetupDiOpenDeviceInfoW(set, own.Instance, IntPtr.Zero, 0, ref info)) return 15;
            ValidateRequest(n, target);
            // Verifica finale di esclusività solo sulla TAP di cui è stata chiesta la rimozione.
            using (var probe = CreateFileW(@"\\.\Global\" + target.ToString("B") + ".tap",
                0xc0000000, 0, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
                if (probe.IsInvalid) return 15;
            if (!DiUninstallDevice(IntPtr.Zero, set, ref info, 0, out var reboot)) return 15;
            if (reboot) return 16;
            using var records = Registry.LocalMachine.OpenSubKey(OwnersPath, true);
            records?.DeleteValue(NameFor(n), false);
            return 0;
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    // Lo stesso cmdlet di sistema già usato sul banco, applicato esclusivamente
    // al dispositivo del set SetupAPI appena creato. Nessun testo del browser
    // è interpretato come comando. Identità e nome viaggiano come dati separati.
    static void RenameNewTap(Adapter fresh, int number)
    {
        Require(IsNumber(number) && NetRoot(fresh.Instance) && fresh.Id != Guid.Empty);
        var system = Environment.SystemDirectory;
        var home = Path.Combine(system, @"WindowsPowerShell\v1.0");
        var launch = new ProcessStartInfo(Path.Combine(home, "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = system
        };
        launch.Environment["PSModulePath"] = Path.Combine(home, "Modules");
        launch.Environment["ABTSIM_NEW_GUID"] = fresh.Id.ToString("D");
        launch.Environment["ABTSIM_NEW_PNP"] = fresh.Instance;
        launch.Environment["ABTSIM_NEW_ALIAS"] = NameFor(number);
        launch.ArgumentList.Add("-NoLogo");
        launch.ArgumentList.Add("-NoProfile");
        launch.ArgumentList.Add("-NonInteractive");
        launch.ArgumentList.Add("-Command");
        launch.ArgumentList.Add("""
            $ErrorActionPreference = 'Stop'
            try {
                Import-Module -Name "$PSHOME\Modules\NetAdapter\NetAdapter.psd1"
                $target = [guid]$env:ABTSIM_NEW_GUID
                $alias = $env:ABTSIM_NEW_ALIAS
                if ($alias -cnotmatch '^ABTSimTAP[0-9]{2,4}$' -or $target -eq [guid]::Empty) { exit 1 }
                for ($i=0; $i -lt 12; $i++) {
                    $nic = @(NetAdapter\Get-NetAdapter -IncludeHidden | Where-Object {
                        $_.InterfaceGuid -and [guid]$_.InterfaceGuid -eq $target -and
                        $_.PnPDeviceID -eq $env:ABTSIM_NEW_PNP -and
                        $_.DriverDescription -eq 'TAP-Windows Adapter V9' -and $_.Name -ne 'ABTSimulation'
                    })
                    if ($nic.Count -eq 1) {
                        if ($nic[0].Name -eq $alias) { exit 0 }
                        try {
                            NetAdapter\Rename-NetAdapter -InputObject $nic[0] -NewName $alias -Confirm:$false
                            exit 0
                        } catch { if ($i -eq 11) { exit 3 } }
                    }
                    Start-Sleep -Milliseconds 400
                }
                exit 2
            } catch { exit 4 }
            """);
        using var child = Process.Start(launch) ?? throw new InvalidOperationException();
        if (!child.WaitForExit(25000))
        {
            child.Kill();
            child.WaitForExit();
            throw new TimeoutException();
        }
        Require(child.ExitCode == 0);
    }

    // Netman è consultato solo per lo stato e le capacità delle connessioni.
    static Dictionary<Guid, Link> ReadConnections()
    {
        lock (NetmanLock) return EnumerateConnections();
    }

    static Dictionary<Guid, Link> EnumerateConnections()
    {
        var connections = new Dictionary<Guid, Link>();
        var type = Type.GetTypeFromCLSID(new("BA126AD1-2166-11D1-B1D0-00805FC1270E"), true)!;
        var manager = (IManager)Activator.CreateInstance(type)!;
        try
        {
            manager.EnumConnections(0, out var enumerator);
            try
            {
                while (enumerator.Next(1, out var connection, out var count) == 0 && count == 1)
                {
                    try
                    {
                        connection.GetProperties(out var ptr);
                        ConnectionProperties p;
                        try { p = Marshal.PtrToStructure<ConnectionProperties>(ptr); }
                        finally { NcFreeNetconProperties(ptr); }
                        connections[p.Id] = new(p.Status, p.Flags);

                    }
                    finally { Marshal.ReleaseComObject(connection); }
                }
            }
            finally { Marshal.ReleaseComObject(enumerator); }
        }
        finally { Marshal.ReleaseComObject(manager); }

        return connections;
    }

    [ComImport, Guid("C08956A2-1CD3-11D1-B1C5-00805FC1270E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IManager { void EnumConnections(int flags, out IConnections connections); }

    [ComImport, Guid("C08956A0-1CD3-11D1-B1C5-00805FC1270E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnections { [PreserveSig] int Next(int n, out IConnection c, out int fetched); }

    [ComImport, Guid("C08956A1-1CD3-11D1-B1C5-00805FC1270E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnection
    {
        void Connect();
        void Disconnect();
        void Delete();
        void Duplicate([MarshalAs(UnmanagedType.LPWStr)] string name, out IConnection copy);
        void GetProperties(out IntPtr props);


    }

    [StructLayout(LayoutKind.Sequential)]
    struct ConnectionProperties { public Guid Id; public IntPtr Name, Device; public int Status, Media; public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfo
    {
        public int Size;
        public Guid Class;
        public uint DevInst;
        public IntPtr Reserved;
        public DeviceInfo() { Size = Marshal.SizeOf<DeviceInfo>(); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("netshell.dll")] static extern void NcFreeNetconProperties(IntPtr ptr);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int CM_Locate_DevNodeW(out uint node, string instance, int flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint node, int flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern bool QueryFullProcessImageNameW(IntPtr handle, int flags, StringBuilder path, ref int length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, int share, IntPtr security, int disposition, int flags, IntPtr template);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll")] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid cls, IntPtr owner);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid cls, string desc, IntPtr owner, int flags, ref DeviceInfo info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll")] static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo info, int prop, byte[] data, int length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll")] static extern bool SetupDiCallClassInstaller(int code, IntPtr set, ref DeviceInfo info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref DeviceInfo info, StringBuilder name, int capacity, out int length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string instance, IntPtr owner, int flags, ref DeviceInfo info);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("newdev.dll")] static extern bool DiInstallDevice(IntPtr owner, IntPtr set, ref DeviceInfo info, IntPtr driver, int flags, out bool reboot);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("newdev.dll")] static extern bool DiUninstallDevice(IntPtr owner, IntPtr set, ref DeviceInfo info, int flags, out bool reboot);
}
