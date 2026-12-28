using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AbtSim;

internal static class Firmware
{
    // The disk identity is independent from a station's private writable layer.
    sealed record Image(string Hash,long Size,DateTime Modified){
        internal static Image Capture(string path){
            var file=new FileInfo(path);
            return new(Local.FileHash(path),file.Length,file.LastWriteTimeUtc);
        }
        internal bool Matches(string path){
            var file=new FileInfo(path);
            return file.Exists&&file.Length==Size&&file.LastWriteTimeUtc==Modified;
        }
    }
    static readonly Lazy<Image> Basis=new(()=>Image.Capture(Local.BaseDisk));
    static readonly Lazy<Image> Kernel=new(()=>Image.Capture(Local.Kernel));
    public static string BaseHash=>Basis.Value.Hash;
    internal static string KernelHash=>Kernel.Value.Hash;
    // Come nella 0.2.1, l'identità di un disco privato include il modello.
    public static string Fingerprint(string model){
        if(!UnofficialPack.IsCustom(model))return Local.Hash(BaseHash+"|"+Kernel.Value.Hash+"|"+model);
        var profile=UnofficialPack.Get(model);
        return Local.Hash(profile.BaseHash+"|"+profile.KernelHash+"|"+profile.Model);
    }
    internal static bool Arm64=>File.Exists(Local.Binary("qemu-system-aarch64"))&&File.Exists(Local.Binary("qemu-img"));
    internal static bool HasQemuIo=>File.Exists(Local.Binary("qemu-io"));
    public static bool Installed=>new[]{Local.BaseDisk,Local.Kernel,Local.Binary("qemu-system-arm"),Local.Binary("qemu-img")}.All(File.Exists);
    public static bool Current=>Installed&&Basis.Value.Matches(Local.BaseDisk)&&Kernel.Value.Matches(Local.Kernel);
    public static string[] Models()=>Current?ModelCatalog.Discover(Local.Siemens,Local.BaseDisk):[];
    // Il riscontro di boot riguarda questa precisa coppia di base e kernel.
    public static bool BootTested(string model)=>(model is
        "PXC4.E16" or "PXC4.E16-2" or "PXC4.E16S" or "PXC4.E16S-2" or
        "PXC5.E003" or "PXC5.E24" or "PXC5.E24-N" or
        "PXC7.E400L" or "PXC7.E400L-N" or "PXC7.E400M" or "PXC7.E400S")
        &&BaseHash=="A411CE619CFBF33E14F51910A53D3DBD22E3E63D2622A125293926CE242A7CF4"
        &&Kernel.Value.Hash=="D172163A74ABC0C8AA8FF891A2129F53D8ADAF2784B85CEB2231E4F83326EFEB";
    public static string Layer(string id,string generation,string? diskRoot=null){
        Local.Require(id.Length==64&&id.All(Uri.IsHexDigit)&&Guid.TryParseExact(generation,"N",out _),"Identità del disco non valida.");
        return Path.Combine(diskRoot??DiskStorage.DefaultPath,id,generation+".qcow2");
    }
    internal static long VirtualSize(){
        using var f=File.Open(Local.BaseDisk,FileMode.Open,FileAccess.Read,FileShare.Read);
        Span<byte> header=stackalloc byte[36];f.ReadExactly(header);
        Local.Require(BinaryPrimitives.ReadUInt32BigEndian(header)==0x514649fb &&
            BinaryPrimitives.ReadUInt32BigEndian(header[32..])==2,"Immagine di base inattesa.");
        var n=BinaryPrimitives.ReadInt64BigEndian(header[24..]);
        Local.Require(n>0&&n<=64L*1024*1024*1024,"Dimensione disco non valida.");
        return n;
    }
    public static void CheckSource(string model){
        if(UnofficialPack.IsCustom(model)){
            Local.Require(Arm64,"QEMU ARM64 o qemu-img assente.");
            UnofficialPack.Verify(model);
            return;
        }
        Local.Require(Installed,"Immagine o QEMU assente.");
        Local.Require(Current&&Local.FileHash(Local.BaseDisk)==BaseHash&&Local.FileHash(Local.Kernel)==Kernel.Value.Hash,
            "Base o kernel Siemens cambiati. Riavviare l’Helper e verificare la versione.");
        Local.Require(ModelCatalog.Matches(Local.Siemens,Local.BaseDisk,model)&&model==model.ToUpperInvariant(),
            "Modello non installato o associato a una base diversa.");
    }
    public static void CreateLayer(string id,string generation,string model,string? diskRoot=null){
        CheckSource(model);
        var layer=Layer(id,generation,diskRoot);
        Directory.CreateDirectory(Path.GetDirectoryName(layer)!);
        Local.Require(!File.Exists(layer),"Generazione del disco già esistente.");
        var info=new ProcessStartInfo(Local.Binary("qemu-img")){UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=true,WorkingDirectory=Local.Siemens};
        // The encrypted parent is bound explicitly as a read-only node during start.
        // Do not open it via qemu-img, which would need a separate credential.
        // Riferimento canonico anche sul PC senza ABT. -u non apre la base.
        // Il guest riceve sempre il vero file in sola lettura tramite backing=parentdisk.
        var profile=UnofficialPack.IsCustom(model)?UnofficialPack.Get(model):null;
        var size=profile==null?VirtualSize():ExtraGuest.Size;
        var target=profile==null?layer:layer+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            foreach(var v in new[]{"create","-q","-f","qcow2","-u","-F",profile==null?"qcow2":"raw","-b",profile?.BaseDisk??Local.LayerReference,target,size.ToString(System.Globalization.CultureInfo.InvariantCulture)})info.ArgumentList.Add(v);
            using var p=Process.Start(info)??throw new OperatorError("QEMU non ha creato il disco.");
            if(!p.WaitForExit(15000)){p.Kill();p.WaitForExit();throw new TimeoutException();}
            Local.Require(p.ExitCode==0&&File.Exists(target),"Creazione del disco differenziale non riuscita.");
            if(profile!=null){
                ExtraGuest.InitializeSerial(profile,target,Mac(id));
                File.Move(target,layer);
            }
        } finally {
            if(profile!=null)File.Delete(target);
        }
    }
    // Controllo strutturale del solo differenziale. Escludere esplicitamente la
    // base evita di seguire il percorso interno e non richiede la chiave Siemens.
    internal static void CheckLayer(string id,string generation,string? diskRoot=null){
        var spec=JsonSerializer.Serialize(new{driver="qcow2",file=new{driver="file",filename=Layer(id,generation,diskRoot)},backing=(string?)null});
        var info=new ProcessStartInfo(Local.Binary("qemu-img")){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Local.Siemens,
            RedirectStandardError=true,RedirectStandardOutput=true,
            ArgumentList={"check","-q","json:"+spec}
        };
        using var p=Process.Start(info)??throw new OperatorError("Controllo del disco non avviato.");
        p.BeginOutputReadLine();p.BeginErrorReadLine();
        if(!p.WaitForExit(30000)){p.Kill();p.WaitForExit();throw new TimeoutException();}
        Local.Require(p.ExitCode==0,"QEMU non ha convalidato il disco dell’archivio. Importazione annullata.");
    }
    public static void DeleteLayer(string id,string generation,string? diskRoot=null){
        string layer=Layer(id,generation,diskRoot);
        try{File.Delete(layer);}catch(DirectoryNotFoundException){/* Già assente. */}
    }
    public static string Mac(string id)=>SimulationProject.VmMac(id);
}


