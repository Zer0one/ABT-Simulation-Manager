using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AbtSim;

// Il canale HTTPS è facoltativo. La configurazione passa sempre dalla socket
// Unix e resta disponibile anche se l'indirizzo salvato non è più assegnato.
internal sealed class HelperListener : IAsyncDisposable
{
    const int Protocol = 3, DefaultPort = 47890, GuiPort = 47891;
    const int ReplyLimit = 4 * 1024 * 1024;
    sealed record Access(string Ip, int Port, string Client, string Token, bool Enabled)
    {
        public override string ToString() => $"{Ip}:{Port}";
    }
    sealed record Binding(WebApplication Server, IPAddress Local, IPAddress Peer, byte[] Authorization);

    readonly IPAddress management;
    readonly X509Certificate2 certificate;
    readonly Func<Request,Answer> execute;
    readonly Func<Request,string,Answer> transfer;
    readonly Action clearRemote;
    readonly string configDirectory;
    static string file => Path.Combine(Local.Root, "helper-access.json");
    readonly SemaphoreSlim settings = new(1,1);
    // Più richieste della GUI autorizzata possono operare in parallelo.
    // Solo la rotazione/revoca del client richiede accesso esclusivo.
    readonly ReaderWriterLockSlim dispatch = new();
    volatile Binding? current;
    Access access;
    string revision = Guid.NewGuid().ToString("N");
    string? issue;
    bool started, closed;

    internal HelperListener(IPAddress ip, X509Certificate2 cert, Func<Request,Answer> execute,
        Action clearRemote, string configDirectory, Func<Request,string,Answer> transfer)
    {
        management = ip;
        certificate = cert;
        this.execute = execute;
        this.transfer = transfer;
        this.clearRemote = clearRemote;
        this.configDirectory = configDirectory;
        access = new(ip.ToString(), DefaultPort, "", "", false);
    }

