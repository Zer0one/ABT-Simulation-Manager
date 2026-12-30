using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AbtSim;

// Un processo per AS. Lo standard input è una pipe privata riservata alla
// chiave. Il monitor QMP usa una socket Unix distinta, in una directory 0700.
internal sealed class Vm : IDisposable
{
    const string Arm = "/usr/bin/qemu-system-arm", Img = "/usr/bin/qemu-img";
    internal const string Arm64 = "/usr/bin/qemu-system-aarch64";
    internal static string Fingerprint(ExtraProfile p) => Local.Hash(p.BaseHash+"|"+p.KernelHash+"|"+p.Model);
    const string ObjectSpec = "secret,id=sec0,file=/dev/stdin";
    readonly object gate = new();
    readonly Process process;
    readonly StreamReader monitor;
    volatile string lastState="stopped";
    long nextProbe;
    bool probing;
    bool disposed;
    public int Pid { get; }

    static void Check(bool ok, string error)
    {
        if (!ok) throw new OperatorError(error);
    }

    static Process Run(string binary, string? key, params string[] args)
    {
        var start = new ProcessStartInfo(binary) {
            UseShellExecute=false, RedirectStandardInput=true, StandardInputEncoding=new UTF8Encoding(false),
            RedirectStandardOutput=true, RedirectStandardError=true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var p = Process.Start(start) ?? throw new OperatorError("Avvio di QEMU non riuscito.");
        try {
            // Nessun messaggio grezzo del processo viene trasmesso alla GUI.
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (key != null) {
                var bytes = Encoding.UTF8.GetBytes(key);
                try { p.StandardInput.BaseStream.Write(bytes); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            p.StandardInput.Close();
            return p;
        }
        catch { Release(p); throw; }
    }

    static void Release(Process p)
    {
        try {
            if (!p.HasExited) { p.Kill(); p.WaitForExit(5000); }
        }
        catch (InvalidOperationException) when (p.HasExited) { }
        finally { p.Dispose(); }
    }

    static void Create(string? key, params string[] args)
    {
        var p = Run(Img, key, args);
        try {
            Check(p.WaitForExit(60000) && p.ExitCode==0, "QEMU non ha creato il disco QCOW2.");
        }
        finally { Release(p); }
    }

    static long DiskSize(string path, bool encrypted)
    {
        using var f = File.OpenRead(path);
        Span<byte> h = stackalloc byte[36];
        f.ReadExactly(h);
        long size = BinaryPrimitives.ReadInt64BigEndian(h[24..]);
        Check(BinaryPrimitives.ReadUInt32BigEndian(h)==0x514649fb &&
              BinaryPrimitives.ReadUInt32BigEndian(h[32..])==(encrypted ? 2u : 0u) &&
              size is > 0 and <= 68719476736, "Formato QCOW2 inatteso.");
        return size;
    }

    static void Prepare(string baseDisk, string disk, bool creating, ExtraProfile? extra, string mac)
    {
        bool raw = extra != null;
        var size = raw ? ExtraGuest.Size : DiskSize(baseDisk, true);
        if (!File.Exists(disk)) {
            Check(creating,"Disco AS assente. Recuperarlo o usare Ripristina.");
            Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
            var tmp = disk+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                // -u registra il riferimento senza aprire la base. Il nodo
                // di backing effettivo viene imposto in sola lettura all'avvio.
                Create(null,"create","-q","-f","qcow2","-u","-F",raw?"raw":"qcow2","-b",baseDisk,tmp,
                    size.ToString(CultureInfo.InvariantCulture));
                if (extra != null) ExtraGuest.InitializeSerial(extra, tmp, mac);
                File.Move(tmp,disk);
            }
            finally { File.Delete(tmp); }
        }
        Check(DiskSize(disk,false)==size,"Dimensione del disco differenziale non compatibile.");
    }

    public static Vm Start(string baseDisk, string kernel, string disk, string model,
                           string mac, string? tap, string key, bool creating=true, string? firmware=null,string? profile=null,
                           bool cache256=false,int? cpuSlot=null,int? secondCpuSlot=null,bool finCache=false,
                           int finCacheMinutes=FinCatalog.DefaultMinutes)
    {
        Check(profile==null || (UnofficialPack.IsCustom(model) ? profile=="pxg3" :
            profile=="siemens" || profile=="pxc" && UnofficialPack.Affects("PXC",model)), "Profilo della AS non valido.");
        ExtraProfile? extra=null;
        if(UnofficialPack.IsCustom(model)){
            Check(key=="","Il profilo aggiuntivo non usa la chiave Siemens.");
            extra=UnofficialPack.Verify(model);
            Check(Fingerprint(extra)==firmware,"Unofficial Pack incompatibile con il disco della stazione.");
            baseDisk=extra.BaseDisk;
            kernel=extra.Kernel;
        }else{
            Check(model is { Length: >0 and <=48 } &&
                  Regex.IsMatch(model,@"\APXC[0-9]{1,3}\.[A-Z][0-9][A-Z0-9]*(?:[-.][A-Z0-9]+)*\z"),
                  "Modello PXC non valido.");
            Check(!string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl) &&
                  Encoding.UTF8.GetByteCount(key)<=2560,"Inserire la chiave del simulatore.");
        }
        Check(mac!=null && Regex.IsMatch(mac,@"\A02(?::[0-9A-Fa-f]{2}){5}\z"),"MAC non valido.");
        Check(tap==null || TapPool.Number(tap)>0,"TAP non valida.");
        Check(File.Exists(extra==null?Arm:Arm64) && File.Exists(Img),"Installare qemu-system-arm e qemu-utils.");
        Check(File.Exists(baseDisk) && File.Exists(kernel),"Base o kernel Siemens assenti.");
        Check(new[]{baseDisk,kernel,disk}.All(Path.IsPathFullyQualified) &&
              Path.GetFullPath(disk)!=Path.GetFullPath(baseDisk),"Percorso disco non valido.");
        try {
            Prepare(baseDisk,disk,creating,extra,mac!);
            if(extra!=null)FinCatalog.Prepare(extra,disk,finCache,finCacheMinutes);
            // Il controllore parte anche al ripristino automatico. I controlli
            // degli archivi e le prove senza TAP usano sempre la base originale.
            string? profileLayer = extra==null && tap!=null && (profile??UnofficialPack.PxcProfile)=="pxc"
                ? UnofficialPack.PxcLayer(model,RuntimeStore.BaseHash,RuntimeStore.KernelHash,disk,profile)
                : null;
            return new Vm(baseDisk,kernel,disk,model,mac!,tap,key,extra:extra,profileLayer:profileLayer,
                          cache256:cache256,cpuSlot:cpuSlot,secondCpuSlot:secondCpuSlot);
        }
        catch (OperatorError) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SocketException
                                  or System.ComponentModel.Win32Exception) {
            throw new OperatorError("Verificare accesso ai dischi, agli eseguibili QEMU e alla TAP.");
        }
    }