internal sealed partial class Guest:IDisposable
{
    readonly Process process;
    readonly StreamReader stdout;
    readonly StreamWriter stdin;
    readonly IntPtr job;
    string exitReason="QEMU non ha aperto il disco. Verificare chiave, versione e accesso alla base.";
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,out uint id);
    [DllImport("kernel32.dll",SetLastError=true)]static extern IntPtr CreateJobObjectW(IntPtr a,IntPtr name);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool SetInformationJobObject(IntPtr h,int cls,byte[] buf,uint len);
    [DllImport("kernel32.dll",SetLastError=true)]static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
    [DllImport("kernel32.dll")]static extern bool CloseHandle(IntPtr h);
    static string Escape(string value)=>value.Replace(",",",,");
    public int Pid=>process.Id;
    public bool Done=>process.HasExited;
    public long Started=>process.StartTime.ToUniversalTime().Ticks;
    public Guest(string layer,string mac,string? tap,string model,bool observeBoot=false,int? networkPort=null,bool usePxcProfile=false,string? stationProfile=null){
        Local.Require(!observeBoot||tap==null&&networkPort==null,"La prova di avvio richiede una VM senza rete.");
        var profile=UnofficialPack.IsCustom(model)?UnofficialPack.Get(model):null;
        Local.Require(profile!=null||Firmware.Current&&ModelCatalog.Matches(Local.Siemens,Local.BaseDisk,model)&&model==model.ToUpperInvariant(),
            "Il modello non appartiene alla base selezionata.");
        var pipeName="asm-boot-"+Guid.NewGuid().ToString("N");
        using var pipe=new NamedPipeServerStream(pipeName,PipeDirection.Out,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly,4096,4096);
        var start=new ProcessStartInfo(Local.Binary(profile==null?"qemu-system-arm":"qemu-system-aarch64")){
            UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=Local.Siemens,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        void Args(params string[] args){foreach(var s in args)start.ArgumentList.Add(s);}
        if(profile!=null)Args(ExtraGuest.Arguments(profile,layer,"stdio"));
        else{
        Args("-S","-machine","virt-2.8","-cpu","cortex-a15","-m","512M","-nodefaults","-no-user-config",
             "-display","none","-monitor","none","-qmp","stdio");
        if(observeBoot)Args("-chardev","ringbuf,id=bootserial,size=1048576","-serial","chardev:bootserial");
        else Args("-serial","null");
        Args("-kernel",Local.Kernel,"-append","root=/dev/vda console=ttyAMA0,115200 vd_mode=standalone vd_id="+model+" vd_orderinfo="+model);
        Args("-object",@"secret,id=sec0,file=\\.\pipe\"+pipeName);
        // Il profilo si applica al processo della AS, senza riscrivere il
        // backing del suo disco. Le prove del simulatore ufficiale lo ignorano.
        var overlay=tap!=null||networkPort!=null||usePxcProfile
            ?UnofficialPack.PxcLayer(model,Firmware.BaseHash,Firmware.KernelHash,layer,stationProfile):null;
        Args("-blockdev","driver=file,node-name=parentfile,filename="+Escape(Local.BaseDisk)+",read-only=on",
             "-blockdev","driver=qcow2,node-name=parentdisk,file=parentfile,read-only=on,encrypt.format=luks,encrypt.key-secret=sec0");
        if(overlay!=null)
            Args("-blockdev","driver=file,node-name=pxcfile,filename="+Escape(overlay)+",read-only=on",
                 "-blockdev","driver=qcow2,node-name=pxcdisk,file=pxcfile,backing=parentdisk,read-only=on");
        Args("-blockdev","driver=file,node-name=asfile,filename="+Escape(layer),
             "-blockdev","driver=qcow2,node-name=disk0,file=asfile,backing="+(overlay==null?"parentdisk":"pxcdisk"),
             "-device","virtio-blk-device,drive=disk0");
        }
        if(networkPort is int port){
            Local.Require(tap==null&&port is >0 and <=65535,"Porta dello switch non valida.");
            Args("-netdev","socket,id=net0,connect=127.0.0.1:"+port,"-device","virtio-net-device,netdev=net0,mac="+mac);
        }else if(tap!=null){
            Local.Require(!tap.Any(char.IsControl)&&!tap.Equals("ABTSimulation",StringComparison.OrdinalIgnoreCase),"Nome TAP non consentito.");
            Args("-netdev","tap,id=net0,ifname="+Escape(tap)+",script=no,downscript=no","-device","virtio-net-device,netdev=net0,mac="+mac);
        }else Args("-nic","none");
        // Parent is a dedicated per-VM worker, not the tray application.
        job=CreateJobObjectW(IntPtr.Zero,IntPtr.Zero);
        byte[] limits=new byte[144];
        BinaryPrimitives.WriteUInt32LittleEndian(limits.AsSpan(16),0x2000); // KILL_ON_JOB_CLOSE, x64
        if(job==IntPtr.Zero||!SetInformationJobObject(job,9,limits,(uint)limits.Length)){
            if(job!=IntPtr.Zero)CloseHandle(job);throw new OperatorError("Isolamento del processo QEMU non disponibile.");
        }
        try{
            process=Process.Start(start)??throw new OperatorError("Avvio di QEMU non riuscito.");
            if(!AssignProcessToJobObject(job,process.Handle)){
                if(!Done)process.Kill();throw new OperatorError("Impossibile associare QEMU alla sua sessione.");
            }
            process.ErrorDataReceived+=(_,e)=>{
                if(e.Data==null)return;
                // Only classify errors. Never forward a command or raw stderr.
                if(e.Data.Contains("tap",StringComparison.OrdinalIgnoreCase))exitReason="QEMU non ha ottenuto l’uso della TAP. Verificare driver e occupazione.";
                else if(e.Data.Contains("Invalid parameter",StringComparison.OrdinalIgnoreCase)||e.Data.Contains("not support",StringComparison.OrdinalIgnoreCase))exitReason="Parametro non supportato da questa versione di QEMU.";
                else if(e.Data.Contains("secret",StringComparison.OrdinalIgnoreCase))exitReason="Verificare la chiave e il trasferimento protetto a QEMU.";
                else if(e.Data.Contains("permission",StringComparison.OrdinalIgnoreCase))exitReason="QEMU non ha accesso al disco. Controllare i permessi.";
            };
            process.BeginErrorReadLine();
            stdout=process.StandardOutput;stdin=process.StandardInput;stdin.AutoFlush=true;
            if(profile==null){
            using var timeout=new CancellationTokenSource(20000);
            var connection=pipe.WaitForConnectionAsync(timeout.Token);
            while(!connection.IsCompleted){
                if(process.WaitForExit(30))throw new OperatorError(exitReason);
            }
            try{connection.GetAwaiter().GetResult();}
            catch(OperationCanceledException) when(timeout.IsCancellationRequested){
                throw new OperatorError("QEMU non ha aperto il canale di avvio entro 20 secondi.");
            }
            Local.Require(GetNamedPipeClientProcessId(pipe.SafePipeHandle,out var pid)&&pid==process.Id,"Destinatario della chiave non valido.");
            var key=Vault.GetBytes();
            try{
                Local.Require(key.Length!=0,"Inserire la chiave del simulatore.");
                pipe.Write(key);pipe.Flush();pipe.WaitForPipeDrain();
            }finally{CryptographicOperations.ZeroMemory(key);pipe.Dispose();}
            }
            // Il canale si apre subito. La preparazione del disco precede il
            // saluto QMP e deve avere un limite indipendente dalla connessione.
            using var greeting=new CancellationTokenSource(TimeSpan.FromSeconds(StartupTimeouts.QmpSeconds));
            JsonElement hello;
            try{hello=Read(greeting.Token);}
            catch(OperationCanceledException) when(greeting.IsCancellationRequested){
                throw new OperatorError($"QEMU non ha risposto al primo contatto QMP entro {StartupTimeouts.QmpSeconds} secondi. Verificare CPU e disco dell’Host.");
            }
            Local.Require(hello.TryGetProperty("QMP",out _),"Monitor QMP non disponibile.");
            Execute("qmp_capabilities",10000);
        }catch{
            CloseHandle(job);process?.Dispose();throw;
        }
    }
    JsonElement Read(CancellationToken token){
        var line=stdout.ReadLineAsync(token).AsTask().GetAwaiter().GetResult();
        if(line==null)throw new OperatorError(exitReason);
        using var doc=JsonDocument.Parse(line);return doc.RootElement.Clone();
    }
    public bool CanForceStop{get;private set;}
    JsonElement Execute(string command,int timeout=4000,object? arguments=null){
        using var cts=new CancellationTokenSource(timeout);
        var id=Guid.NewGuid().ToString("N");
        stdin.WriteLine(JsonSerializer.Serialize(new{execute=command,id,arguments=arguments??new{}}));
        while(true){
            JsonElement obj;
            try{obj=Read(cts.Token);}
            catch(OperationCanceledException) when(cts.IsCancellationRequested){
                throw new OperatorError($"QEMU non ha risposto al comando QMP {command} entro {timeout/1000} secondi.");
            }

            if(!obj.TryGetProperty("id",out var rid)||rid.GetString()!=id)continue;
            if(obj.TryGetProperty("return",out var r))return r;
            throw new OperatorError("Operazione QMP rifiutata.");
        }
    }
    public string State(){
        if(Done)return "stopped";
        if(CanForceStop)return "fault";
        var s=Execute("query-status").GetProperty("status").GetString();
        return s is "running" or "paused" or "prelaunch"?s:"fault";
    }
    public void Act(string op){
        // Ferma deve funzionare anche da pausa e senza una query QMP preliminare.
        if(op=="stop"){Quit();return;}
        if(op=="forceStop"){ForceQuit();return;}
        string previous=State();
        switch(op){
            case "resume" when previous is "running" or "stopped":return;
            case "start" when previous=="prelaunch":case "resume" when previous=="paused":Execute("cont");break;
            case "pause" when previous=="running":Execute("stop");break;
            case "restart" when previous is "running" or "paused":
                Execute("system_reset");if(previous=="paused")Execute("cont");break;

            default:throw new OperatorError("Stato della VM cambiato. Aggiornare la vista.");
        }
    }
    void Quit(){
        if(Done)return;
        // QMP può chiudere il canale prima della risposta. Conta l'uscita del
        // processo di questa sessione, anche in caso di EOF o timeout.
        var timer=Stopwatch.StartNew();
        try{Execute("quit",3000);}
        catch(Exception e) when(e is IOException or OperationCanceledException or OperatorError
            or JsonException or InvalidOperationException){ }
        if(process.WaitForExit((int)Math.Max(0,5000-timer.ElapsedMilliseconds)))return;
        CanForceStop=true;
        throw new OperatorError("QEMU è ancora attiva dopo 5 secondi. Attendi o premi di nuovo Ferma per confermare la terminazione forzata.");
    }
    void ForceQuit(){
        Local.Require(CanForceStop,"Prima richiedi la chiusura di QEMU.");
        if(Done)return;
        // Solo il processo avviato da questo worker. Mai cercare QEMU per nome.
        try{process.Kill();}catch when(process.HasExited){return;}
        Local.Require(process.WaitForExit(5000),"Terminazione non confermata. La TAP resta occupata.");
    }
    public void Dispose(){
        try{Quit();}catch{}finally{CloseHandle(job);process.Dispose();}
    }
}
