using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal sealed class OperatorError(string message) : Exception(message);
internal static class Local
{
    internal const string LegacyModel="PXC7.E400L";
    internal static readonly string Profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"ABT Simulation Manager");
    // Il profilo della GUI è fisso. Solo l'Helper e i suoi processi cambiano base.
    static string activeRoot=Profile;
    internal static string Root=>Volatile.Read(ref activeRoot);
    internal static void SetHelperRoot(string path)=>Volatile.Write(ref activeRoot,path);
    internal static readonly string OriginalSiemens=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"Siemens","Desigo","ABT","VirtualDevice");
    // Il pacchetto privato non sostituisce mai un'installazione Siemens esistente.
    internal static string Siemens=>File.Exists(Path.Combine(OriginalSiemens,"virtualdevice-image.qcow2"))
        ? OriginalSiemens : RuntimePackage.Destination;
    internal static string LayerReference=>Path.Combine(OriginalSiemens,"virtualdevice-image.qcow2");
    internal static string BaseDisk=>Path.Combine(Siemens,"virtualdevice-image.qcow2");
    internal static string Kernel=>Path.Combine(Siemens,"zImage-virtualarm32.bin");
    internal static string Binary(string name)=>Path.Combine(Siemens,"qemu",name+".exe");
    internal static readonly JsonSerializerOptions Json=new(JsonSerializerDefaults.Web);
    internal static string Hash(string s)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    internal static string FileHash(string path)
    {
        using var f=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(f));
    }
    internal static string Error(Exception e)=> e switch {
        OperatorError => e.Message,
        TimeoutException => "Operazione scaduta. Verificare lo stato prima di riprovare.",
        UnauthorizedAccessException => "Accesso negato. Verificare le autorizzazioni Windows.",
        OperationCanceledException => "Operazione annullata.",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 => "File bloccato da un altro processo. Verificare che non sia già in uso.",
        IOException io => $"Errore di accesso a file o canale locale (Windows {io.HResult & 0xFFFF}).",
        _ => "Operazione non riuscita ("+e.GetType().Name+")."
    };
    internal static void Require(bool ok,string reason){if(!ok)throw new OperatorError(reason);}
}

// Solo il profilo Windows corrente. Nessun fallback verso un file.
internal static class Vault
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Credential
    {
        public uint Flags,Type;
        public IntPtr TargetName,Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist,AttributeCount;
        public IntPtr Attributes,TargetAlias,UserName;
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredWriteW(ref Credential c,uint flags);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredReadW(string name,uint type,uint flags,out IntPtr ptr);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CredDeleteW(string name,uint type,uint flags);
    [DllImport("advapi32.dll")] static extern void CredFree(IntPtr p);
    static string Target=>"ABTSimulationManager/Siemens/Base/"+Firmware.BaseHash;
    // Fino alla 0.2.1 esisteva una voce per la E400L. Il suffisso deve
    // corrispondere esattamente all'impronta della base installata.
    static string LegacyTarget=>"ABTSimulationManager/Siemens/"+Local.LegacyModel+"/"+Firmware.BaseHash;
    static readonly object Gate=new();
    static byte[] Read(bool presenceOnly,string? targetName=null){
        lock(Gate){
            if(!CredReadW(targetName??Target,1,0,out var ptr)){
                if(Marshal.GetLastWin32Error()==1168) return [];
                throw new OperatorError("Gestione credenziali Windows non accessibile per questo profilo.");
            }
            try{
                var c=Marshal.PtrToStructure<Credential>(ptr);
                Local.Require(c.BlobSize<=2560,"Voce locale non valida.");
                if(presenceOnly)return c.BlobSize>0?[1]:[];
                byte[] value=new byte[c.BlobSize];
                Marshal.Copy(c.Blob,value,0,value.Length);
                return value;
            }finally{CredFree(ptr);}
        }
    }
    static void Delete(string targetName){
        if(!CredDeleteW(targetName,1,0)&&Marshal.GetLastWin32Error()!=1168)
            throw new OperatorError("Windows non ha cancellato la voce.");
    }
    internal static bool Migrate(){
        lock(Gate){
            var old=Read(false,LegacyTarget);
            if(old.Length==0)return false;
            try{
                if(!Present)Write(old);
                byte[] current=GetBytes();
                try{
                    Local.Require(CryptographicOperations.FixedTimeEquals(old,current),
                        "Configurazioni locali discordanti. Nessuna voce eliminata.");
                }finally{CryptographicOperations.ZeroMemory(current);}
                Delete(LegacyTarget);
                return true;
            }finally{CryptographicOperations.ZeroMemory(old);}
        }
    }
    internal static bool Present=>Read(true).Length!=0;
    internal static byte[] GetBytes()=>Read(false);
    internal static string Get(){
        var v=GetBytes();
        try{return Encoding.UTF8.GetString(v);}
        finally{CryptographicOperations.ZeroMemory(v);}
    }
    internal static void Set(string value,bool onlyIfEmpty=false){
        lock(Gate){
            if(onlyIfEmpty) Local.Require(!Present,"Esiste già una chiave per questa immagine. Nessun valore sovrascritto.");
            if(value.Length==0){
                // Un vecchio valore non deve riapparire al prossimo avvio.
                if(Read(true,LegacyTarget).Length>0)Delete(LegacyTarget);
                Delete(Target);
                return;
            }
            Local.Require(!value.Any(char.IsControl)&&!string.IsNullOrWhiteSpace(value)&&Encoding.UTF8.GetByteCount(value)<=2560,"Valore non valido.");
            var bytes=Encoding.UTF8.GetBytes(value);
            try{Write(bytes);}finally{CryptographicOperations.ZeroMemory(bytes);}
        }
    }
    static void Write(byte[] bytes){
            var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
            var target=Marshal.StringToCoTaskMemUni(Target);
            var label=Marshal.StringToCoTaskMemUni("ABT Simulation Manager");
            try{
                var c=new Credential { Type=1,TargetName=target,UserName=label,Blob=pin.AddrOfPinnedObject(),BlobSize=(uint)bytes.Length,Persist=2 };
                if(!CredWriteW(ref c,0))throw new OperatorError("Windows non ha salvato la voce nel profilo corrente.");
            }finally{
                pin.Free();
                Marshal.FreeCoTaskMem(target);Marshal.FreeCoTaskMem(label);
            }
    }
}

