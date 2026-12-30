using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal sealed record VmCommand(string Op, string Token, string? Id = null, string? Model = null,
    string? Key = null, int Protocol = 1)
{
    public override string ToString() => Op;
}

internal sealed record VmReply(bool Ok, string State, int Pid, string? Error = null, string? Token = null,
    string? Id = null, int Protocol = 1, bool ForceStop = false)
{
    public override string ToString() => State;
}

// Una socket di systemd per TAP. Il servizio mantiene l'unico riferimento a Vm
// e al monitor QMP. L'uscita dell'Helper chiude solo la connessione di comando.
internal static class VmHost
{
    const int Protocol = 1, Listener = 3, MaxFrame = 32768;
    const string DirectoryPath = "/run/abt-vm";
    static string Number(int tap) => tap.ToString("D2",CultureInfo.InvariantCulture);
    static string PathFor(int tap) => $"{DirectoryPath}/{Number(tap)}.sock";
    static VmReply Failure(string message) => new(false,"fault",0,message);
    static readonly VmReply Stopped = new(true,"stopped",0);

    // Non usare Bind, Shutdown o Unlink sulla socket di ascolto. Il descrittore
    // originale resta a PID 1, comprese le richieste in coda quando usciamo.
    const int F_SETFD = 2, FD_CLOEXEC = 1, SOCK_CLOEXEC = 0x80000, POLLIN = 1;
    const int SOL_SOCKET = 1, SO_TYPE = 3, SO_PEERCRED = 17, SO_ACCEPTCONN = 30;
    [StructLayout(LayoutKind.Sequential)]
    struct PollFd { internal int File; internal short Events, Ready; }

    [DllImport("libc",SetLastError=true)] static extern int fcntl(int fd, int command, int arg);
    [DllImport("libc",SetLastError=true)] static extern int getsockname(int fd, [Out] byte[] address, ref uint length);
    [DllImport("libc",SetLastError=true)] static extern int getsockopt(int fd, int level, int name, [Out] byte[] value, ref uint length);
    [DllImport("libc",SetLastError=true)] static extern int poll(ref PollFd fds, nuint count, int timeout);
    [DllImport("libc",SetLastError=true)] static extern int accept4(int fd, IntPtr address, IntPtr length, int flags);
    [DllImport("libc")] static extern uint geteuid();

    static bool IsTapOwner(string owner)=>owner==geteuid().ToString(CultureInfo.InvariantCulture);

    // L'Helper non dispone di privilegi per spostare interfacce.
    internal static string? CheckTap(BridgeInfo network,string name, bool owned)
    {
        if(network.Issue!=null)return network.Issue;
        string path = "/sys/class/net/" + name;
        if (!Directory.Exists(path)) return "TAP mancante";
        try {
            string Read(string field) => File.ReadAllText(Path.Combine(path, field)).Trim();
            if (Read("ifalias")!="abt-sim" || !IsTapOwner(Read("owner")) ||
                (Convert.ToInt32(Read("tun_flags"), 16) & 2) == 0 ||
                Read("master/ifindex") != File.ReadAllText($"/sys/class/net/{network.DeviceId}/ifindex").Trim())
                return "TAP esterna al bridge " + network.DeviceId;
            if ((Convert.ToInt32(Read("flags"), 16) & 1) == 0)
                return "TAP disabilitata";
            if (!owned && Read("carrier") != "0") return "TAP già occupata";
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or OverflowException) {
            return "Impossibile verificare la TAP";
        }
    }

    static byte[] Option(int fd, int option, int size)
    {
        var data = new byte[size];
        uint length = (uint)size;
        if (getsockopt(fd,SOL_SOCKET,option,data,ref length) != 0 || length != size)
            throw new IOException();
        return data;
    }

    static bool TrustedPeer(Socket socket, bool client)
    {
        // SO_PEERCRED lato client identifica chi ha creato la socket (systemd),
        // lato server identifica il processo che si è connesso (l'Helper).
        byte[] credentials = Option(socket.Handle.ToInt32(),SO_PEERCRED,12);
        int pid = BitConverter.ToInt32(credentials,0);
        uint uid = BitConverter.ToUInt32(credentials,4);
        return client ? pid == 1 && uid == 0 : pid > 1 && uid == geteuid();
    }

