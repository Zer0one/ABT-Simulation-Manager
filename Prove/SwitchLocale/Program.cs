// Prova di laboratorio. Nessuna TAP, scheda fisica, immagine disco o chiave.
// Due QEMU senza CPU fanno da collegamento fra lo switch e i terminali di prova.
// La porta PC rimane in memoria. I frame di test usano l'EtherType sperimentale 88B5.
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

const string a = "02000000000A", b = "02000000000B", pc = "02000000000C";
const string tutti = "FFFFFFFFFFFF", gruppo = "01005E0000FA";
var rete = new SwitchDiProva();
using var primo = new CollegamentoQemu();
using var secondo = new CollegamentoQemu();
var pcRicevuti = new Queue<byte[]>();
rete.Collega("A", primo.Invia);
rete.Collega("B", secondo.Invia);
rete.Collega("PC", pcRicevuti.Enqueue);

int sequenza = 0;
void Verifica(string titolo, string ingresso, string mac, string destinazione, params string[] attesi)
{
    var dati = new byte[60];
    Convert.FromHexString(destinazione + mac + "88B5").CopyTo(dati, 0);
    dati[14] = checked((byte)++sequenza);
    var frame = ingresso switch {
        "A" => primo.DalTerminale(dati),
        "B" => secondo.DalTerminale(dati),
        _ => dati
    };
    if (!frame.SequenceEqual(dati)) throw new InvalidDataException("Frame alterato in ingresso");
    rete.Inoltra(ingresso, frame);

    foreach (var porta in attesi) {
        var ricevuto = porta switch {
            "A" => primo.AlTerminale(),
            "B" => secondo.AlTerminale(),
            _ => pcRicevuti.Dequeue()
        };
        if (!ricevuto.SequenceEqual(dati)) throw new InvalidDataException($"Frame errato su {porta}");
    }
    if (primo.AltriDati() || secondo.AltriDati() || pcRicevuti.Count != 0)
        throw new InvalidDataException($"Copia inattesa durante la prova «{titolo}»");
    Console.WriteLine($"OK  {titolo}");
}

Verifica("Broadcast dal PC a entrambi i QEMU", "PC", pc, tutti, "A", "B");
Verifica("Risposta di A al solo PC", "A", a, pc, "PC");
Verifica("Multicast da B al PC e ad A", "B", b, gruppo, "PC", "A");
Verifica("Unicast A verso B", "A", a, b, "B");
Verifica("Unicast B verso A", "B", b, a, "A");
Verifica("MAC sconosciuto", "A", a, "02000000000D", "B", "PC");
Verifica("Nessuna eco sulla porta di ingresso", "A", a, a);
rete.Scollega("B");
Verifica("Rimozione della porta B e del MAC appreso", "A", a, b, "PC");
rete.Collega("B", secondo.Invia);
Verifica("Nuovo apprendimento del MAC di B", "B", b, pc, "PC");
Verifica("Unicast per B dopo il ricollegamento", "PC", pc, b, "B");

sealed class SwitchDiProva
{
    readonly Dictionary<string, Action<byte[]>> porte = new();
    readonly Dictionary<string, string> tabella = new();
    public void Collega(string nome, Action<byte[]> invia) => porte.Add(nome, invia);

    public void Scollega(string nome)
    {
        porte.Remove(nome);
        foreach (var mac in tabella.Where(e => e.Value == nome).Select(e => e.Key).ToArray())
            tabella.Remove(mac);
    }

    // Le prove immettono un frame alla volta, senza concorrenza.
    public void Inoltra(string ingresso, byte[] frame)
    {
        if (frame.Length < 14 || !porte.ContainsKey(ingresso)) throw new InvalidDataException();
        if ((frame[6] & 1) == 0) tabella[Convert.ToHexString(frame, 6, 6)] = ingresso;
        if ((frame[0] & 1) == 0 && tabella.TryGetValue(Convert.ToHexString(frame, 0, 6), out var uscita)) {
            if (uscita != ingresso) porte[uscita](frame);
            return;
        }
        foreach (var (nome, invia) in porte)
            if (nome != ingresso) invia(frame);
    }
}

sealed class CollegamentoQemu : IDisposable
{
    readonly Process processo;
    readonly TcpClient latoSwitch;
    readonly TcpClient latoTerminale;

    public CollegamentoQemu()
    {
        using var s = new TcpListener(IPAddress.Loopback, 0);
        using var t = new TcpListener(IPAddress.Loopback, 0);
        s.Start(1);
        t.Start(1);
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Siemens\Desigo\ABT\VirtualDevice\qemu\qemu-system-arm.exe");
        var avvio = new ProcessStartInfo(exe) {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = {
                "-machine", "none", "-display", "none", "-nodefaults", "-no-user-config", "-monitor", "stdio",
                "-netdev", $"socket,id=n0,connect={s.LocalEndpoint}",
                "-netdev", "hubport,id=h0,hubid=0,netdev=n0",
                "-netdev", $"socket,id=n1,connect={t.LocalEndpoint}",
                "-netdev", "hubport,id=h1,hubid=0,netdev=n1"
            }
        };
        processo = Process.Start(avvio) ?? throw new InvalidOperationException("Avvio QEMU fallito");
        try {
            latoSwitch = Accetta(s);
            latoTerminale = Accetta(t);
        }
        catch { Dispose(); throw; }
    }

    static TcpClient Accetta(TcpListener listener)
    {
        using var attesa = new CancellationTokenSource(5000);
        var client = listener.AcceptTcpClientAsync(attesa.Token).AsTask().GetAwaiter().GetResult();
        listener.Stop();
        client.NoDelay = true;
        client.ReceiveTimeout = client.SendTimeout = 3000;
        return client;
    }

    static void Scrivi(TcpClient porta, byte[] dati)
    {
        Span<byte> prefisso = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(prefisso, dati.Length);
        porta.GetStream().Write(prefisso);
        porta.GetStream().Write(dati);
    }

    static byte[] Leggi(TcpClient porta)
    {
        Span<byte> prefisso = stackalloc byte[4];
        porta.GetStream().ReadExactly(prefisso);
        var n = BinaryPrimitives.ReadInt32BigEndian(prefisso);
        if (n is < 14 or > 1518) throw new InvalidDataException("Lunghezza errata");
        var dati = new byte[n];
        porta.GetStream().ReadExactly(dati);
        return dati;
    }

    public byte[] DalTerminale(byte[] dati)
    {
        Scrivi(latoTerminale, dati);
        return Leggi(latoSwitch);
    }
    public void Invia(byte[] dati) => Scrivi(latoSwitch, dati);
    public byte[] AlTerminale() => Leggi(latoTerminale);
    public bool AltriDati() => latoTerminale.Client.Poll(80000, SelectMode.SelectRead);

    public void Dispose()
    {
        latoSwitch?.Dispose();
        latoTerminale?.Dispose();
        try {
            if (!processo.HasExited) processo.StandardInput.WriteLine("quit");
        } catch (IOException) { }
        finally {
            if (!processo.WaitForExit(3000)) {
                processo.Kill();
                processo.WaitForExit(3000);
            }
            processo.Dispose();
        }
    }
}
