using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;

namespace DiskScope;

static class Bench
{
    public static async Task Run(string[] args)
    {
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        var log=Path.GetFullPath(args[1]);
        void Log(string s)=>File.AppendAllText(log,s+"\n");
        File.WriteAllText(log,"Starting\n");
        var w=new MainWindow{EnableMft=true,WindowState=WindowState.Maximized};
        int code=1;
        try
        {
            MftScan.Timings.Tune=args[0]=="--tune";
            bool profile=args[0] is "--profile" or "--tune";
            if(profile) MftScan.Timings.ProfileLog=Log;
            w.Show();
            await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            var timer=Stopwatch.StartNew();
            w.StartScan(Path.GetFullPath(args[2]),true);
            var scan=w.active!;
            async Task Wait(Func<bool> ready)
            {
                while(!ready())
                {
                    if(!w.IsVisible || scan.Stop.IsCancellationRequested) throw new OperationCanceledException();
                    if(scan.MftFallback!=null || scan.Error!=null) throw new IOException(scan.MftFallback??scan.Error);
                    if(timer.Elapsed.TotalMinutes>6) throw new TimeoutException();
                    await Task.Delay(5);
                }
            }
            await Wait(()=>w.data?.Request.Complete==true && w.Map.PaintedView==w.data &&
                w.MainList.PaintedView==w.data && w.TypeList.PaintedView==w.data && w.Map.CellCount>0);
            var painted=timer.Elapsed;
            var item=await w.Dispatcher.InvokeAsync(w.Map.ProbeSelection,DispatcherPriority.Input);
            if(item==null) throw new Exception("Map hit test failed");
            await Wait(()=>Equals(w.MainList.PaintedSelection,item) && Equals(w.Map.Selected,item));
            var elapsed=timer.Elapsed;
            var t=scan.MftTimes;
            var excluded=t.Approval+t.Diagnostics;
            Log($"MFT={scan.UsedMft} reused={scan.Reused} {t}");
            Log($"wall={elapsed.TotalSeconds:F3} approval/launch={t.Approval.TotalSeconds:F3} diagnostics={t.Diagnostics.TotalSeconds:F3} painted={(painted-excluded).TotalSeconds:F3} interactive={(elapsed-excluded).TotalSeconds:F3}");
            Log($"files={scan.Root.Files} folders={scan.Root.Folders} bytes={scan.Root.Size} allocated={scan.Root.Allocated} duplicates={scan.Duplicates} tiles={w.Map.CellCount} view={w.ActualWidth}x{w.ActualHeight}");
            if(!scan.UsedMft || scan.Reused!=0 || scan.Root.Files==0) throw new Exception("Invalid full scan");
            await scan.Saving;
            Log($"{scan.CacheNote} peakMiB={Process.GetCurrentProcess().PeakWorkingSet64>>20}");
            if(args.ElementAtOrDefault(3)=="--verify")
            {
                var view=w.data!;
                if(view.Mapped!=scan.Root.Size || view.Total!=scan.Root.Size ||
                    view.Files!=scan.Root.Files || view.Types.Sum(k=>k.Files)!=scan.Root.Files)
                    throw new InvalidDataException("Totals disagree");
                var folder=view.Tiles.First(t=>t.Item.IsFolder && t.Item.Files>0).Item;
                var op=Stopwatch.StartNew();
                w.Map.Open!(folder);
                await Wait(()=>w.data?.Request.Scope==folder && w.Map.PaintedView==w.data);
                Log($"Folder zoom {op.ElapsedMilliseconds} ms");
                w.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(()=>w.data?.Request.Scope==scan.Root && w.Map.PaintedView==w.data);
                op.Restart();
                w.FilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(()=>w.data?.Request.Flat==true && w.MainList.PaintedView==w.data);
                if(w.data!.Rows.Length!=scan.Root.Files) throw new InvalidDataException("Missing file rows");
                Log($"File View sort {op.ElapsedMilliseconds} ms");
                op.Restart();
                w.Search.Text="readme";
                await Wait(()=>w.data?.Request.Search=="readme" && w.MainList.PaintedView==w.data);
                Log($"Search including debounce {op.ElapsedMilliseconds} ms, {w.data!.Rows.Length} rows");
                var matches=w.data;
                op.Restart();
                await Task.Run(()=>{
                    // Exercise the CSV formatter without leaving user filenames on disk.
                    using var output=new StreamWriter(Stream.Null);
                    matches.Export(output);
                });
                Log($"CSV formatting {op.ElapsedMilliseconds} ms, peakMiB={Process.GetCurrentProcess().PeakWorkingSet64>>20}");
            }
            Log("PASS");
            code=0;
        }
        catch(Exception e){ Log(e.ToString()); }
        finally{w.Close();Application.Current.Shutdown(code);}
    }
}
