using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AbtSim;

// File del servizio in Local.Root. Il temporaneo nasce già con permessi privati.
internal static class PrivateSettings
{
    const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal static void Save<T>(string file, T value)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            using (var output = new FileStream(tmp, new FileStreamOptions {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = Private
            })) {
                JsonSerializer.Serialize(output, value, Local.Json);
                output.Flush(true);
            }
            File.Move(tmp, file, true);
        } finally { File.Delete(tmp); }
    }

    internal static T? Load<T>(string file) where T : class
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        // Solo la prima installazione è senza file. Errori di accesso e dati
        // corrotti non devono riportare implicitamente la GUI sull'Helper locale.
        FileAttributes attr;
        try { attr = File.GetAttributes(file); }
        catch (FileNotFoundException) { return null; }
        if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("File di configurazione non valido.");
        using var input = File.OpenRead(file);
        if (File.GetUnixFileMode(input.SafeFileHandle) != Private)
            throw new InvalidDataException("Il file di configurazione richiede permessi 0600.");
        return JsonSerializer.Deserialize<T>(input, Local.Json) ?? throw new InvalidDataException();
    }
}

// Il chiamante serializza Select e Send e verifica l'identificativo della
// connessione. Il codice di abbinamento rimane sul server della GUI.
internal sealed class RemoteClient
{
    const int Protocol = 3, DefaultPort = 47890;
    internal const int InventorySeconds = 15;
    const string UnknownOutcome = "Verifica lo stato della AS prima di riprovare.";
    static readonly string FilePath = Path.Combine(Local.Profile, "gui-helper.json");
    sealed record Endpoint(string Ip, int Port, string Code)
    {
        public override string ToString() => $"{Ip}:{Port}";
    }
    sealed record Settings([property: JsonRequired] bool Remote, [property: JsonRequired] Endpoint? Endpoint);
    Settings settings = new(false, null);
    bool broken;
    internal string Id { get; private set; } = Guid.NewGuid().ToString("N");
    internal bool IsLocal => !broken && !settings.Remote;

    internal RemoteClient()
    {
        try {
            var saved = PrivateSettings.Load<Settings>(FilePath);
            if (saved == null) return;
            if (saved.Endpoint != null) Decode(saved.Endpoint);
            else if (saved.Remote) throw new InvalidDataException();
            settings = saved;
        } catch { broken = true; }
    }

    internal Answer Info() => new(true, new {
        mode = IsLocal ? "local" : "remote", ip = settings.Endpoint?.Ip ?? "",
        port = settings.Endpoint?.Port ?? DefaultPort, paired = settings.Endpoint != null, connectionId = Id
    });

    internal async Task<Answer> Select(Request req, CancellationToken cancel)
    {
        var endpoint = settings.Endpoint;
        if (req.Mode == "remote") {
            string ip = req.DeviceId?.Trim() ?? "";
            int port = req.Number ?? DefaultPort;
            string code = req.Value?.Trim() ?? "";
            if (code.Length == 0 && endpoint?.Ip == ip && endpoint.Port == port) code = endpoint.Code;
            if (code.Length == 0) return new(false, null, "Inserisci il codice di abbinamento dell’Helper.", 400);
            endpoint = new(ip, port, code);
            var check = await Call(endpoint, new("hello", Protocol: Protocol), cancel);
            if (!check.Ok) return check;
            if (check.Data is not JsonElement { ValueKind: JsonValueKind.Object } obj ||
                !obj.TryGetProperty("protocol", out var field) || field.ValueKind != JsonValueKind.Number ||
                !field.TryGetInt32(out int protocol) || protocol != Protocol)
                return new(false, null, "Versione dell’Helper remoto non compatibile.", 409);
        } else if (req.Mode != "local") return new(false, null, "Scegli Locale o Remoto.", 400);

        var next = new Settings(req.Mode == "remote", endpoint);
        cancel.ThrowIfCancellationRequested();
        try { PrivateSettings.Save(FilePath, next); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return new(false, null, "Impossibile salvare la connessione. Verifica spazio e permessi della GUI.", 500);
        }
        settings = next;
        broken = false;
        Id = Guid.NewGuid().ToString("N");
        return Info();
    }

