using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
namespace DiscScope;
static class Checks
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    static extern bool CreateHardLinkW(string link, string target, IntPtr attrs);
    static string output="";
    static void Log(string text)=>File.AppendAllText(output,text+"\n");
    static void Check(bool ok,string label)
    {
        if (!ok) throw new Exception(label);
        Log("OK "+label);
    }
    static void Snapshot(FrameworkElement w,string name)
    {
        w.UpdateLayout();
        var image=new RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,PixelFormats.Pbgra32);
        if (w is Window) image.Render(w);
        else
        {
            var canvas=new DrawingVisual();
            using (var dc=canvas.RenderOpen()) dc.DrawRectangle(new VisualBrush(w),null,new Rect(w.RenderSize));
            image.Render(canvas);
        }
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream=File.Create(Path.Combine(Path.GetDirectoryName(output)!,name+".png"));
        encoder.Save(stream);
    }

    public static async Task Run(string[] args)
    {
        output=Path.GetFullPath(args[1]);
        File.WriteAllText(output,"Starting\n");
        Application.Current.ShutdownMode=ShutdownMode.OnExplicitShutdown;
        var temp=Directory.CreateTempSubdirectory("DiscScope-check-");
        int code=1;
        try
        {
            var linkCsv=Path.Join(temp.FullName,"links.csv");
            Check(MftChecks.Verify(linkCsv),"MFT wire protocol, split attributes, reparse points and hard links");
            File.Delete(linkCsv);
            Check(await MftChecks.CheckHelper(),"Rust MFT helper authenticates local client and rejects invalid volume");
            var w=new MainWindow{ShowInTaskbar=false,ShowActivated=false,Left=-4000,Top=-4000,WindowStartupLocation=WindowStartupLocation.Manual};
            w.Show();
            Check(Theme.Dark && w.ThemeIcon.Text=="\uE706","dark startup and theme switch");
            var root=temp.FullName;
            string[] names=["Users","Windows","Program Files","Games","Projects","Downloads","ProgramData","Tools","Photos","Drivers","Recovery","Libraries","Music","Videos","Temp","Fonts"];
            string[] kinds=[".dll",".mp4",".sys",".exe",".zip",".jpg",".docx",".png",".bin",".psd",".log",".msi",".csv"];
            long expected=0;
            for(int i=0;i<names.Length;i++)
            {
                string parent=Directory.CreateDirectory(Path.Join(root,names[i])).FullName;
                for(int j=0;j<15;j++)
                {
                    string folder=Directory.CreateDirectory(Path.Join(parent,(i==0 && j==0)?"Guest":names[(i+j+2)%names.Length])).FullName;
                    int n=1_800_000/((i+1)*(i+1)*(j+1));
                    expected+=n;
                    File.WriteAllBytes(Path.Join(folder,"Data_"+j+kinds[(i+j)%kinds.Length]), new byte[n]);
                }
            }
            var times=new List<double>();
            var timer=new DispatcherTimer {Interval=TimeSpan.FromMilliseconds(16)};
            var sw=Stopwatch.StartNew();
            timer.Tick+=(_,_)=>{
                double dt=sw.Elapsed.TotalMilliseconds;
                if(dt>180 && times.Count>0 && times.Count(t=>t>180)<5)
                    Log($"Interval {dt:F0}ms at {w.active?.Root.Files} files. Gen2 collections {GC.CollectionCount(2)}. Heap {GC.GetTotalMemory(false)/1048576} MiB");
                times.Add(dt);sw.Restart();
            };
            timer.Start();
            async Task Wait(Func<bool> ready)
            {
                var clock=Stopwatch.StartNew();
                while(!ready())
                {
                    await Task.Delay(30);
                    if(clock.Elapsed.TotalMinutes>4) throw new TimeoutException();
                }
            }
            w.StartScan(root);
            await Wait(()=>w.data?.Request.Complete==true);
            var scan=w.active!;
            Check(scan.Error==null && scan.Root.Files==240 && scan.Root.Size==expected && scan.Root.Folders==256,"recursive scan sizes and counts");
            Log($"Allocated {scan.Root.Allocated} logical {scan.Root.Size} estimated {scan.Estimated}");
            Check(scan.Estimated==0 && scan.Root.Allocated>0 && scan.Root.WalkFiles(default).Any(f=>f.Size==1800000 && f.Allocated>=f.Size),"native allocated sizes");
            var view=w.data!;
            Check(view.Rows.Length==16 && view.Rows.First().Name=="Users" && view.Types.Sum(t=>t.Size)==expected,"tree sorting and types");
            Snapshot(w,"window");
            // Deep selections must open the entire ancestor chain in the table.
            var deep=view.Rows[0].Children![0].Children![0];
            w.Map.Select!(deep);
            await Wait(()=>w.data!.Rows.Contains(deep));
            Check(w.MainList.Selection==deep,"nested treemap selection");
            w.MainList.PickAll();
            var shown=w.data!.Rows.Where(FileActions.IsFile).ToArray();
            Check(shown.Length>0 && shown.Length<scan.Root.Files && w.Picks.Count==shown.Length &&
                w.Picks.Keys.SequenceEqual(shown.Select(f=>new RowKey(f))) &&
                scan.Root.WalkFiles(default).All(f=>w.Picks.Contains(f)==shown.Contains(f)),
                "tree select-all excludes folders and collapsed descendants");
            w.TreeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.MainList.Open!(view.Rows[0]);
            await Wait(()=>w.data?.Request.Scope==view.Rows[0]);
            w.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>w.data?.Request.Scope==scan.Root);
            void SideButton(UIElement source,MouseButton button)
            {
                var evt=new MouseButtonEventArgs(Mouse.PrimaryDevice,Environment.TickCount,button)
                    {RoutedEvent=Mouse.PreviewMouseDownEvent};
                source.RaiseEvent(evt);
                Check(evt.Handled,$"{button} handled before table or map selection");
            }
            SideButton(w.MainList,MouseButton.XButton2);
            await Wait(()=>w.data?.Request.Scope==view.Rows[0]);
            SideButton(w.Map,MouseButton.XButton1);
            await Wait(()=>w.data?.Request.Scope==scan.Root);
            Check(w.ForwardButton.IsEnabled,"mouse navigation preserves forward history");
            w.Map.ZoomTo(new Rect(w.Map.ActualWidth*.25,w.Map.ActualHeight*.25,w.Map.ActualWidth*.25,w.Map.ActualHeight*.25));
            await Task.Delay(100);
            Check(w.Map.Scale==4 && w.Map.Area.X==.25 && w.Map.CellCount>0 && w.FitButton.IsVisible,"treemap rectangle zoom and hit regions");
            Snapshot(w.Map,"zoom-area");
            SideButton(w.Map,MouseButton.XButton1);
            Check(w.Map.Area==TreeMap.Full && !w.FitButton.IsVisible,"Back restores full treemap");
            SideButton(w.Map,MouseButton.XButton2);
            Check(w.Map.Scale==4,"Forward restores zoom rectangle");
            w.FitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(w.Map.Area==TreeMap.Full,"fit treemap");
            var grouped=MftChecks.SmallFiles();
            w.MainList.Open!(grouped);
            await Wait(()=>w.data?.Request.Scope==grouped);
            var initial=w.data!;
            var smallDir=initial.Tiles.Single(t=>t.Item.Name=="Small");
            var group=smallDir.Children!.Single().Item;
            var snapshot=Path.Join(root,"compact-test.dsi");
            if(DriveIndex.Open(root,true,snapshot,default) is {} compactIndex)
            {
                compactIndex.Save(grouped,new(),default);
                var reopened=DriveIndex.Open(root,false,snapshot,default);
                var expectedNames=smallDir.Item.ChildKeys().ToDictionary(k=>k.FileId,k=>k.Name.ToString());
                long sum=0;
                bool valid=reopened!=null && reopened.TryRead(smallDir.Item,(name,attributes,time,size,disk,id)=>{
                    if(!expectedNames.Remove(id,out var expectedName) || expectedName!=name || size!=disk)
                        throw new InvalidDataException("Compact index row mismatch");
                    sum+=size;
                },out _);
                Check(valid && expectedNames.Count==0 && sum==group.Size,"10,000 compact files survive encrypted index reload");
            }
            Check(group.IsGroup && group.Parent==smallDir.Item && group.Size==10000L*512*1024 &&
                initial.Files==10003 && initial.Mapped==grouped.Size && initial.Types.Sum(t=>t.Size)==grouped.Size &&
                initial.Tiles.Single(t=>t.Item.IsGroup).Size==328000,"compact small files and folders grouped per parent");
            w.Map.Open!(group);
            await Wait(()=>w.data?.Request.Scope==smallDir.Item);
            Check(w.data!.Tiles.Length==10000 && w.data.Rows.Length==10000 && w.data.Mapped==group.Size,
                "zoom into 10,000 individual small files");
            w.MainList.Pick(1,ModifierKeys.None);
            w.MainList.Pick(5,ModifierKeys.Shift);
            Check(w.Picks.Count==5 && w.Picks.Contains(w.data.Rows[4]),"range selection of compact MFT rows");
            w.MainList.Pick(2,ModifierKeys.Control);
            w.MainList.Pick(4,ModifierKeys.None,true);
            Check(w.Picks.Count==4 && !w.Picks.Contains(w.data.Rows[1]),"Ctrl toggle and context menu preserve selection");
            w.MainList.PickAll();
            Check(w.Picks.HasSnapshot && w.Picks.Count==10000 && !w.Picks.Contains(smallDir.Item) &&
                w.Picks.Summary.Contains(Format.Size(group.Size)),"select all excludes root and uses cached totals");
            w.MainList.Pick(2,ModifierKeys.Control);
            Check(w.Picks.Count==9999 && !w.Picks.Contains(w.data.Rows[1]) &&
                w.Picks.Keys.Count()==9999,"deselect compact file from select-all");
            w.MainList.Pick(2,ModifierKeys.Control);
            Check(w.Picks.Count==10000 && w.Picks.Contains(w.data.Rows[1]),"restore select-all exclusion");
            var review=new DeleteDialog(w,w.Picks.Keys.ToArray(),true){ShowActivated=false,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-4000,Top=-4000};
            review.Show();
            await Task.Delay(100);
            Snapshot(review,"review");
            review.Close();
            Check(w.Picks.Count==10000 && w.data.Rows.Length==10000,"cancel selection review without changes");
            w.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>w.data?.Request.Scope==grouped);
            w.Map.Open!(w.data!.Tiles.Single(t=>t.Item.IsGroup).Item);
            await Wait(()=>w.data?.Request.Detail==1);
            Check(w.data!.Tiles.Length==4 && w.data.Mapped==grouped.Size,"in-place zoom reveals small file and folder");
            w.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>w.data?.Request.Detail==0);
            Check(w.data!.Tiles.Length==3 && w.data.Request.Scope==grouped,"Back restores grouping");
            w.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>w.data?.Request.Scope==scan.Root);
            var compactView=ViewData.Build(initial.Request with {Flat=true,Scope=smallDir.Item},default);
            w.MainList.Update(compactView,true);
            var staleKey=compactView.Rows.Key(0);
            grouped.Index!.RemoveFiles([staleKey]);
            w.MainList.Redraw();
            await Wait(()=>w.MainList.PaintedView==compactView);
            Check(staleKey.Parent==null,"File View redraw tolerates retired compact row");
            w.MainList.Update(w.data,true);
            Entry Fixture(Entry? parent, int level, int index)
            {
                if (level==5)
                {
                    long size=1_000_000/(1+index);
                    return new Entry($"part-{index}.dat",parent) { Extension=".dat",Size=size,Allocated=size };
                }
                var dir=new Entry("Folder "+index,parent);
                dir.Children=Enumerable.Range(0,level==0?1:level==4?128:7)
                    .Select(i=>Fixture(dir,level+1,i)).ToArray();
                dir.Size=dir.Children.Sum(item=>item.Size);
                dir.Files=dir.Children.Sum(item=>item.IsFolder?item.Files:1);
                return dir;
            }
            var dense=Fixture(null,0,0);
            var denseView=ViewData.Build(view.Request with {Scope=dense},default);
            var allView=ViewData.Build(denseView.Request with {FileMap=true},default);
            Check(allView.Tiles.Length==dense.Files && dense.Files>40000,"file map beyond old limit");
            w.Map.Data=denseView;
            w.Map.Refresh();
            var draw=Stopwatch.StartNew();
            w.Map.UpdateLayout();
            await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
            Log($"Dense layout and paint submission {draw.ElapsedMilliseconds}ms");
            await Task.Delay(150);
            Snapshot(w.Map,"detail");
            Check(w.Map.CellCount>4000,$"deep map rendered {w.Map.CellCount:N0} selectable tiles");
            var library = new Entry("Library",null) {Children=[]};
            Entry Folder(Entry parent,string name,long size)
            {
                var folder = new Entry(name,parent) {Size=size,Children=[]};
                parent.Children=[..parent.Children!,folder];
                return folder;
            }
            var games=Folder(library,"Games",712);
            var title=Folder(games,"God of War III Remastered",304);
            var game=Folder(title,"game",301);
            var exec=Folder(game,"EXEC",294);
            var wad=Folder(exec,"WAD",215);
            void Populate(Entry parent,int count)
            {
                parent.Children=Enumerable.Range(0,count).Select(i=>new Entry($"File {i}",parent)
                    {Size=parent.Size/count,Extension=".dat"}).ToArray();
            }
            Populate(wad,100);
            Populate(Folder(games,"Other games",408),102);
            Entry Branch(Entry parent,string name,long size)
            {
                var child=Folder(parent,name,size);
                if(parent.Size>size)
                    parent.Children=[..parent.Children!,new Entry("sibling.dat",parent)
                        {Size=parent.Size-size,Extension=".dat"}];
                return child;
            }
            var programs=Folder(library,"Program Files (x86)",2262);
            var steam=Branch(programs,"Steam",2135);
            var apps=Branch(steam,"steamapps",2083);
            var common=Branch(apps,"common",1586);
            var finals=Folder(common,"The Finals",716);
            Populate(Folder(common,"Arc Raiders",533),30);
            Populate(Folder(common,"Other",337),19);
            var discovery=Branch(finals,"Discovery",711);
            var content=Branch(discovery,"Content",705);
            var paks=Branch(content,"Paks",705);
            Populate(paks,18);
            foreach(var (name,size) in new[]{("Users",1801),("Program Files",890),
                ("Xilinx",487),("Windows",433),("System",320),("Other",327)})
                Populate(Folder(library,name,size),100);
            void Scale(Entry dir)
            {
                dir.Size=(long)(dir.Size*107374182.4);
                if(dir.Children!=null) foreach(var item in dir.Children) Scale(item);
            }
            Scale(library);
            w.Map.Data=ViewData.Build(view.Request with {Scope=library},default);
            w.Map.Refresh();
            await Task.Delay(100);
            Snapshot(w.Map,"folders");
            Check(w.Map.Heading(games)!=null && w.Map.Heading(title)!=null,"nested game title in default window");
            w.Width=1536; w.Height=960;
            await Task.Delay(100);
            Snapshot(w.Map,"folders-large");
            Check(w.Map.Heading(title)!=null,"nested game title at desktop size");
            var segments=new[]{finals,discovery,content,paks}.Select(w.Map.Heading).ToArray();
            Check(segments.All(r=>r!=null && r.Value.Y==segments[0]!.Value.Y) &&
                segments.Zip(segments.Skip(1)).All(pair=>pair.First!.Value.Right<=pair.Second!.Value.Left),
                "four nested folders share one line with separate targets");
            Check(w.Map.Heading(programs)?.Y==w.Map.Heading(common)?.Y &&
                w.Map.Heading(common)?.Bottom<=w.Map.Heading(finals)?.Top,
                "branching folders retain a separate heading");
            Check(Surface.SmallSize(999,1_000_000) && !Surface.SmallSize(1000,1_000_000),
                "small size threshold");
            w.Width=1320; w.Height=860;
            w.Map.Data=w.data;
            w.Map.Refresh();
            var linkRoot=Directory.CreateDirectory(Path.Join(root,"checks")).FullName;
            string file=Path.Join(linkRoot,"source.bin");
            File.WriteAllBytes(file,new byte[32768]);
            Check(CreateHardLinkW(Path.Join(linkRoot,"alias.bin"),file,0),"hard link fixture");
            var testScan=new Scan(linkRoot);
            await testScan.Run();
            Check(testScan.Root.Size==65536 && testScan.Duplicates==1 && testScan.Root.Allocated==32768,"hard link disk usage");
            await VerifyIndex(root);
            var rq=view.Request with {Flat=true,Filter=".dll", FileMap=true};
            var filtered=ViewData.Build(rq,default,view);
            var restored=ViewData.Build(view.Request,default,filtered);
            Check(restored.Files==240 && restored.Visible==expected && filtered.Files<240,"clear filter totals");
            w.MainList.Expand!(view.Rows[0]);
            await Wait(()=>w.data?.Rows.Length==31);
            w.MainList.Open!(view.Rows[0]);
            await Wait(()=>w.data?.Request.Scope==view.Rows[0]);
            w.BackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>w.data?.Request.Scope==scan.Root);
            w.Search.Text="data_1.";
            await Wait(()=>w.data?.Rows.Length==16 && w.data.Request.Flat);
            w.TypeList.FilterClick!(".mp4");
            await Wait(()=>w.data?.Request.Filter==".mp4");
            Check(w.data!.Rows.Length>0 && w.data.Rows.All(r=>r.Extension==".mp4"),"search, filter and history");
            w.MainList.PickAll();
            Check(w.Picks.Count==w.data.Rows.Length && w.Picks.Keys.SequenceEqual(w.data.Rows.Files()) &&
                w.data.Rows.All(w.Picks.Contains) && !w.Picks.Contains(view.Rows[0]),"select-all respects search and filter");
            string csv=Path.Join(root,"out.csv");
            File.WriteAllText(csv,"original");
            var priorFiles=Directory.GetFiles(root).ToHashSet();
            try { ViewData.WriteCsv(csv,writer=>{ writer.Write("partial"); throw new IOException("test write failure"); }); }
            catch(IOException ex) when(ex.Message=="test write failure") { }
            Check(File.ReadAllText(csv)=="original" && priorFiles.SetEquals(Directory.GetFiles(root)),
                "failed CSV export preserves destination and removes temporary file");
            w.data.Export(csv);
            Check(File.ReadLines(csv).Count()==w.data.Rows.Length+1,"CSV export");
            w.TreeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            w.FilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Wait(()=>w.data?.Rows.Length==240);
            w.Map.Select!(w.data!.Tiles[0].Item);
            w.MainList.SortClick!(Column.Name);
            await Wait(()=>w.data?.Request.Order.Key==Column.Name);
            w.Width=950; w.Height=650;
            ((Button)w.ThemeIcon.Parent).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(100);
            Snapshot(w,"compact");
            if (args.ElementAtOrDefault(2)=="--actions")
            {
                // Only exercise the shell on a newly generated private fixture.
                var fixture=Directory.CreateDirectory(Path.Join(root,"DiscScope recycle test")).FullName;
                string original=Path.Join(fixture,"DiscScope test "+Guid.NewGuid().ToString("N")+".tmp");
                string other=Path.Join(fixture,"DiscScope alias "+Guid.NewGuid().ToString("N")+".tmp");
                File.WriteAllBytes(original,new byte[32768]);
                Check(CreateHardLinkW(other,original,0),"recycle fixture created");
                w.StartScan(fixture);
                await Wait(()=>w.data?.Request.Complete==true);
                var fresh=w.active!;
                var target=w.data!.Rows.Single(row=>row.Allocated>0);
                var oc=FileActions.OneCommander(target);
                Check(!oc.UseShellExecute && oc.Arguments==$"/select,\"{target.FullPath}\"" &&
                    FileActions.OneCommander(fresh.Root).ArgumentList.SequenceEqual(new[]{"-o",fixture,"-newtab"}),
                    "OneCommander selects the exact file and opens folders in a new tab");
                Check(!FileActions.IsFile(fresh.Root) && !FileActions.IsFile(group),"folders and groups protected");
                w.Map.Select!(target);
                await w.DeleteFiles([new(target)],false);
                await Wait(()=>w.data?.Request.Scope==fresh.Root && w.data.Rows.Length==1);
                var updated=w.data!;
                Check(!File.Exists(target.FullPath) && File.Exists(updated.Rows[0].FullPath) &&
                    fresh.Root.Files==1 && fresh.Root.Size==32768 && fresh.Root.Allocated==32768 &&
                    updated.Rows[0].Allocated==32768 && updated.Mapped==32768 && fresh.Duplicates==0 &&
                    updated.Types.Single().Files==1 && !FileActions.IsFile(target),"Windows recycle and hard-link allocation transfer");
                w.Search.Text="DiscScope";
                await Wait(()=>w.data?.Request.Search=="DiscScope");
                Check(w.data!.Rows.Length==1 && w.data.Rows[0]!=target,"deleted path excluded from search");
                File.AppendAllText(updated.Rows[0].FullPath,"changed");
                bool refused=(await w.DeleteFiles([new(updated.Rows[0])],false)).Failed==1;
                Check(refused && File.Exists(updated.Rows[0].FullPath),"changed file protected against stale deletion");
                var batch=Directory.CreateDirectory(Path.Join(root,"DiscScope batch "+Guid.NewGuid().ToString("N"))).FullName;
                for(int i=0;i<4;i++) File.WriteAllBytes(Path.Join(batch,$"sample {i}.bin"),new byte[100+i]);
                w.StartScan(batch);
                await Wait(()=>w.data?.Request.Complete==true && w.data.Rows.Length==4);
                w.MainList.Pick(1,ModifierKeys.None);
                w.MainList.Pick(3,ModifierKeys.Shift);
                var paths=w.Picks.Keys.ToArray();
                Check(paths.Length==3 && paths.All(row=>row.Parent!.FullPath==batch),"permanent deletion limited to test selection");
                var changed=paths[1].ToString();
                File.AppendAllText(changed,"edited");
                var deleted=await w.DeleteFiles(paths,true);
                await Wait(()=>w.data?.Rows.Length==2);
                Check(deleted.Deleted.Count==2 && deleted.Failed==1 && File.Exists(changed) &&
                    Directory.GetFiles(batch).Length==2 && w.Picks.Count==0 && w.data!.Types.Single().Files==2 &&
                    w.data.Rows.All(row=>File.Exists(row.FullPath)),"permanent batch skips changed and unselected paths, updates totals");
                var recycleDir=Directory.CreateDirectory(Path.Join(root,"Recycle batch "+Guid.NewGuid().ToString("N"))).FullName;
                for(int i=0;i<4;i++) File.WriteAllBytes(Path.Join(recycleDir,$"DiscScope test {i}.tmp"),new byte[200+i]);
                w.StartScan(recycleDir);
                await Wait(()=>w.data?.Request.Complete==true && w.data.Rows.Length==4);
                w.FilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(()=>w.data?.Request.Flat==true);
                w.MainList.PickAll();
                var targets=w.Picks.Keys.ToArray();
                Check(targets.Length==4 && targets.All(k=>k.Parent!.FullPath==recycleDir),"recycle selection limited to fixture");
                string stale=targets[1].ToString();
                File.AppendAllText(stale,"edited");
                var recycled=await w.DeleteFiles(targets,false);
                await Wait(()=>w.data?.Rows.Length==1 && w.MainList.PaintedView==w.data);
                Check(recycled.Deleted.Count==3 && recycled.Failed==1 && Directory.GetFiles(recycleDir).Single()==stale &&
                    w.data!.Rows[0].FullPath==stale && w.data.Types.Single().Files==1 && w.Picks.Count==0,
                    "batch recycle preserves changed file and refreshes File View");
                Log("Windows folder handler "+FileActions.FolderHandler());
            }
            else if (args.Length>=3)
            {
                w.Width=1536; w.Height=960;
                ((Button)w.ThemeIcon.Parent).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var untilReady=Stopwatch.StartNew();
                w.EnableMft=args.ElementAtOrDefault(3)=="--mft";
                w.StartScan(args[2],w.EnableMft);
                times.Clear(); sw.Restart();
                await Wait(()=>w.data?.Request.Complete==true);
                var full=w.active!;
                if(w.EnableMft)
                {
                    Log($"MFT: {full.UsedMft} {full.MftFallback} {full.MftTimes}");
                    Log($"Hard links {full.Clock.ElapsedMilliseconds-full.WalkMs} ms. End-to-end timer includes approval.");
                    Check(full.UsedMft,"forced MFT scan");
                }
                Log($"Index read {full.LoadedMs} ms. Walk finished {full.WalkMs} ms. Reused {full.Reused:N0} directories.");
                await w.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Loaded);
                Log($"Scan start through final view render {untilReady.Elapsed.TotalSeconds:F2}s");
                var gameLibrary=full.Root.Children!.FirstOrDefault(x=>x.Name==games.Name && x.IsFolder);
                var gameTitle=gameLibrary?.Children?.FirstOrDefault(x=>x.Name==title.Name && x.IsFolder);
                if (gameTitle!=null)
                    Log($"Nested heading on drive map {w.Map.Heading(gameTitle)}");
                Entry? candidate=full.Root;
                foreach(var part in new[]{programs,steam,apps,common,finals,discovery,content,paks})
                {
                    candidate=candidate?.Children?.FirstOrDefault(x=>x.Name==part.Name);
                    if(candidate==null) break;
                    if(part==finals || part==paks) Log($"Drive heading {part.Name} {w.Map.Heading(candidate)}");
                }
                Log($"Drive map {w.Map.CellCount:N0} selectable tiles");
                Log($"Server GC {System.Runtime.GCSettings.IsServerGC} Gen2 collections {GC.CollectionCount(2)} total GC pause {GC.GetTotalPauseDuration().TotalMilliseconds:F0}ms");
                Log($"Scan {full.Root.Files:N0} files, {full.Root.Folders:N0} folders, {full.Skipped} skipped, {full.Estimated} estimated, {full.Duplicates} duplicates in {full.Clock.Elapsed.TotalSeconds:F2}s");
                Check(full.Error==null && full.Root.Files>0,"real scan");
                var clock=Stopwatch.StartNew();
                w.FilesButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Wait(()=>w.data?.Request.Flat==true);
                Log($"Flat sort {clock.ElapsedMilliseconds}ms");
                for(int i=0;i<24;i++)
                {
                    w.MainList.Reveal(i*w.data!.Rows.Length/24);
                    await Task.Delay(17);
                }
                clock.Restart();
                w.Search.Text="readme";
                await Wait(()=>w.data?.Request.Search=="readme");
                Log($"Search incl. debounce {clock.ElapsedMilliseconds}ms. Peak memory {Process.GetCurrentProcess().PeakWorkingSet64/1048576} MiB");
                await full.Saving;
                Log(full.CacheNote??"No rewrite");
                w.StartScan(root);
                w.active!.Stop.Cancel();
                await Wait(()=>w.active.Done);
                Check(w.active.Stop.IsCancellationRequested,"stop");
            }
            timer.Stop();
            times.Sort();
            if(times.Count>0) Log($"Dispatcher 16ms timer intervals count={times.Count} median={times[times.Count/2]:F1}ms p95={times[(int)(times.Count*.95)]:F1}ms max={times[^1]:F1}ms");
            w.Close();
            Log("PASS");
            code=0;
        }
        catch(Exception ex) { Log(ex.ToString()); }
        finally { temp.Delete(true); Application.Current.Shutdown(code); }
    }

    static async Task VerifyIndex(string root)
    {
        string cache=Path.Join(root,"test.dsi");
        var tree=Directory.CreateDirectory(Path.Join(root,"journal-check")).FullName;
        string Sub(string name)=>Directory.CreateDirectory(Path.Join(tree,name)).FullName;
        var a=Sub("a");
        var b=Sub("b");
        var stable=Sub("stable");
        var moved=Sub("old");
        var target=Path.Join(a,"test");
        File.WriteAllBytes(target,new byte[16000]);
        Check(CreateHardLinkW(Path.Join(b,"link"),target,0),"journal linked fixture");
        File.WriteAllText(Path.Join(stable,"unchanged"),"data");
        File.WriteAllText(Path.Join(moved,"move me"),"data");
        File.WriteAllText(Path.Join(a,"remove"),"data");
        async Task<Scan> Run(bool full=false)
        {
            var scan=new Scan(tree,full,cache);
            await Task.Run(()=>scan.Run(3));
            await scan.Saving;
            if(scan.Error!=null) throw new IOException(scan.Error);
            return scan;
        }
        var initial=await Run();
        if(!File.Exists(cache)) { Log("Journal unavailable or index failed: "+initial.CacheNote); return; }
        var reuse=await Run();
        Check(reuse.Reused==4 && reuse.Root.Allocated==initial.Root.Allocated && reuse.Duplicates==1,
            "unchanged folders and hard links restored");
        File.WriteAllBytes(target,new byte[120000]);
        File.Delete(Path.Join(a,"remove"));
        Directory.Move(moved,Path.Join(tree,"renamed"));
        File.WriteAllText(Path.Join(Sub("new"),"added"),"new data");
        var incremental=await Run();
        var direct=await Run(true);
        static string[] Listing(Scan scan)=>scan.Root.WalkFiles(default)
            .Select(f=>$"{f.FullPath}|{f.Size}|{f.Modified}").Order().ToArray();
        if(!Listing(incremental).SequenceEqual(Listing(direct)) || incremental.Reused<1 ||
            incremental.Root.Allocated!=direct.Root.Allocated || incremental.Root.Folders!=direct.Root.Folders)
        {
            foreach(var check in new[]{incremental,direct})
                Log($"Reused {check.Reused}, allocated {check.Root.Allocated}, folders {check.Root.Folders}: "+
                    string.Join(", ",Listing(check).Select(f=>f[tree.Length..])));
        }
        Check(incremental.Reused>=1 && direct.Reused==0 && Listing(incremental).SequenceEqual(Listing(direct))
            && incremental.Root.Allocated==direct.Root.Allocated && incremental.Root.Folders==direct.Root.Folders,
            "incremental result matches full after create, rename, resize, delete and hard link edit");
        File.WriteAllBytes(cache,[1,2,3]);
        var fallback=await Run();
        Check(fallback.Reused==0 && Listing(fallback).SequenceEqual(Listing(direct)),"corrupt index fallback");
        using(var stream=File.OpenWrite(cache)) { stream.Position=4; stream.Write(new byte[8]); }
        Check((await Run()).Reused==0,"journal ID mismatch fallback");
    }
}