    internal static void CheckArchive(string disk,string model,string mac,string key) =>
        CheckArchive(RuntimeStore.BaseDisk,RuntimeStore.Kernel,disk,model,mac,key);

    static void CheckArchive(string basis,string kernel,string disk,string model,string mac,string key)
    {
        // Controllare soltanto la copia appena estratta. Nessun riferimento
        // esterno dell'archivio può determinare quale base verrà aperta.
        var spec=JsonSerializer.Serialize(new{driver="qcow2",file=new{driver="file",filename=disk},backing=(string?)null});
        var check=Run(Img,null,"check","-q","json:"+spec);
        try {
            Check(check.WaitForExit(30000)&&check.ExitCode==0,"QEMU non ha convalidato il disco della AS.");
        } finally { Release(check); }
        using var vm=new Vm(basis,kernel,disk,model,mac,null,key,prelaunch:true);
    }

    Vm(string baseDisk, string kernel, string disk, string model, string mac, string? tap, string key,bool prelaunch=false,
        ExtraProfile? extra=null, string? profileLayer=null, bool cache256=false,int? cpuSlot=null,int? secondCpuSlot=null)
    {
        static string Escape(string value) => value.Replace(",",",,");
        var temp = Directory.CreateTempSubdirectory("abt-qmp-");
        var endpoint = Path.Combine(temp.FullName,"monitor");
        try {
            using var server = new Socket(AddressFamily.Unix,SocketType.Stream,ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(endpoint));
            server.Listen(1);
            string qmp="unix:"+Escape(endpoint)+",server=off";
            const string reduced="tcg,tb-size=256";
            List<string> args = extra!=null ? new(ExtraGuest.Arguments(extra,disk,qmp)) : [
                "-S","-machine","virt-2.8","-cpu","cortex-a15","-m","512M","-accel",cache256?reduced:"tcg",
                "-nodefaults","-no-user-config","-display","none","-monitor","none","-serial","null",
                "-qmp",qmp,
                "-kernel",kernel,"-append","root=/dev/vda console=ttyAMA0,115200 vd_mode=standalone vd_id="+model+" vd_orderinfo="+model,
                "-object",ObjectSpec,
                "-blockdev","driver=file,node-name=parentfile,filename="+Escape(baseDisk)+",read-only=on",
                "-blockdev","driver=qcow2,node-name=parentdisk,file=parentfile,read-only=on,encrypt.format=luks,encrypt.key-secret=sec0"
            ];
            if(extra==null){
                // Il backing è sempre esplicito, anche se il profilo è stato
                // preparato su Windows. Solo il disco della AS è scrivibile.
                if(profileLayer!=null)args.AddRange([
                    "-blockdev","driver=file,node-name=profilefile,filename="+Escape(profileLayer)+",read-only=on",
                    "-blockdev","driver=qcow2,node-name=profiledisk,file=profilefile,backing=parentdisk,read-only=on"
                ]);
                args.AddRange([
                    "-blockdev","driver=file,node-name=asfile,filename="+Escape(disk),
                    "-blockdev","driver=qcow2,node-name=disk0,file=asfile,backing="+(profileLayer==null?"parentdisk":"profiledisk"),
                    "-device","virtio-blk-device,drive=disk0"
                ]);
            }
            if(extra!=null && cache256)args.AddRange(["-accel",reduced]);
            if (tap==null) args.AddRange(["-nic","none"]);
            else args.AddRange(["-netdev","tap,id=net0,ifname="+tap+",script=no,downscript=no",
                                "-device","virtio-net-device,netdev=net0,mac="+mac]);
            process = Run(extra==null?Arm:Arm64,extra==null?key:null,args.ToArray());
            Pid = process.Id;
            using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (!server.Poll(50000,SelectMode.SelectRead)) {
                Check(!process.HasExited,"QEMU non ha aperto il monitor. Verificare immagine, chiave e TAP.");
                timer.Token.ThrowIfCancellationRequested();
            }
            monitor = new StreamReader(new NetworkStream(server.Accept(),ownsSocket:true));
            Check(Read(timer.Token).TryGetProperty("QMP",out _),"Monitor QMP non disponibile.");
            Execute("qmp_capabilities",10000);
            if(prelaunch){
                Check(Execute("query-status").GetProperty("status").GetString()=="prelaunch",
                    "Impossibile confermare l'apertura del disco prima dell'avvio.");
                return;
            }
            Check(secondCpuSlot.HasValue==(extra!=null && cpuSlot.HasValue),"Prenotazione CPU della AS non valida.");
            if(cpuSlot is int slot)
                CpuAffinity.Apply(Pid,Execute("query-cpus-fast"),slot,secondCpuSlot);
            Execute("cont");
            Check(UpdateState()=="running","QEMU non è in esecuzione dopo l’avvio.");
        }
        catch (Exception e) {
            monitor?.Dispose();
            if (process!=null) Release(process);
            if (e is OperationCanceledException) throw new OperatorError("QEMU non ha aperto il monitor entro 90 secondi.");
            throw;
        }
        finally {
            try { File.Delete(endpoint); temp.Delete(); } catch (IOException) { }
        }
    }