    internal Task<Answer> Send(Request cmd, CancellationToken cancel,StationHttp? transfer=null)
    {
        if (broken || !settings.Remote || settings.Endpoint == null)
            return Task.FromResult(new Answer(false, null, "Riconfigura il collegamento dell’Helper.", 503));
        if (SimulationProject.IsRemote(cmd.ProjectId) || cmd.Op is not ("status" or "start" or "stop" or "pause"
            or "resume" or "restart" or "reset" or "pin" or "export" or "import" or "network" or "createTap" or "removeTap" or "autoStartSet"
            or "setStationProfile" or "setStationTuning" or "pauseProject" or "resumeProject" or "stopProject" or "restartProject" or "startProject" or "startAllProject"))
            return Task.FromResult(new Answer(false, null, "Operazione disponibile solo nella GUI locale.", 403));
        return Call(settings.Endpoint, cmd with {
            Protocol = Protocol, ConnectionId = null, User = null, Remember = false,
            Value = cmd.Op=="network" && cmd.Mode is "addressAdd" or "addressRemove" ? cmd.Value : null
        }, cancel,transfer);
    }

    static IPAddress Address(string input)
    {
        if (!IPAddress.TryParse(input, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
            ip.ToString() != input || ip.GetAddressBytes()[0] is 0 or 127 or >= 224)
            throw new OperatorError("Indica un singolo IPv4 della rete locale.");
        return ip;
    }

    // Formato Windows e Linux: [IPv4 autorizzato della GUI/]impronta SHA-256.token
    static (IPEndPoint peer, IPAddress? selected, byte[] pin, string token) Decode(Endpoint target)
    {
        if (target.Port is < 1024 or > 65535) throw new OperatorError("Indica una porta tra 1024 e 65535.");
        var peer = new IPEndPoint(Address(target.Ip), target.Port);
        string code = target.Code;
        int slash = code.IndexOf('/');
        var selected = slash < 0 ? null : Address(code[..slash]);
        code = code[(slash + 1)..];
        if (code.Length != 129 || code[64] != '.' || !code[..64].All(char.IsAsciiHexDigit) ||
            !code[65..].All(char.IsAsciiHexDigit)) throw new OperatorError("Codice di abbinamento non valido.");
        return (peer, selected, Convert.FromHexString(code[..64]), code[65..].ToUpperInvariant());
    }

    // Stessi criteri di RemoteTransport su Windows. Su Linux non è disponibile
    // DuplicateAddressDetectionState. Escludere rete, broadcast e host locale.
    static bool SameLink(IPAddress local, IPAddress peer, int prefix)
    {
        if (prefix is < 1 or > 30 || local.GetAddressBytes()[0] is 0 or 127 or >= 224) return false;
        uint a = BinaryPrimitives.ReadUInt32BigEndian(local.GetAddressBytes());
        uint b = BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes());
        uint hosts = uint.MaxValue >> prefix;
        return ((a ^ b) & ~hosts) == 0 && (a & hosts) != 0 && (a & hosts) != hosts &&
            (b & hosts) != 0 && (b & hosts) != hosts;
    }

    internal static IPAddress Source(IPAddress peer, IPAddress? selected = null)
    {
        if (peer.AddressFamily != AddressFamily.InterNetwork || peer.GetAddressBytes()[0] is 0 or 127 or >= 224)
            throw new OperatorError("Indica un singolo IPv4 della rete locale.");
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        if (addresses.Any(a => a.Address.Equals(peer)))
            throw new OperatorError("Usa un indirizzo remoto diverso dagli indirizzi di questa macchina.");
        var candidates = addresses.Where(a => (selected == null || selected.Equals(a.Address)) &&
            SameLink(a.Address, peer, a.PrefixLength)).OrderByDescending(a => a.PrefixLength).ToArray();
        if (candidates.Length == 0)
            throw new OperatorError("Verifica che gli IPv4 della GUI e dell’Helper siano sulla stessa sottorete attiva.");
        if (candidates.Length > 1 && candidates[0].PrefixLength == candidates[1].PrefixLength)
            throw new OperatorError("Più IPv4 locali compatibili. Usa il codice completo con l’IP della GUI autorizzata.");
        return candidates[0].Address;
    }

