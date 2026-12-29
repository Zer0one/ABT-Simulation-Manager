using System.Runtime.InteropServices;
using System.Text.Json;

namespace AbtSim;

// Una sola CPU emulata per le PXC. QMP fornisce il TID Linux del thread
// prima di cont. Non si interviene sul PID principale né sui thread di I/O.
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
        throw new OperatorError("Impossibile leggere le CPU disponibili per la PXC.");
    }

    internal static void Apply(int pid,JsonElement cpus,int slot)
    {
        const string error="Affinità CPU non applicabile. Verifica le CPU consentite o disattiva l’affinità PXC nella scheda QEMU.";
        if(slot<0 || cpus.ValueKind!=JsonValueKind.Array || cpus.GetArrayLength()!=1 ||
           !cpus[0].TryGetProperty("thread-id",out var thread) || !thread.TryGetInt32(out int tid) ||
           tid<=1 || tid==pid || !Directory.Exists($"/proc/{pid}/task/{tid}"))
            throw new OperatorError(error);
        var mask=Allowed(tid);
        var choices=Enumerable.Range(0,mask.Length*8).Where(i=>(mask[i/8] & (1<<(i%8)))!=0).ToArray();
        if(choices.Length==0)throw new OperatorError(error);
        int cpu=choices[slot%choices.Length];
        Array.Clear(mask);
        mask[cpu/8]=(byte)(1<<(cpu%8));
        if(sched_setaffinity(tid,(nuint)mask.Length,mask)!=0 || !Allowed(tid).SequenceEqual(mask))
            throw new OperatorError(error);
    }
}
