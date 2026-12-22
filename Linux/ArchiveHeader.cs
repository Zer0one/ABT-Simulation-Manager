using System.Buffers.Binary;
using System.Text;

namespace AbtSim;

// Gli archivi v1 delle AS usano il riferimento canonico del Manager Windows.
// Si riscrive in memoria solo il primo cluster QCOW2 al momento dell'export.
// All'importazione il digest e il riferimento devono essere validi PRIMA di
// normalizzare la copia privata. Nessun percorso del file viene risolto.
internal static partial class ModelCatalog
{
    const string ArchiveBase = @"C:\ProgramData\Siemens\Desigo\ABT\VirtualDevice\virtualdevice-image.qcow2";

    internal static long ArchiveBaseSize(Stream file) => Header(file,parent:true);

    static long CheckReference(Stream disk,string reference)
    {
        disk.Position=0;
        return Header(disk,parent:false,privateLayer:true,expectedReference:reference);
    }

    // Header ha già verificato v3, cluster, limiti, offset e assenza di
    // feature/estensioni non supportate, snapshot e file dati esterni.
    static byte[] WithReference(Stream disk,string next)
    {
        Span<byte> info=stackalloc byte[24];
        disk.Position=0;
        disk.ReadExactly(info);
        int start=checked((int)I64(info,8)), count=(int)U32(info,16);
        int cluster=1<<(int)U32(info,20);
        byte[] path=Encoding.UTF8.GetBytes(next);
        Local.Require(path.Length is >=6 and <=1023 && start+path.Length<=cluster,
            "Percorso della base troppo lungo per il disco QCOW2.");
        var copy=new byte[cluster];
        disk.Position=0;
        disk.ReadExactly(copy);
        copy.AsSpan(start,count).Clear();
        path.CopyTo(copy,start);
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(16), (uint)path.Length);
        return copy;
    }

    internal static byte[] ExportHeader(Stream disk,long expectedSize,string previousBase)
    {
        Local.Require(expectedSize>0 &&
            (CheckReference(disk,Local.LayerReference)==expectedSize ||
             (previousBase!=Local.LayerReference && CheckReference(disk,previousBase)==expectedSize)),
            "Il differenziale non appartiene alla base locale della AS.");
        return WithReference(disk,ArchiveBase);
    }

    internal static long ImportHeader(Stream disk,string localReference)
    {
        long size=CheckReference(disk,ArchiveBase);
        if(size==0)return 0;
        var copy=WithReference(disk,localReference);
        disk.Position=0;
        disk.Write(copy);
        return CheckReference(disk,localReference);
    }
}