    static async Task<Answer> Call(Endpoint target, Request request, CancellationToken cancel,StationHttp? transfer=null)
    {
        bool pinFailed = false, verified = false;
        try {
            var (peer, selected, pin, token) = Decode(target);
            var local = Source(peer.Address, selected);
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(request, Local.Json);
            if (body.Length > Program.ApiLimit) return new(false, null, "Progetto troppo grande per l’Helper remoto.", 413);
            int connections = 0;
            using var handler = new SocketsHttpHandler {
                UseProxy = false, UseCookies = false, AllowAutoRedirect = false,
                MaxResponseHeadersLength = 16, ConnectTimeout = TimeSpan.FromSeconds(8),
                ConnectCallback = async (_, ct) => {
                    // Non ripetere il comando se si perde la connessione.
                    if (Interlocked.Increment(ref connections) != 1) throw new IOException();
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try {
                        socket.Bind(new IPEndPoint(local, 0));
                        await socket.ConnectAsync(peer, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    } catch { socket.Dispose(); throw; }
                },
                SslOptions = new SslClientAuthenticationOptions {
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, AllowTlsResume = false,
                    CertificateChainPolicy = new X509ChainPolicy {
                        DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck
                    },
                    RemoteCertificateValidationCallback = (_, cert, _, _) => {
                        pinFailed = cert is not X509Certificate2 c || DateTime.Now < c.NotBefore || DateTime.Now > c.NotAfter ||
                            !CryptographicOperations.FixedTimeEquals(pin, c.GetCertHash(HashAlgorithmName.SHA256));
                        verified = !pinFailed;
                        return verified;
                    }
                }
            };
            using var http = new HttpClient(handler) {
                Timeout = TimeSpan.FromSeconds(transfer!=null || request.Op is "import" or "export"
                    ? 850 : request.Op switch { "hello" => 10, "status" => InventorySeconds, "start" => 465, _ => 200 }),
                MaxResponseContentBufferSize = 4 * 1024 * 1024
            };
            using var message = new HttpRequestMessage(HttpMethod.Post, $"https://{peer}/v1/request") {
                Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(body)
            };
            message.Headers.ConnectionClose = true;
            message.Headers.Authorization = new("Bearer", token);
            if(transfer!=null)return await transfer.Relay(http,message,body,cancel);
            message.Content.Headers.ContentType = new("application/json");
            using var response = await http.SendAsync(message, cancel);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                return new(false, null, "Accesso negato. Verifica codice e IP della GUI autorizzata.", 403);
            if (request.Op=="status" && response.StatusCode==HttpStatusCode.GatewayTimeout)
                return new(false,null,"Tempo di attesa dell’inventario scaduto.",504);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
                return new(false, null, "L’Helper remoto non ha confermato il comando. " + UnknownOutcome, 502);
            var bytes = await response.Content.ReadAsByteArrayAsync(cancel);
            return JsonSerializer.Deserialize<Answer>(bytes, Local.Json) ?? throw new JsonException();
        } catch (OperatorError e) {
            return new(false, null, e.Message, 400);
        } catch (OperationCanceledException) {
            if (request.Op=="status") return verified && !cancel.IsCancellationRequested
                ? new(false,null,"Tempo di attesa dell’inventario scaduto.",504)
                : new(false,null,"Helper remoto non raggiungibile.",503);
            return new(false, null, "Operazione interrotta o tempo di attesa scaduto. " + UnknownOutcome, 504);
        } catch (HttpRequestException) when (pinFailed) {
            return new(false, null, "Certificato dell’Helper diverso o scaduto. Verifica l’abbinamento.", 503);
        } catch (Exception e) when (e is HttpRequestException or SocketException or NetworkInformationException or JsonException or IOException) {
            return new(false, null, "Helper remoto non raggiungibile. Verifica IP, porta e connessione HTTPS. " + UnknownOutcome, 503);
        }
    }
}
