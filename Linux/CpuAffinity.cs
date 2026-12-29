using System.Runtime.InteropServices;
using System.Text.Json;

namespace AbtSim;

// QMP identifica i thread delle CPU emulate prima di cont. Il thread
// principale e quelli di I/O conservano la maschera assegnata da Linux.
internal static class CpuAffinity
{
    [DllImport("libc",SetLastError=true)]
    static extern int sched_getaffinity(int tid,nuint size,[Out] byte[] mask);
    [DllImport("libc",SetLastError=true)]
    static extern int sched_setaffinity(int tid,nuint size,byte[] mask);

    static byte[] Allowed(int tid)
    {
        // Anche un guest con poche CPU può ereditare una maschera non contigua.
        for(int size=128;size<=8192;size*=2){
            var mask=new byte[size];
            if(sched_getaffinity(tid,(nuint)size,mask)==0)return mask;
            if(Marshal.GetLastPInvokeError()!=22)break; // EINVAL per maschera corta
        }
        throw new OperatorError("Impossibile leggere le CPU disponibili per QEMU.");
    }

    static int[] Choices(byte[] mask) =>
        Enumerable.Range(0,mask.Length*8).Where(i=>(mask[i/8] & (1<<(i%8)))!=0).ToArray();

    internal static int Capacity => Choices(Allowed(0)).Length;

    internal static void Apply(int pid,JsonElement cpus,int first,int? second)
    {
        const string error="Affinità CPU non applicabile. Verifica le CPU consentite o disattiva l’affinità nella scheda QEMU.";
        int[] slots=second.HasValue ? [first,second.Value] : [first];
        var choices=Choices(Allowed(pid));
        if(cpus.ValueKind!=JsonValueKind.Array || cpus.GetArrayLength()!=slots.Length ||
           slots.Any(slot=>slot<0 || slot>=choices.Length) || first==second)
            throw new OperatorError(error);
        var tids=new int[slots.Length];
        foreach(var cpu in cpus.EnumerateArray()){
            if(!cpu.TryGetProperty("cpu-index",out var index) || !index.TryGetInt32(out int i) ||
               i<0 || i>=slots.Length || tids[i]!=0 ||
               !cpu.TryGetProperty("thread-id",out var thread) || !thread.TryGetInt32(out int tid) ||
               tid<=1 || tid==pid || tids.Contains(tid) || !Directory.Exists($"/proc/{pid}/task/{tid}"))
                throw new OperatorError(error);
            tids[i]=tid;
        }
        for(int i=0;i<tids.Length;i++){
            int cpu=choices[slots[i]],tid=tids[i];
            var mask=Allowed(tid);
            if((mask[cpu/8] & (1<<(cpu%8)))==0)throw new OperatorError(error);
            Array.Clear(mask);
            mask[cpu/8]=(byte)(1<<(cpu%8));
            if(sched_setaffinity(tid,(nuint)mask.Length,mask)!=0 || !Allowed(tid).SequenceEqual(mask))
                throw new OperatorError(error);
        }
    }
}
