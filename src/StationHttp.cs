using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace AbtSim;

// POST autenticato. Solo la GUI completa la richiesta con lo snapshot del progetto.
// Una singola connessione inoltra metadati e file senza caricare il disco in RAM.
internal sealed class StationHttp(HttpContext browser)
{
    internal const string Route="/v1/archive";
    internal const long Limit=2200L*1024*1024;
    internal const string Mime="application/octet-stream";
    internal static bool Matches(string? path)=>path is "/station-export" or "/station-import";
    internal static void SetLimit(HttpRequest req,long limit)
    {
        if(req.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is {IsReadOnly:false} feature)
            feature.MaxRequestBodySize=limit;
    }

    internal static async Task<Request> Read(HttpRequest req,CancellationToken cancel)
    {
        if(req.QueryString.HasValue || req.Headers.ContainsKey("Content-Encoding") || !Matches(req.Path.Value))
            throw new OperatorError("Percorso di trasferimento non valido.");
        Request? cmd;
        if(req.Path=="/station-import"){
            if(req.ContentType!=Mime || req.ContentLength is not (>0 and <=Limit) || req.Headers["X-Request"].Count!=1)
                throw new OperatorError("Verificare il file .abtsim e la sua dimensione.");
            SetLimit(req,Limit);
            cmd=JsonSerializer.Deserialize<Request>(Uri.UnescapeDataString(req.Headers["X-Request"].ToString()),Local.Json);
            if(cmd?.Op!="import" || cmd.ConnectionId!=req.Headers["X-Connection"].ToString())
                throw new OperatorError("Importazione non valida. Aggiorna la vista.");
        }else{
            if(!req.HasJsonContentType()||req.ContentLength is not (>0 and <=16384))
                throw new OperatorError("Esportazione non valida.");
            cmd=await JsonSerializer.DeserializeAsync<Request>(req.Body,Local.Json,cancel);
            if(cmd?.Op!="export")throw new OperatorError("Comando non valido.");
        }
        if(cmd.Snapshot!=null||cmd.Protocol!=0||string.IsNullOrEmpty(cmd.ConnectionId)||
           string.IsNullOrEmpty(cmd.ProjectId)||string.IsNullOrEmpty(cmd.StationId)||string.IsNullOrEmpty(cmd.Revision))
            throw new OperatorError("Seleziona di nuovo la AS.");
        return new Request(cmd.Op,ProjectId:cmd.ProjectId,StationId:cmd.StationId,Revision:cmd.Revision,
            ConnectionId:cmd.ConnectionId,Force:cmd.Op=="import"&&cmd.Force);
    }

    sealed class Envelope(byte[] json,HttpRequest request,bool upload) : HttpContent
    {
        protected override bool TryComputeLength(out long length){
            length=4+json.Length+(upload?request.ContentLength!.Value:0);
            return true;
        }
        protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>
            SerializeToStreamAsync(stream,context,request.HttpContext.RequestAborted);
        protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context,CancellationToken cancel)
        {
            byte[] prefix=new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(prefix,json.Length);
            await stream.WriteAsync(prefix,cancel);
            await stream.WriteAsync(json,cancel);
            if(upload)await request.Body.CopyToAsync(stream,cancel);
        }
    }

    internal async Task<Answer> Relay(HttpClient client,HttpRequestMessage message,byte[] json,CancellationToken cancel)
    {
        bool upload=browser.Request.Path=="/station-import";
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromMinutes(14));
        message.RequestUri=new Uri(message.RequestUri!,Route);
        message.Content?.Dispose();
        message.Content=new Envelope(json,browser.Request,upload);
        message.Content.Headers.ContentType=new(Mime);
        using var reply=await client.SendAsync(message,HttpCompletionOption.ResponseHeadersRead,limit.Token);
        if(reply.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            return new(false,null,"Accesso all’Helper negato.",403);
        if(reply.Content.Headers.ContentType?.MediaType=="application/json"){
            await reply.Content.LoadIntoBufferAsync(65536).WaitAsync(limit.Token);
            var outcome=JsonSerializer.Deserialize<Answer>(await reply.Content.ReadAsByteArrayAsync(limit.Token),Local.Json);
            if(outcome!=null&&(!outcome.Ok || (upload&&reply.IsSuccessStatusCode)))return outcome;
        }
        if(upload||!reply.IsSuccessStatusCode||reply.Content.Headers.ContentType?.MediaType!=Mime||
           reply.Content.Headers.ContentLength is not (>0 and <=Limit))
            return new(false,null,"Trasferimento non confermato. Controlla la versione dell’Helper e lo stato della AS.",502);
        var res=browser.Response;
        res.ContentType=Mime;
        res.ContentLength=reply.Content.Headers.ContentLength;
        res.Headers.ContentDisposition="attachment; filename=\"Station.abtsim\"";
        await reply.Content.CopyToAsync(res.Body,limit.Token);
        return new(true);
    }
}