    static void CheckPath(int tap)
    {
        if (!OperatingSystem.IsLinux() || tap is < 1 or > TapPool.Maximum) throw new IOException();
        var path = PathFor(tap);
        if (new DirectoryInfo(DirectoryPath).LinkTarget != null || new FileInfo(path).LinkTarget != null ||
            (File.GetUnixFileMode(DirectoryPath) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 ||
            File.GetUnixFileMode(path) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new IOException();
    }

    internal static bool Ready(int tap)
    {
        try { CheckPath(tap); return true; }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){ return false; }
    }

    static void CheckActivation(int tap)
    {
        CheckPath(tap);
        if (Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString(CultureInfo.InvariantCulture) ||
            Environment.GetEnvironmentVariable("LISTEN_FDS") != "1" || fcntl(Listener,F_SETFD,FD_CLOEXEC) != 0 ||
            BitConverter.ToInt32(Option(Listener,SO_TYPE,4)) != 1 || BitConverter.ToInt32(Option(Listener,SO_ACCEPTCONN,4)) != 1)
            throw new IOException();

        var endpoint = new byte[110]; // sockaddr_un su Linux
        uint length = (uint)endpoint.Length;
        var path = Encoding.UTF8.GetBytes(PathFor(tap));
        if (getsockname(Listener,endpoint,ref length) != 0 || BitConverter.ToUInt16(endpoint) != 1 ||
            length != 2 + path.Length + 1 || endpoint[2 + path.Length] != 0 ||
            !endpoint.AsSpan(2,path.Length).SequenceEqual(path))
            throw new IOException();
        foreach (var name in new[] {"LISTEN_PID","LISTEN_FDS","LISTEN_FDNAMES"})
            Environment.SetEnvironmentVariable(name,null);
    }

    static void Validate(VmCommand cmd)
    {
        Local.Require(cmd.Protocol == Protocol && cmd.Op is "start" or "status" or "pause" or "resume" or "restart" or "stop" or "forceStop",
            "Comando del controllore VM non valido.");
        Local.Require(cmd.Token is {Length:32} && Guid.TryParseExact(cmd.Token,"N",out _) &&
            (cmd.Op == "status" && cmd.Id == null || cmd.Id is {Length:64} && cmd.Id.All(char.IsAsciiHexDigitUpper)),
            "Identità della VM non valida.");
        Local.Require(cmd.Op == "start" ? cmd.Model != null && cmd.Key != null : cmd.Model == null && cmd.Key == null,
            "Parametri del comando VM non validi.");
    }

    // Un comando e una risposta per connessione. Il limite temporale copre
    // l'intero frame, anche se il client si arresta a metà della scrittura.
    static void ReadAll(Socket socket, Span<byte> data, long deadline)
    {
        while (!data.IsEmpty) {
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) throw new TimeoutException();
            socket.ReceiveTimeout = (int)remaining;
            int n = socket.Receive(data,SocketFlags.None);
            if (n <= 0) throw new EndOfStreamException();
            data = data[n..];
        }
    }