    string[] Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).Prepend(management)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes()[0] is > 0 and < 224 and not 127)
        .Select(a => a.ToString()).Distinct().ToArray();

    Access Load()
    {
        // Anche la revoca è persistente: un vecchio file client non deve
        // riattivare un abbinamento disabilitato dalla GUI.
        var saved = PrivateSettings.Load<Access>(file);
        if (saved != null) return saved;
        var client = Path.Combine(configDirectory,"client");
        if (!File.Exists(client)) return access;
        return new(management.ToString(), DefaultPort, File.ReadAllText(client).Trim(),
            File.ReadAllText(Path.Combine(configDirectory,"pair-token")).Trim().ToUpperInvariant(), true);
    }

    internal async Task StartAsync()
    {
        await settings.WaitAsync();
        try {
            if (started || closed) return;
            started = true;
            var saved = Load();
            Local.Require(saved.Ip != null && saved.Client != null && saved.Token != null,
                "Impostazioni dell’Helper incomplete.");
            access = saved;
            if (saved.Enabled) await Apply(saved, persist:false);
        }
        catch (Exception e) { issue = Local.Error(e); }
        finally { settings.Release(); }
    }

    static IPAddress Address(string value)
    {
        if (!IPAddress.TryParse(value, out var ip) || ip.ToString() != value ||
            ip.AddressFamily != AddressFamily.InterNetwork || ip.GetAddressBytes()[0] is 0 or 127 or >= 224)
            throw new OperatorError("Indicare un solo IPv4 della rete locale.");
        return ip;
    }

    bool Active()
    {
        var binding = current;
        if (binding == null) return false;
        try { return RemoteClient.Source(binding.Peer, binding.Local).Equals(binding.Local); }
        catch (Exception e) when (e is OperatorError or NetworkInformationException) { return false; }
    }

    internal async Task<Answer> WithSettings(Func<Answer> run)
    {
        await settings.WaitAsync();
        try { return run(); }
        finally { settings.Release(); }
    }

    internal async Task<Answer> ExecuteAsync(Request req)
    {
        await settings.WaitAsync();
        try {
            Local.Require(!closed && started, "Helper non disponibile.");
            Local.Require(req.Op is "accessInfo" or "accessSet" or "accessCode", "Comando non disponibile.");
            if (req.Op != "accessInfo")
                Local.Require(req.Revision == revision, "Impostazioni cambiate. Riaprire il pannello dell’Helper.");
            if (req.Op == "accessCode") {
                Local.Require(Active(), "Attivare prima il collegamento remoto.");
                var pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
                return new(true, new {code = access.Client + "/" + pin + "." + access.Token});
            }
            if (req.Op == "accessSet") {
                Local.Require(req.Mode is "enabled" or "disabled", "Scelta di accesso non valida.");
                if (req.Mode == "disabled")
                    await Apply(access with {Enabled=false, Token=""}, persist:true);
                else {
                    string ip = req.DeviceId?.Trim() ?? "", client = req.Value?.Trim() ?? "";
                    int port = req.Number ?? DefaultPort;
                    bool same = access.Enabled && access.Ip == ip && access.Client == client && access.Port == port;
                    var token = same && !req.Force && ValidToken(access.Token) ? access.Token :
                        Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    await Apply(new(ip,port,client,token,true), persist:true);
                }
            }
            bool active = Active();
            return new(true, new {access.Enabled, active, access.Ip, access.Port, access.Client,
                addresses=Addresses(), revision, issue=issue ?? (access.Enabled && !active
                    ? "Indirizzo non più disponibile. Verifica e riapplica le impostazioni." : null)});
        }
        catch (Exception e) { return new(false,null,Local.Error(e),400); }
        finally { settings.Release(); }
    }

    static bool ValidToken(string token) => token.Length == 64 && token.All(char.IsAsciiHexDigit);

    async Task Apply(Access next, bool persist)
    {
        var previous = current;
        Binding? candidate = null;
        WebApplication? opening = null;
        try {
            if (next.Enabled) {
                Local.Require(next.Port is >= 1024 and <= 65535 && next.Port != GuiPort,
                    "Seleziona una porta tra 1024 e 65535 diversa dalla porta della GUI (47891).");
                var local = Address(next.Ip);
                var peer = Address(next.Client);
                Local.Require(RemoteClient.Source(peer,local).Equals(local), "Indirizzi non sulla stessa rete.");
                Local.Require(ValidToken(next.Token), "Codice di abbinamento non valido. Generane uno nuovo.");
                // Prima di sostituire la configurazione verifichiamo il bind
                // sulla nuova porta. Per cambiare solo il codice basta lo scambio sotto.
                bool reuse = previous != null && access.Ip == next.Ip && access.Port == next.Port;
                var server = reuse ? previous!.Server : (opening = await Listen(local,next.Port));
                candidate = new(server, local, peer, Encoding.ASCII.GetBytes("Bearer " + next.Token));
            }
            if(!dispatch.TryEnterWriteLock(500))
                throw new OperatorError("Attendere la fine dei comandi remoti prima di modificare l’accesso.");
            try {
                if (persist) {
                    if (!next.Enabled || next.Client != access.Client || next.Token != access.Token) clearRemote();
                    PrivateSettings.Save(file,next);
                }
                access = next;
                current = candidate;
                issue = null;
                revision = Guid.NewGuid().ToString("N");
            }
            finally { dispatch.ExitWriteLock(); }
        }
        catch {
            if (opening != null) await Stop(opening);
            throw;
        }
        if (previous != null && previous.Server != candidate?.Server) await Stop(previous.Server);
    }

    async Task<WebApplication> Listen(IPAddress local, int port)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions {
            Args=[], ApplicationName=typeof(HelperListener).Assembly.GetName().Name
        });
        builder.Logging.ClearProviders();
        builder.Services.AddRoutingCore();
        builder.WebHost.UseKestrelCore().UseKestrelHttpsConfiguration().ConfigureKestrel(k => {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = 8;
            k.Limits.MaxRequestBodySize = Program.ApiLimit;
            k.Limits.MaxRequestHeadersTotalSize = 8192;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(8);
            k.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(5);
            k.Listen(local,port,listener => {
                listener.Protocols = HttpProtocols.Http1;
                listener.Use(next => connection => current is { } binding &&
                    binding.Local.Equals(local) && connection.RemoteEndPoint is IPEndPoint remote &&
                    binding.Peer.Equals(remote.Address) ? next(connection) : Task.CompletedTask);
                listener.UseHttps(https => {
                    https.ServerCertificate = certificate;
                    https.SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13;
                    https.HandshakeTimeout = TimeSpan.FromSeconds(6);
                });
            });
        });
        var app = builder.Build();
        try {
            app.Run(ctx => Receive(ctx,app));
            await app.StartAsync();
            return app;
        }
        catch {
            await app.DisposeAsync();
            throw new OperatorError("Avvio HTTPS non riuscito. Verificare IPv4, porta e certificato dell’Helper.");
        }
    }

    static bool ProxyHeader(string name) =>
        name.Equals("Origin",StringComparison.OrdinalIgnoreCase) || name.Equals("Via",StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Forwarded",StringComparison.OrdinalIgnoreCase) || name.Equals("X-Real-IP",StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("X-Forwarded-",StringComparison.OrdinalIgnoreCase) || name.StartsWith("Proxy-",StringComparison.OrdinalIgnoreCase);

    async Task Receive(HttpContext ctx, WebApplication server)
    {
        var binding = current;
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.CacheControl = "no-store";
        res.Headers.Connection = "close";
        if (binding == null || binding.Server != server || !req.IsHttps ||
            !binding.Local.Equals(ctx.Connection.LocalIpAddress) || !binding.Peer.Equals(ctx.Connection.RemoteIpAddress) ||
            req.Host.Value != $"{binding.Local}:{ctx.Connection.LocalPort}" || req.Headers.Keys.Any(ProxyHeader) ||
            req.Headers.Authorization.Count != 1 || !CryptographicOperations.FixedTimeEquals(binding.Authorization,
                Encoding.ASCII.GetBytes(req.Headers.Authorization.ToString()))) { res.StatusCode=403; return; }
        if(req.Path.Value==StationHttp.Route){
            try{
                await StationEndpoint.Receive(ctx,(cmd,path)=>{
                    ctx.RequestAborted.ThrowIfCancellationRequested();
                    dispatch.EnterReadLock();
                    try{
                        if(!ReferenceEquals(current,binding)||!Active()||cmd.Protocol!=Protocol||
                           SimulationProject.IsRemote(cmd.ProjectId))
                            return Task.FromResult(new Answer(false,null,"Collegamento non autorizzato o cambiato.",403));
                        return Task.FromResult(transfer(cmd,path));
                    }finally{dispatch.ExitReadLock();}
                });
            }catch(Exception) when(!res.HasStarted){res.StatusCode=400;}
            return;
        }
        if (req.Method != "POST" || req.Path.Value != "/v1/request" || req.QueryString.HasValue) { res.StatusCode=404; return; }
        if (!req.HasJsonContentType() || req.Headers.ContainsKey("Content-Encoding")) { res.StatusCode=415; return; }
        if (req.ContentLength is null or <= 0 or > Program.ApiLimit) { res.StatusCode=413; return; }
        try {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var cmd = await JsonSerializer.DeserializeAsync<Request>(req.Body,Local.Json,timeout.Token);
            if (string.IsNullOrWhiteSpace(cmd?.Op)) { res.StatusCode=400; return; }
            Answer result;
            ctx.RequestAborted.ThrowIfCancellationRequested();
            dispatch.EnterReadLock();
            try {
                // Dopo la lettura del corpo potrebbe essere stato revocato il
                // client. Nessun comando precedente può ripopolare la cache.
                if (!ReferenceEquals(current,binding) || !Active()) { res.StatusCode=403; return; }
                if (cmd.Protocol != Protocol)
                    result = new(false,null,"Versioni del protocollo incompatibili. Aggiorna GUI e Helper.",409);
                else if (cmd.Op is "hello" or "status" or "pin" or "start" or "stop" or "pause" or "resume" or "restart" or "reset" or "network"
                    or "createTap" or "removeTap" or "autoStartSet"
                    or "setStationProfile" or "setStationTuning" or "pauseProject" or "resumeProject" or "stopProject" or "restartProject" or "startProject" or "startAllProject")
                    result = execute(cmd);
                else result = new(false,null,"Operazione disponibile solo sul PC locale.",403);
            }
            finally { dispatch.ExitReadLock(); }
            // Il client Windows legge Answer.Status dal JSON anche per i rifiuti applicativi.
            byte[] data = JsonSerializer.SerializeToUtf8Bytes(result,Local.Json);
            if (data.Length > ReplyLimit) { res.StatusCode=500; return; }
            res.ContentType = "application/json";
            res.ContentLength = data.Length;
            await res.Body.WriteAsync(data,ctx.RequestAborted);
        }
        catch (JsonException) when (!res.HasStarted) { res.StatusCode=400; }
        catch (OperationCanceledException) when (!res.HasStarted) { res.StatusCode=504; }
        catch when (!res.HasStarted) { res.StatusCode=500; }
    }

    static async Task Stop(WebApplication server)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await server.StopAsync(limit.Token); }
        catch (OperationCanceledException) { }
        finally { await server.DisposeAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        await settings.WaitAsync();
        try {
            if (closed) return;
            closed = true;
            dispatch.EnterWriteLock();
            var previous = current;
            current = null;
            dispatch.ExitWriteLock();
            if (previous != null) await Stop(previous.Server);
        }
        finally { settings.Release(); }
    }
}
