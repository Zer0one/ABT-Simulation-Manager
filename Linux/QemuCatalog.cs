using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AbtSim;

internal sealed record QemuOption(string Id,string Label,string? Version,bool Available,string? Reason);

// La VM e qemu-img usano unicamente l'installazione di sistema.
internal static class QemuCatalog
{
    internal const string DefaultId="system";
    const string Arm="/usr/bin/qemu-system-arm", Img="/usr/bin/qemu-img";

    static string Label()
    {
        try {
            if(File.ReadLines("/etc/os-release").Any(s=>s is "ID=debian" or "ID=\"debian\"" or "ID='debian'"))
                return "APT · /usr/bin";
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException) { }
        return "/usr/bin";
    }

    internal static QemuOption Inspect()
    {
        string label=Label();
        string? version=null;
        try {
            if(!File.Exists(Arm)||!File.Exists(Img))
                throw new OperatorError("Installare qemu-system-arm e qemu-utils.");
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string Run(string binary,params string[] args)=>Probe(binary,args,timeout).GetAwaiter().GetResult();
            version=Version(Run(Arm,"--version"),"QEMU emulator");
            if(Version(Run(Img,"--version"),"qemu-img")!=version)
                throw new OperatorError("qemu-system-arm e qemu-img hanno versioni diverse.");
            if(!Regex.IsMatch(Run(Arm,"-machine","help"),@"(?m)^[ \t]*virt-2\.8(?:\s|$)"))
                throw new OperatorError("Macchina virt-2.8 non disponibile.");
            if(!Regex.IsMatch(Run(Arm,"-cpu","help"),@"(?m)^[ \t]*cortex-a15(?:\s|$)"))
                throw new OperatorError("CPU cortex-a15 non disponibile.");
            return new(DefaultId,label,version,true,null);
        }catch(Exception e) when(e is OperatorError or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or OperationCanceledException
            or InvalidOperationException or AggregateException){
            string reason=e switch {
                OperatorError=>e.Message,
                OperationCanceledException=>"Tempo di verifica QEMU scaduto o risposta troppo grande.",
                _=>"Impossibile verificare gli eseguibili QEMU."
            };
            return new(DefaultId,label,version,false,reason);
        }
    }

    static string Version(string text,string name)
    {
        var match=Regex.Match(text,@"(?m)^"+Regex.Escape(name)+@" version ([0-9]+\.[0-9][0-9a-zA-Z.+_-]{0,47})(?=\s|$)");
        if(!match.Success)throw new OperatorError("Versione QEMU non riconosciuta.");
        return match.Groups[1].Value;
    }

    internal static async Task<string> Probe(string binary,string[] args,CancellationTokenSource limit)
    {
        var token=limit.Token;
        token.ThrowIfCancellationRequested();
        var info=new ProcessStartInfo(binary){WorkingDirectory="/",UseShellExecute=false,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
        info.Environment.Clear();
        info.Environment["LC_ALL"]="C";
        foreach(var arg in args)info.ArgumentList.Add(arg);
        using var process=Process.Start(info)??throw new OperatorError("QEMU non avviabile.");
        async Task<string> Read(StreamReader reader)
        {
            var buffer=new char[32769];
            int length=await reader.ReadBlockAsync(buffer,token);
            if(length==buffer.Length)limit.Cancel();
            return new string(buffer,0,length);
        }
        try {
            process.StandardInput.Close();
            var output=Task.WhenAll(Read(process.StandardOutput),Read(process.StandardError));
            await process.WaitForExitAsync(token);
            var text=await output.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if(process.ExitCode!=0)throw new OperatorError("Verifica QEMU non riuscita.");
            return string.Join('\n',text);
        }finally{
            if(!process.HasExited){
                process.Kill(entireProcessTree:true);
                process.WaitForExit(500);
            }
        }
    }
}