    JsonElement Read(CancellationToken token)
    {
        var line = monitor.ReadLineAsync(token).AsTask().GetAwaiter().GetResult();
        if (line==null) throw new OperatorError("QEMU ha chiuso il canale. Verificare immagine, chiave e TAP.");
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }

    JsonElement Execute(string command, int ms=4000)
    {
        using var timer = new CancellationTokenSource(ms);
        var id = Guid.NewGuid().ToString("N");
        try {
            var request = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{execute=command,id})+"\n");
            monitor.BaseStream.WriteAsync(request,timer.Token).AsTask().GetAwaiter().GetResult();
            while (true) {
                timer.Token.ThrowIfCancellationRequested();
                var reply = Read(timer.Token);
                if (!reply.TryGetProperty("id",out var field) || field.GetString()!=id) continue;
                if (reply.TryGetProperty("return",out var value)) return value;
                throw new OperatorError("QEMU ha rifiutato il comando "+command+".");
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or JsonException or SocketException) {
            throw new OperatorError("Nessuna risposta valida al comando QMP "+command+".");
        }
    }

    // Chiamato dal costruttore oppure sotto gate. I comandi richiedono
    // sempre una lettura fresca, anche se la GUI mostra ancora la precedente.
    string UpdateState()
    {
        if (disposed || process.HasExited) return lastState="stopped";
        try {
            var state = Execute("query-status").GetProperty("status").GetString();
            return lastState=state is "running" or "paused" ? state : "fault";
        }
        catch (Exception e) when (e is OperatorError or KeyNotFoundException or InvalidOperationException) {
            return lastState=process.HasExited ? "stopped" : "fault";
        }
        finally { nextProbe=Environment.TickCount64+1800; }
    }

    // L'inventario delle AS non aspetta in serie i timeout di QEMU.
    public string State {
        get {
            if (!Monitor.TryEnter(gate)) return lastState;
            try {
                if (disposed || process.HasExited) return lastState="stopped";
                if (!probing && Environment.TickCount64>=nextProbe) {
                    probing=true;
                    _=Task.Run(()=>{
                        lock (gate) {
                            try { UpdateState(); }
                            finally { probing=false; }
                        }
                    });
                }
                return lastState;
            }
            finally { Monitor.Exit(gate); }
        }
    }

    void Change(string command,string before,string after)
    {
        lock (gate) {
            string state=UpdateState();
            if(command=="cont" && state is "running" or "stopped")return;
            Check(state==before,"Stato della VM cambiato. Aggiornare la vista.");
            Execute(command);
            Check(UpdateState()==after,"QEMU non ha confermato il cambio di stato.");
        }
    }
    public void Pause() => Change("stop","running","paused");
    public void Resume() => Change("cont","paused","running");
    public void Restart()
    {
        lock (gate) {
            string state = UpdateState();
            Check(state is "running" or "paused","AS non avviata.");
            Execute("system_reset");
            if (state=="paused") Execute("cont");
            Check(UpdateState()=="running","QEMU non ha confermato il riavvio.");
        }
    }
    public void Stop()
    {
        lock (gate) {
            if (disposed || process.HasExited) { lastState="stopped"; return; }
            var timer = Stopwatch.StartNew();
            try { Execute("quit",3000); }
            catch (OperatorError) { } // L'uscita può precedere l'ultima risposta.
            Check(process.WaitForExit((int)Math.Max(0,5000-timer.ElapsedMilliseconds)),
                  "QEMU è ancora attiva. Riprovare Ferma.");
            lastState="stopped";
        }
    }
    // Chiamato soltanto dal controllore proprietario dopo un quit fallito.
    // Non terminare mai processi cercati per nome o per PID dal registro.
    public void ForceStop()
    {
        lock(gate){
            if(!disposed && !process.HasExited){
                try { process.Kill(); }
                catch(InvalidOperationException) when(process.HasExited) { }
                Check(process.WaitForExit(5000),"Uscita di QEMU non confermata. Disco e TAP restano riservati.");
            }
            lastState="stopped";
        }
    }

    public void Dispose()
    {
        lock (gate) {
            if (disposed) return;
            try { Stop(); }
            catch (OperatorError) { }
            finally { disposed=true; monitor.Dispose(); Release(process); }
        }
    }

    // Prova del percorso completo con dati sintetici e rete disattivata.
    public static void SelfTest()
    {
        var dir = Directory.CreateTempSubdirectory("abt-prova-");
        try {
            var basis = Path.Combine(dir.FullName,"base.qcow2");
            var layer = Path.Combine(dir.FullName,"as.qcow2");
            var kernel = Path.Combine(dir.FullName,"idle.bin");
            var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            // ARM little endian: WFI e salto all'istruzione precedente.
            File.WriteAllBytes(kernel,[0x03,0xf0,0x20,0xe3,0xfd,0xff,0xff,0xea]);
            Create(key,"create","-q","--object",ObjectSpec,"-f","qcow2","-o",
                   "encrypt.format=luks,encrypt.key-secret=sec0",basis,"16M");
            using var vm = Start(basis,kernel,layer,"PXC7.E400L","02:00:00:00:00:01",null,key);
            Check(vm.State=="running","Avvio di prova fallito.");
            vm.Pause(); Check(vm.State=="paused","Pausa fallita.");
            vm.Resume(); Check(vm.State=="running","Ripresa fallita.");
            vm.Restart(); Check(vm.State=="running","Riavvio fallito.");
            vm.Stop(); Check(vm.State=="stopped","Arresto fallito.");
            using(var tuned=Start(basis,kernel,layer,"PXC7.E400L","02:00:00:00:00:01",null,key,
                                  creating:false,cache256:true,cpuSlot:CpuAffinity.Capacity>1 ? 1 : 0)){
                tuned.Pause();
                tuned.Resume();
                tuned.Restart();
                Check(tuned.State=="running","Prova delle ottimizzazioni PXC fallita.");
                tuned.Stop();
            }
            if(File.Exists(Arm64))TestArm64(dir.FullName);
            // Stesso percorso dell'import reale, senza usare il runtime installato.
            const string model="PXC7.E400L";
            var archive=Path.Combine(dir.FullName,"test.abtsim");
            var restored=Path.Combine(dir.FullName,"test.qcow2");
            var id=Local.Hash("project/Dev_1");
            var version=Local.Hash(Local.FileHash(basis)+"|"+Local.FileHash(kernel)+"|"+model);
            long size=DiskSize(basis,true);
            using(var disk=File.OpenRead(layer))
                StationArchive.SaveLayer(archive,"Test","AS_1",id,model,version,disk,size,
                    ModelCatalog.ExportHeader(disk,size,basis),overwrite:false);
            StationArchive.RestoreLayer(archive,id,model,restored,size,version,disk=>ModelCatalog.ImportHeader(disk,basis));
            Check(Local.FileHash(restored)==Local.FileHash(layer),"Contenuto del disco modificato durante il trasferimento.");
            CheckArchive(basis,kernel,restored,model,SimulationProject.VmMac(id),key);
            var previous=Path.Combine(dir.FullName,"previous.qcow2");
            File.WriteAllText(previous,"original");
            try {
                Engine.CommitLayer(restored,previous,true,()=>throw new InvalidOperationException("test"));
                throw new OperatorError("Mancato annullamento della sostituzione del disco.");
            } catch(InvalidOperationException e) when(e.Message=="test") {}
            Check(File.ReadAllText(previous)=="original","Mancato ripristino del disco precedente.");
            Engine.CommitLayer(layer,previous,true,()=>{});
            Check(DiskSize(previous,false)==size,"Mancata conferma del ripristino del disco.");
        }
        finally { dir.Delete(recursive:true); }
    }

    static void TestArm64(string path)
    {
        var extra=new ExtraProfile("PXG3.W100-2",Path.Combine(path,"test.raw"),
            Path.Combine(path,"arm64.bin"),Path.Combine(path,"test.eeprom"),"","");
        // AArch64 sintetico: WFI e salto all'istruzione precedente.
        File.WriteAllBytes(extra.Kernel,[0x7f,0x20,0x03,0xd5,0xff,0xff,0xff,0x17]);
        foreach(string file in new[]{extra.BaseDisk,extra.Eeprom,extra.Clock})
            File.WriteAllBytes(file,new byte[4096]);
        string disk=Path.Combine(path,"pxg3.qcow2");
        Create(null,"create","-q","-f","qcow2","-F","raw","-b",extra.BaseDisk,disk);
        foreach(bool cache in new[]{false,true})
        foreach(bool pin in new[]{false,true}){
            if(pin && CpuAffinity.Capacity<2)continue;
            using var vm=new Vm(extra.BaseDisk,extra.Kernel,disk,extra.Model,"02:00:00:00:00:02",null,"",
                extra:extra,cache256:cache,cpuSlot:pin?0:null,secondCpuSlot:pin?1:null);
            void Verify(){
                var cpus=vm.Execute("query-cpus-fast");
                Check(cpus.GetArrayLength()==2,"CPU PXG3 inattese.");
                static string Mask(int tid) => File.ReadLines($"/proc/{tid}/status")
                    .Single(line=>line.StartsWith("Cpus_allowed_list:")).Split(':')[1].Trim();
                var all=Mask(Environment.ProcessId);
                Check(Mask(vm.Pid)==all,"Affinità del thread principale alterata.");
                var masks=cpus.EnumerateArray().Select(c=>Mask(c.GetProperty("thread-id").GetInt32())).ToArray();
                Check(pin ? masks.All(s=>int.TryParse(s,out _)) && masks[0]!=masks[1] :
                    masks.All(s=>s==all),"Verifica affinità PXG3 fallita.");
            }
            Verify();
            vm.Restart();
            Verify();
            vm.Stop();
        }
    }
}
