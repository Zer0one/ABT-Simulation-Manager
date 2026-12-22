using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AbtSim;

internal static class StationEndpoint
{
    // Anche durante il trasferimento il blocco riguarda la sola riga.
    // Il controllo dell'identità effettiva del disco è dell'Engine.
    static readonly HashSet<(string Project,string Station)> transfers=new();
    internal static async Task Receive(HttpContext ctx,Func<Request,string,Task<Answer>> apply)
    {
        var req=ctx.Request;
        var res=ctx.Response;
        if(req.Method!="POST" || req.Path.Value!=StationHttp.Route || req.QueryString.HasValue ||
           req.ContentType!=StationHttp.Mime || req.Headers.ContainsKey("Content-Encoding") ||
           req.ContentLength is not (>4 and <=StationHttp.Limit+Program.ApiLimit+4)){
            res.StatusCode=400;return;
        }
        StationHttp.SetLimit(req,StationHttp.Limit+Program.ApiLimit+4);
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        var cancel=limit.Token;
        byte[] prefix=new byte[4];
        await req.Body.ReadExactlyAsync(prefix,cancel);
        int n=BinaryPrimitives.ReadInt32BigEndian(prefix);
        long size=req.ContentLength.Value-n-4;
        if(n is <=0 or >Program.ApiLimit || size is <0 or >StationHttp.Limit){
            res.StatusCode=413;return;
        }
        byte[] data=new byte[n];
        await req.Body.ReadExactlyAsync(data,cancel);
        var cmd=JsonSerializer.Deserialize<Request>(data,Local.Json);
        if(cmd?.Op!=(size==0?"export":"import") || cmd.ConnectionId!=null || cmd.Value!=null ||
           cmd.Revision==null || cmd.StationId==null || cmd.ProjectId==null){
            res.StatusCode=400;return;
        }
        async Task Fail(Answer error){
            res.StatusCode=error.Status;
            await res.WriteAsJsonAsync(error,Local.Json,ctx.RequestAborted);
        }
        var id=(cmd.ProjectId,cmd.StationId);
        bool acquired;
        lock(transfers)acquired=transfers.Add(id);
        if(!acquired){
            await Fail(new(false,null,"Trasferimento già in corso per questa AS.",409));return;
        }
        string temp=Path.Combine(Program.Inbox,Guid.NewGuid().ToString("N")+".abtsim");
        try{
            limit.CancelAfter(TimeSpan.FromMinutes(14));
            if(size>0){
                Local.Require(new DriveInfo(Program.Inbox).AvailableFreeSpace>size+128L*1024*1024,
                    "Spazio insufficiente per trasferire la AS.");
                await using var file=new FileStream(temp,new FileStreamOptions{
                    Mode=FileMode.CreateNew,Access=FileAccess.Write,Share=FileShare.None,BufferSize=131072,
                    Options=FileOptions.Asynchronous,PreallocationSize=size
                });
                await req.Body.CopyToAsync(file,cancel);
                Local.Require(file.Position==size,"Trasferimento incompleto.");
            }
            cancel.ThrowIfCancellationRequested();
            var answer=await apply(cmd,temp);
            if(!answer.Ok||size>0){await Fail(answer);return;}
            await using var source=new FileStream(temp,FileMode.Open,FileAccess.Read,FileShare.Read,131072,true);
            Local.Require(source.Length is >0 and <=StationHttp.Limit,"Archivio troppo grande per la GUI.");
            res.ContentType=StationHttp.Mime;
            res.ContentLength=source.Length;
            await source.CopyToAsync(res.Body,cancel);
        }catch(Exception e) when(!res.HasStarted && !ctx.RequestAborted.IsCancellationRequested){
            await Fail(new(false,null,Local.Error(e),400));
        }finally{
            try{File.Delete(temp);}finally{lock(transfers)transfers.Remove(id);}
        }
    }
}
