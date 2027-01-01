using System.IO;
using System.Windows;

namespace DiskScope;
public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
        Theme.Set(true);
        if (e.Args.FirstOrDefault() == "--test") { await Checks.Run(e.Args); return; }
        if(e.Args.FirstOrDefault() is "--measure" or "--profile" or "--tune")
        {
            await Bench.Run(e.Args);
            return;
        }
        bool full=e.Args.FirstOrDefault()=="--mft";
        string path = e.Args.ElementAtOrDefault(full?1:0) ?? Path.GetPathRoot(Environment.SystemDirectory)!;
        var window = new MainWindow { EnableMft=true };
        window.Show();
        window.StartScan(Path.GetFullPath(path),full);
    }
}
