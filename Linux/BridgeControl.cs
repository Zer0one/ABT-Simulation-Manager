using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text.Json;

namespace AbtSim;

internal sealed record BridgeAddress(string Cidr, bool Managed);
internal sealed record BridgeDevice(string Id, string Name, string[] Ports, BridgeAddress[] Addresses, string? Issue);
internal sealed record BridgeInfo(string DeviceId, BridgeDevice[] Devices, string Revision, string? Issue, bool Busy,
    int[]? TapNumbers=null)
{
    public string DeviceName => DeviceId;
    public string Mode => "tap";
    public bool BridgeConfig => true;
    public object[] Users => [];
    internal BridgeDevice? Selected => Devices.FirstOrDefault(b=>b.Id==DeviceId);
    internal bool Owns(string? ip) => ip!=null && Selected?.Addresses.Any(a=>a.Cidr.Split('/')[0]==ip)==true;
}

internal sealed record BridgeAction(string Mode, string? DeviceId=null, string? Value=null, string? Revision=null, int? Number=null);
internal sealed record BridgeReply(BridgeInfo? Network, string? Error);

// Un canale privato e limitato alle operazioni di rete. Il servizio non riceve
// progetti, credenziali, richieste HTTP o stringhe da eseguire nella shell.
internal static class BridgeControl
{
    internal const string SocketPath="/run/abt-bridge/control.sock";

    internal static async Task<T> Read<T>(Stream stream, int limit, CancellationToken token)
    {
        byte[] header=new byte[4];
        await stream.ReadExactlyAsync(header,token);
        int n=BinaryPrimitives.ReadInt32BigEndian(header);
        if(n<=0 || n>limit)throw new InvalidDataException();
        byte[] data=new byte[n];
        await stream.ReadExactlyAsync(data,token);
        return JsonSerializer.Deserialize<T>(data,Local.Json) ?? throw new InvalidDataException();
    }

    internal static async Task Write<T>(Stream stream,T value,CancellationToken token)
    {
        var data=JsonSerializer.SerializeToUtf8Bytes(value,Local.Json);
        byte[] header=new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header,data.Length);
        await stream.WriteAsync(header,token);
        await stream.WriteAsync(data,token);
    }

    static async Task<BridgeReply> Call(BridgeAction action)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(action.Mode=="status" ? 2 : 20));
        using var client=new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath),limit.Token);
        using var stream=new NetworkStream(client);
        await Write(stream,action,limit.Token);
        return await Read<BridgeReply>(stream,256*1024,limit.Token);
    }

    internal static BridgeInfo Query(BridgeAction? change=null)
    {
        try {
            var result=Call(change??new("status")).GetAwaiter().GetResult();
            if(result.Network!=null)return result.Network;
            throw new OperatorError(result.Error??"Configurazione del bridge non disponibile.");
        }catch(Exception e) {
            var issue=e is OperatorError ? e.Message : "Servizio del bridge non raggiungibile. Verificare abt-bridge.";
            if(change!=null)throw new OperatorError(issue);
            return new("br-abt",[],"",issue,true);
        }
    }
}
