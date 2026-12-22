namespace AbtSim;
internal static class Program
{
    [STAThread] public static int Main(string[] args){
        bool test=args.Length==1&&args[0] is "--test-web" or "--test-helper";
        bool web=string.Equals(Path.GetFileName(Environment.ProcessPath),Channels.GuiExe,StringComparison.OrdinalIgnoreCase);
        bool worker=args.Length==2&&args[0]=="--probe-agent";
        try{
            if(VmProcess.IsVm){
                if(args.Length!=2||args[0] is not ("--agent" or "--switch"))return 2;
                using var registration=VmProcess.Claim(args[0][2..],args[1]);
                if(args[0]=="--switch")return SwitchHost.Run(args[1]);
                Local.SetHelperRoot(new HelperStorage(Local.Profile).Current);
                using var vm=new MonitorWorker();
                return vm.Run(args[1]);
            }
            if(web){
                if(args is ["--local-auto-start","on" or "off" or "status"])
                    return HelperLogin.ConfigureLocal(args[1]).GetAwaiter().GetResult();
                if(args.Length!=0 && !test)return 2;
                return LocalWeb.Serve(test).GetAwaiter().GetResult();
            }
            if(args.Length!=0&&args[0]=="--tap-admin")return TapDevices.RunElevated(args);
            if(worker||args.FirstOrDefault() is "--initialize" or "--probe-image" or "--check-models")
                Local.SetHelperRoot(new HelperStorage(Local.Profile).Current);
            if(args.Length==1&&args[0] is "--initialize" or "--probe-image" or "--check-models")return Diagnostics.Run(args[0]);
            if(args.Length==2&&args[0]=="--probe-image")return Diagnostics.Run(args[0],args[1]);
            if(worker){using var vm=new MonitorWorker(isolated:true);return vm.Run(args[1]);}
            bool automatic=args is ["--from-gui"] or ["--from-login"];
            if(args.Length!=0&&!automatic&&(!test||args[0]!="--test-helper"||!Console.IsInputRedirected))return 2;
            using var single=new Mutex(true,Channels.HelperMutex,out bool acquired);
            if(!acquired){
                if(test)return 3;
                if(automatic)return 0;
                MessageBox.Show("L’Helper è già attivo. Controlla l’area di notifica di Windows.","ABT Simulation Manager");
                return 0;
            }
            using var registrationHelper=test?null:VmProcess.RegisterHelper();
            ApplicationConfiguration.Initialize();
            using var tray=new Tray(test);
            Application.Run(tray);
            return 0;
        }catch(Exception e){
            if(test||worker||args.Length!=0){Console.Error.WriteLine(Local.Error(e));return 1;}
            MessageBox.Show(Local.Error(e),"ABT Simulation Manager",MessageBoxButtons.OK,MessageBoxIcon.Error);return 1;
        }
    }
}