    static T Read<T>(Socket socket, int timeout) where T : class
    {
        long deadline = Environment.TickCount64 + timeout;
        Span<byte> length = stackalloc byte[4];
        ReadAll(socket,length,deadline);
        int count = BinaryPrimitives.ReadInt32BigEndian(length);
        if (count is <= 0 or > MaxFrame) throw new InvalidDataException();
        var data = new byte[count];
        try {
            ReadAll(socket,data,deadline);
            return JsonSerializer.Deserialize<T>(data,Local.Json) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    static void WriteAll(Socket socket, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty) {
            int n = socket.Send(data,SocketFlags.None);
            if (n <= 0) throw new EndOfStreamException();
            data = data[n..];
        }
    }

    static void Write<T>(Socket socket, T message)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(message,Local.Json);
        try {
            if (data.Length > MaxFrame) throw new InvalidDataException();
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length,data.Length);
            socket.SendTimeout = 2000;
            WriteAll(socket,length);
            WriteAll(socket,data);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static VmReply Call(int tap, VmCommand cmd)
    {
        try {
            Validate(cmd);
            CheckPath(tap);
            using var socket = new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            using var timeout = new CancellationTokenSource(2000);
            socket.ConnectAsync(new UnixDomainSocketEndPoint(PathFor(tap)),timeout.Token).AsTask().GetAwaiter().GetResult();
            if (!TrustedPeer(socket,client:true)) throw new IOException();
            Write(socket,cmd);
            var reply = Read<VmReply>(socket,cmd.Op switch {
                "start" => 195000, "status" => 3500, "stop" => 15000, _ => 25000
            });
            if (reply.Protocol != Protocol) throw new InvalidDataException();
            if (!reply.Ok) return Failure(reply.Error ?? "Comando VM non riuscito.");
            if (reply.State == "stopped" && reply.Pid == 0 && reply.Token == null && reply.Id == null)
                return Stopped;
            if (reply.State is not ("running" or "paused" or "fault") || reply.Pid <= 1 ||
                reply.Token != cmd.Token || reply.Id == null || reply.Id != cmd.Id) throw new InvalidDataException();
            return reply;
        }
        catch (OperatorError e) { return Failure(e.Message); }
        catch { return Failure("Controllore VM non raggiungibile. Verificare lo stato prima di riprovare."); }
    }

    // Le richieste sono serializzate per TAP. Conserviamo l'identità della
    // sessione e mai il comando di avvio con la chiave della base.
    sealed class Session(int tap) : IDisposable
    {
        Vm? machine;
        bool forceStop;
        string? token, id;
        string State {
            get {
                string state = machine?.State ?? "stopped";
                if (machine != null && state == "stopped") Dispose();
                return state;
            }
        }
        internal bool Running => State != "stopped";

        internal VmReply Execute(VmCommand cmd)
        {
            Validate(cmd);
            if (!Running) {
                if (cmd.Op is "status" or "stop" or "forceStop" or "resume") return Stopped;
                Local.Require(cmd.Op == "start","VM non in esecuzione.");
                var disk = DataPaths.RegisteredDisk(cmd.Id!,cmd.Token,tap,cmd.Model!,out var lease,out var firmware);
                machine = Vm.Start(Local.BaseDisk,RuntimeStore.Kernel,disk,cmd.Model!,
                    SimulationProject.VmMac(cmd.Id!),"ABTSimTAP" + Number(tap),cmd.Key!,lease.Creating,firmware,
                    lease.Profile,lease.Cache256,lease.CpuSlot,lease.SecondCpuSlot,lease.FinCache,lease.FinCacheMinutes);
                token = cmd.Token;
                id = cmd.Id;
            } else {
                Local.Require(cmd.Id == id && cmd.Token == token,"La TAP appartiene a un’altra sessione.");
                switch (cmd.Op) {
                    case "status": break;
                    case "pause": machine!.Pause(); break;
                    case "resume": machine!.Resume(); break;
                    case "restart": machine!.Restart(); break;
                    case "stop":
                        try{machine!.Stop();}
                        catch(OperatorError){
                            forceStop=Running;
                            if(forceStop)throw new OperatorError("QEMU è ancora attiva. Premi Ferma per confermare la chiusura forzata.");
                        }
                        break;
                    case "forceStop":
                        Local.Require(forceStop,"Provare prima Ferma.");
                        machine!.ForceStop();
                        break;
                    default: throw new OperatorError("VM già attiva.");
                }
            }
            string state = State;
            return state == "stopped" ? Stopped : new(true,state,machine!.Pid,Token:token,Id:id,ForceStop:forceStop);
        }

        internal void Serve(Socket peer)
        {
            if (!TrustedPeer(peer,client:false)) return;
            VmReply reply;
            try { reply = Execute(Read<VmCommand>(peer,3000)); }
            catch (OperatorError e) { reply = Failure(e.Message); }
            catch { reply = Failure("Richiesta o risposta della VM non valida."); }
            Write(peer,reply);
        }

        public void Dispose()
        {
            machine?.Dispose();
            machine = null;
            forceStop=false;
            id = token = null;
        }
    }

    internal static int Run(int tap)
    {
        try {
            CheckActivation(tap);
            using var stopping = new CancellationTokenSource();
            using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM,
                context => { context.Cancel = true; stopping.Cancel(); });
            using var session = new Session(tap);
            var fd = new PollFd {File=Listener, Events=POLLIN};
            long idleEnd = Environment.TickCount64 + 3000;
            while (!stopping.IsCancellationRequested) {
                // Dopo Ferma o uscita spontanea, servire prima le richieste già
                // accodate. Quelle successive riattivano il servizio via systemd.
                bool exiting = !session.Running && Environment.TickCount64 >= idleEnd;
                int ready = poll(ref fd,1,exiting ? 0 : 250);
                if (stopping.IsCancellationRequested) break;
                if (ready == 0) {
                    if (exiting) break;
                    continue;
                }
                if (ready < 0 && Marshal.GetLastPInvokeError() == 4) continue; // EINTR
                if (ready < 0 || (fd.Ready & POLLIN) == 0) throw new IOException();
                int handle = accept4(Listener,IntPtr.Zero,IntPtr.Zero,SOCK_CLOEXEC);
                if (handle < 0) {
                    if (Marshal.GetLastPInvokeError() is 4 or 11 or 103) continue;
                    throw new IOException();
                }
                using var owner = new SafeSocketHandle((IntPtr)handle,ownsHandle:true);
                try {
                    using var peer = new Socket(owner);
                    session.Serve(peer);
                }
                catch {
                    // L'Helper può essere stato aggiornato o disconnesso anche
                    // durante l'avvio. La VM continua fino a Ferma o SIGTERM.
                }
            }
            return 0;
        }
        catch { return 1; }
    }
}