// SQLite di Windows. Le credenziali sono escluse dal tipo di dato persistito.
internal sealed class RegistryStore:IDisposable
{
    const string Lib="winsqlite3.dll";
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_open16([MarshalAs(UnmanagedType.LPWStr)]string file,out IntPtr db);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)]string file,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_close(IntPtr db);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_prepare16_v2(IntPtr db,[MarshalAs(UnmanagedType.LPWStr)]string sql,int size,out IntPtr stmt,IntPtr tail);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_bind_text16(IntPtr stmt,int idx,[MarshalAs(UnmanagedType.LPWStr)]string text,int len,IntPtr del);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern IntPtr sqlite3_column_text16(IntPtr stmt,int col);
    [DllImport(Lib,CallingConvention=CallingConvention.Cdecl)]static extern int sqlite3_finalize(IntPtr stmt);
    IntPtr db;
    // Solo la GUI importa la selezione delle versioni fino alla 0.4.0.
    // Nessuna creazione di tabelle e nessuna scrittura sul registro delle VM.
    RegistryStore(){}
    internal static ProjectSelection ReadLegacySelection(string folder){
        string path=Path.Combine(folder,"manager.db");
        if(!File.Exists(path))return new();
        using var legacy=new RegistryStore();
        Check(sqlite3_open_v2(path,out legacy.db,1,IntPtr.Zero)); // SQLITE_OPEN_READONLY
        if(legacy.Execute("SELECT name FROM sqlite_master WHERE type='table' AND name='manager'")==null)return new();
        string payload=legacy.Execute("SELECT payload FROM manager WHERE id=1")??"{}";
        return JsonSerializer.Deserialize<ProjectSelection>(payload,Local.Json)??new();
    }
    public RegistryStore(string folder){
        Directory.CreateDirectory(folder);
        Check(sqlite3_open16(Path.Combine(folder,"manager.db"),out db));
        Execute("CREATE TABLE IF NOT EXISTS manager (id INTEGER PRIMARY KEY, payload TEXT NOT NULL)");
    }
    static void Check(int rc)=>Local.Require(rc==0,"Errore nel registro locale SQLite ("+rc+").");
    string? Execute(string sql,string? data=null){
        Check(sqlite3_prepare16_v2(db,sql,-1,out var stmt,IntPtr.Zero));
        try{
            if(data!=null)Check(sqlite3_bind_text16(stmt,1,data,-1,new IntPtr(-1)));
            int rc=sqlite3_step(stmt);
            if(rc==100)return Marshal.PtrToStringUni(sqlite3_column_text16(stmt,0));
            if(rc!=101)Check(rc);
            return null;
        }finally{sqlite3_finalize(stmt);}
    }
    public ManagerState Read()=>JsonSerializer.Deserialize<ManagerState>(Execute("SELECT payload FROM manager WHERE id=1")??"{}",Local.Json)??throw new InvalidDataException();
    public void Save(ManagerState model)=>Execute("INSERT OR REPLACE INTO manager (id,payload) VALUES(1,?)",JsonSerializer.Serialize(model,Local.Json));
    public void Dispose(){if(db!=IntPtr.Zero){sqlite3_close(db);db=IntPtr.Zero;}}
}
