using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static DiscScope.Theme;

namespace DiscScope;

public partial class MainWindow : Window
{
    readonly DispatcherTimer pulse = new() { Interval=TimeSpan.FromMilliseconds(180) };
    int detail;
    record struct Location(Entry Folder,int Detail,Rect Area,bool Files,bool FileMap,string Search,string? Filter);
    Location Current=>new(scope!,detail,Map.Area,files,fileMap,Search.Text,filter);
    readonly Stack<Location> back = new(), forward = new();
    readonly HashSet<Entry> expanded = [];
    internal Scan? active;
    internal ViewData? data;
    Entry? scope, selected, reveal;
    internal readonly FileSelection Picks=new();
    Order sort=new(Column.Size), typeSort=new(Column.Size);
    bool files, fileMap, working, exporting, closing, deleting;
    string? filter;
    CancellationTokenSource? query,deleteStop;
    long refreshed;

    public MainWindow()
    {
        InitializeComponent();
        ThemeIcon.Text=Dark?"\uE706":"\uE708";
        Width=Math.Min(Width,SystemParameters.WorkArea.Width);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height);
        TypeList.IsTypes=true;
        MainList.Picks=Map.Picks=Picks;
        MainList.Picked=DisplaySelection;
        MainList.Expand=e=>{ if (!expanded.Add(e)) expanded.Remove(e); Refresh(); };
        MainList.Open=Map.Open=OpenItem;
        MainList.Menu=Map.Menu=ShowMenu;
        MainList.SortClick=key=>{sort=sort.Toggle(key); Refresh(true);};
        TypeList.SortClick=key=>{typeSort=typeSort.Toggle(key); Refresh();};
        TypeList.FilterClick=name=>{filter=filter==name?null:name; Refresh(true);};
        Map.ZoomRequested=Zoom;
        Map.Select=SelectTile;
        Map.Inspect=item=>MapInfo.Text=Describe(item ?? selected);
        pulse.Tick+=(_,_)=>{
            UpdateStatus();
            if (!working && active?.MftStatus==null && Environment.TickCount64-refreshed>950) Refresh();
        };
    }
    bool Flat => files || Filtering;
    bool Filtering => filter!=null || !string.IsNullOrWhiteSpace(Search.Text);
    string Describe(Entry? e) => e is {IsGroup:true} ?
        $"{e.Parent!.FullPath}   ·   Smaller items   ·   {Format.Size(e.Size)}   ·   Double-click to zoom" : e!=null ? $"{e.FullPath}   ·   {Format.Size(e.Size)}" :
        data==null ? "" : (data.Mapped < data.Visible ? $"{Format.Size(data.Mapped)} of " : "") +
        $"{Format.Size(data.Visible)}   ·   {(data.Request.FileMap ? "Largest files by type" : "Double-click a folder to explore")}   ·   Drag to zoom";
    static string DriveName(DriveInfo d)
    {
        string name = d.VolumeLabel;
        if (name.Length==0) name="Local Disk";
        return $"[{d.Name.TrimEnd('\\')}]  {name}";
    }
    internal bool EnableMft;
    internal void StartScan(string path,bool forceFull=false,bool standardOnly=false)
    {
        if(deleting) return;
        // An immediate rescan can use the index being saved by the last scan.
        var pending=active?.Saving??Task.CompletedTask;
        if(active is {Done:false}) active.Stop.Cancel();
        path=Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        active=new Scan(path,forceFull,allowMft:EnableMft && !standardOnly){FirstView=new(TaskCreationOptions.RunContinuationsAsynchronously)};
        scope=active.Root;
        detail=0;
        data=null;
        files=fileMap=false;
        sort=new(Column.Size);
        back.Clear(); forward.Clear(); Map.SetArea(TreeMap.Full);
        ResetView();
        MainList.Update(null,true); TypeList.Update(null,true);
        Map.Data=null; Map.Refresh();
        Summary.Text=MapInfo.Text=MapRoot.Text="";
        SourceText.Text=Path.GetFileName(path) is {Length:>0} leaf ? leaf : path;
        SourceButton.ToolTip=path;
        TotalBytes.Text=UsedBytes.Text=FreeBytes.Text=UsedPercent.Text=FreePercent.Text="—";
        try
        {
            var drive=new DriveInfo(path);
            if (path==drive.Name) SourceText.Text=DriveName(drive);
            var size=drive.TotalSize;
            var free=drive.AvailableFreeSpace;
            if (size>0)
            {
                TotalBytes.Text=Format.Size(size);
                UsedBytes.Text=Format.Size(size-free);
                FreeBytes.Text=Format.Size(free);
                UsedPercent.Text=$"({Format.Percent((double)(size-free)/size)})";
                FreePercent.Text=$"({Format.Percent((double)free/size)})";
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { }
        MainList.RootLabel=SourceText.Text;
        UpdateCrumbs();
        SetButton(true);
        pulse.Start();
        refreshed=Environment.TickCount64-800;
        UpdateStatus();
        StyleView();
        _=RunScan(active,pending);
    }

    async Task RunScan(Scan scan,Task pending)
    {
        if(!pending.IsCompleted)
        {
            Status.Text="Finishing previous index…";
            try { await pending.WaitAsync(scan.Stop.Token); }
            catch(OperationCanceledException) { }
        }
        await Task.Run(()=>scan.Run());
        if (scan!=active || closing) return;
        pulse.Stop();
        SetButton(false);
        UpdateStatus();
        Refresh();
        if(!scan.Saving.IsCompleted)
        {
            await scan.Saving;
            if(active==scan && !closing) UpdateStatus();
        }
    }
    void SetButton(bool running)
    {
        Progress.IsIndeterminate=running;
        Progress.Value=running?0:1;
        ScanText.Text=running?"Stop":"Scan";
        ScanButton.ToolTip=running?"Stop and keep partial results":"Scan again (F5) or bypass the index (Ctrl+F5)";
    }
    void UpdateStatus()
    {
        if (active is not {} s) return;
        bool stopped=s.Stop.IsCancellationRequested;
        string status=s.Error!=null?"Scan error":s.Done?stopped?"Stopped":"Scanned":stopped?"Stopping":"Scanning";
        string mode=s.UsedMft?"MFT":s.Reused>0?"Incremental":s.MftFallback!=null?"Standard":"Full";
        Status.Text=s.Done && !stopped && s.Error==null
            ? $"{mode} scan in {s.Clock.Elapsed.TotalSeconds:0.00}s"+(s.Saving.IsCompleted?"":"   ·   Saving index…")
            : !stopped && s.MftStatus is {} progress ? progress
            : $"{(s.Loading && !stopped?"Checking index":status)}   {s.Clock.Elapsed.TotalSeconds:0.0}s";
        Status.ToolTip=$"{s.Reused:N0} unchanged directories reused\n{s.CacheNote ?? "Ctrl+F5 starts a full scan"}";
        if(s.MftFallback!=null) Status.ToolTip=$"MFT unavailable. {s.MftFallback}\n{Status.ToolTip}";
        if(s.UsedMft) Status.ToolTip=$"MFT scan excludes Windows approval time.\n{Status.ToolTip}";
        Title="DiscScope — "+Status.Text;
        Progress.Foreground=s.Error!=null||stopped?Brushes.DarkOrange:Get("Bar");
        var counts=$"{s.Root.Files:N0} files   ·   {s.Root.Folders:N0} folders";
        if (s.Skipped>0) counts+=$"   ·   {s.Skipped:N0} unreadable";
        if (s.Estimated>0) counts+="   ·   Estimated allocation";
        Details.Text=s.Error??(s.Done?counts:$"{s.Root.Files:N0} files   ·   {s.Current}");
        Details.ToolTip=$"{s.Root.Name}\n{counts}\n{s.Links:N0} reparse points skipped   ·   {s.Duplicates:N0} duplicate allocations excluded";
    }

    void StyleView()
    {
        void Tab(Button b,Border line,bool on)
        {
            b.Foreground=Get(on?"Ink":"Muted");
            line.Background=on?Get("Soft"):Brushes.Transparent;
            line.BorderBrush=on?Get("Line"):Brushes.Transparent;
        }
        Tab(TreeButton,TreeLine,!Flat);
        Tab(FilesButton,FilesLine,Flat);
        void Segment(Button b,bool on)
        {
            b.Background=on?Get("Select"):Brushes.Transparent;
            b.Foreground=Get(on?"Blue":"Muted");
        }
        Segment(FilesMap,fileMap||Filtering);
        Segment(FoldersMap,!fileMap&&!Filtering);
        ResetFilter.Visibility=filter!=null?Visibility.Visible:Visibility.Collapsed;
        ResetFilter.Content=filter+"   ×";
        ResetFilter.MaxWidth=130;
        ExportButton.IsEnabled=!exporting && !deleting && data!=null && active?.Done==true && !working;
    }

    async void Refresh(bool reset=false, int delay=0)
    {
        if (active==null || scope==null || closing) return;
        query?.Cancel();
        var run=query=new CancellationTokenSource();
        var token=run.Token;
        working=true;
        StyleView();
        if (reset) { SelectItem(null); reveal=null; }
        if (Flat && sort.Key is Column.Items or Column.Files or Column.Folders) sort=new(Column.Size);
        var q=new Request(scope,Flat,Search.Text.Trim(),filter,sort,typeSort,new(expanded),fileMap||Filtering,active.Done,detail);
        var previous=data;
        if(Map.Area!=TreeMap.Full && previous?.Request is {} old && old.Scope==scope &&
            (old.Search!=q.Search || old.Filter!=q.Filter || old.FileMap!=q.FileMap))
        {
            Map.SetArea(TreeMap.Full);
            UpdateCrumbs();
        }
        try
        {
            if (delay>0) await Task.Delay(delay,token);
            var result=await Task.Run(()=>ViewData.Build(q,token,previous),token);
            if (token.IsCancellationRequested) return;
            if(Picks.HasSnapshot && previous?.Request.Complete==false) SelectItem(null);
            data=result;
            MainList.Update(result,reset);
            TypeList.Filter=filter;
            TypeList.Update(result,previous?.Request.Scope!=scope || previous?.Request.TypeOrder!=typeSort);
            Map.Data=result;
            if (result.Tiles!=previous?.Tiles) Map.Refresh();
            MapRoot.Text=$"{(scope==active.Root?SourceText.Text:scope.FullPath)}   ({Format.Size(result.Visible)})";
            Summary.Text=$"{result.Files:N0} files   ·   {Format.Size(result.Visible)}";
            Summary.ToolTip=$"{scope.FullPath}\n{result.Types.Length:N0} extensions   ·   {scope.Folders:N0} folders   ·   {Format.Size(scope.Allocated)} allocated";
            MapInfo.Text=Describe(selected);
            if (reveal!=null) { Locate(result,reveal); reveal=null; }
            if(q.Complete && active.FirstView is {Task.IsCompleted:false} ready)
                _=Dispatcher.InvokeAsync(()=>ready.TrySetResult(),DispatcherPriority.ContextIdle);
        }
        catch(OperationCanceledException) { }
        catch(Exception ex) { Details.Text="Could not update view. "+ex.Message; }
        finally
        {
            if (query==run)
            {
                working=false;
                refreshed=Environment.TickCount64;
                query=null;
                StyleView();
            }
            run.Dispose();
        }
    }

    void SelectItem(Entry? item)
    {
        Picks.Set(item);
        DisplaySelection(item);
    }
    void DisplaySelection(Entry? item)
    {
        selected=MainList.Selection=Map.Selected=item;
        MapInfo.Text=Describe(item);
        UpdateSelection();
        MainList.Redraw(); Map.SelectionChanged();
        if (active?.Done==true)
        {
            UpdateStatus();
            if(Picks.Count>1) { Details.Text=Picks.Summary; Details.ToolTip=Picks.Summary; }
            else if (item!=null) { Details.Text=item.FullPath; Details.ToolTip=item.FullPath; }
        }
    }
    async void Locate(ViewData view,Entry item)
    {
        int index=await Task.Run(()=>view.Rows.IndexOf(item));
        if (data==view && selected==item && index>=0) MainList.Reveal(index);
    }
    void SelectTile(Entry entry)
    {
        if (data==null) return;
        if(Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && FileActions.IsFile(entry))
        {
            Picks.Toggle(entry);
            DisplaySelection(Picks.Contains(entry)?entry:Picks.First);
            if(!Picks.Contains(entry)) return;
        }
        else SelectItem(entry);
        bool change = false;
        if (entry.IsFolder && Flat) { files=false; change=true; }
        if (!Flat && !entry.IsFolder && fileMap)
        {
            files=true;
            change=true;
        }
        if (!Flat && entry!=scope)
            for (var parent=entry.Parent; parent!=null && parent!=scope; parent=parent.Parent)
                change |= expanded.Add(parent);
        if (change) { reveal=entry; Refresh(); }
        else Locate(data,entry);
    }
    void OpenItem(Entry item)
    {
        if(item.IsGroup)
        {
            var folder=item.Parent!;
            Navigate(folder,folder==scope?Math.Min(detail+1,14):0);
        }
        else if (item.IsFolder) Navigate(item);
        else InOneCommander(item);
    }
    void InExplorer(Entry e)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe") { Arguments="/select,\""+e.FullPath+"\"", UseShellExecute=true }); }
        catch(Exception ex) { Notify(ex.Message); }
    }
    void InOneCommander(Entry item)
    {
        try { Process.Start(FileActions.OneCommander(item))?.Dispose(); }
        catch(Exception ex) { Notify(ex.Message); }
    }
    bool CanDelete(Entry item)
    {
        if(!FileActions.IsFile(item) || deleting || exporting || active is not {Done:true,Error:null} || active.Stop.IsCancellationRequested) return false;
        var root=item.Parent!;
        while(root.Parent!=null) root=root.Parent;
        return root==active.Root;
    }
    async void ConfirmDelete(Entry item,bool permanent=false)
    {
        if(!CanDelete(item)) return;
        RowKey[] paths=Picks.Contains(item)?Picks.Keys.ToArray():[new(item)];
        if(new DeleteDialog(this,paths,permanent).ShowDialog()!=true) return;
        try
        {
            var result=await DeleteFiles(paths,permanent);
            if(!closing && result.Failed>0)
                Notify($"{result.Deleted.Count:N0} deleted, {result.Failed:N0} failed.\n\n{result.FirstFailure}");
        }
        catch(OperationCanceledException) { if(!closing) Details.Text="Delete canceled"; }
        catch(Exception ex) { if(!closing) Notify($"Could not complete deletion.\n\n{ex.Message}"); }
    }

    internal async Task<FileActions.DeleteResult> DeleteFiles(RowKey[] paths,bool permanent)
    {
        if(paths.Length==0 || !CanDelete(paths[0].Resolve())) throw new OperationCanceledException();
        var scan=active!;
        using var stop=deleteStop=new CancellationTokenSource();
        deleting=true;
        ScanButton.IsEnabled=false;
        StyleView();
        try
        {
            string action=permanent?"Deleting permanently":"Moving to Recycle Bin";
            void Report(int done)
            {
                if(deleteStop==stop) Details.Text=$"{action}   {done:N0} / {paths.Length:N0}   ·   Esc to stop";
            }
            Report(0);
            var hwnd=new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var result=await FileActions.DeleteAsync(paths,permanent,hwnd,stop.Token,new Progress<int>(Report));
            if(result.Deleted.Count>0)
            {
                var other=await Task.Run(()=>scan.OtherLinks(result));
                await scan.Saving;
                if(closing || scan!=active) return result;
                query?.Cancel();
                // Old compact row keys lose their parents on retirement. Detach
                // the old view before any redraw can resolve one of those keys.
                MainList.Update(null,false);
                TypeList.Update(null,false);
                Map.Data=null;
                Map.Refresh();
                data=null;
                reveal=null;
                SelectItem(null);
                scan.ForgetFiles(result,other);
                UpdateStatus();
                Refresh();
            }
            string status=permanent?"Permanently deleted":"Moved to Recycle Bin";
            Details.Text=$"{status}   {result.Deleted.Count:N0} / {paths.Length:N0}";
            return result;
        }
        finally
        {
            deleteStop=null;
            deleting=false;
            ScanButton.IsEnabled=true;
            StyleView();
        }
    }

    void Copy(Entry e)
    {
        try
        {
            bool multi=Picks.Count>1 && Picks.Contains(e);
            Clipboard.SetText(multi?string.Join(Environment.NewLine,Picks.Keys):e.FullPath);
            Details.Text=multi?$"Copied {Picks.Count:N0} paths":"Copied  "+e.FullPath;
        }
        catch(Exception ex) { Notify(ex.Message); }
    }
    void Notify(string text) => MessageBox.Show(this,text,"DiscScope",MessageBoxButton.OK,MessageBoxImage.Information);
    static void Option(ContextMenu menu,string title,Action action,string key="")
    {
        var opt=new MenuItem{Header=title,InputGestureText=key};
        opt.Click+=(_,_)=>action();
        menu.Items.Add(opt);
    }
    void ShowMenu(Entry e)
    {
        if(!Picks.Contains(e)) SelectItem(e);
        var menu=new ContextMenu();
        if (e.IsFolder) Option(menu,"Explore folder",()=>Navigate(e),"Enter");
        else if (e.Parent!=null) Option(menu,"Go to parent folder",()=>Navigate(e.Parent));
        Option(menu,e.IsFolder?"Open in OneCommander":"Select in OneCommander",()=>InOneCommander(e));
        Option(menu,"Show in File Explorer",()=>InExplorer(e));
        Option(menu,Picks.Count>1?"Copy selected paths":"Copy full path",()=>Copy(e),"Ctrl+C");
        if(FileActions.IsFile(e))
        {
            string count=Picks.Count>1?$" {Picks.Count:N0} files":"";
            Option(menu,$"Move{count} to Recycle Bin…",()=>ConfirmDelete(e),"Del");
            ((MenuItem)menu.Items[menu.Items.Count-1]).IsEnabled=CanDelete(e);
            Option(menu,$"Delete{count} permanently…",()=>ConfirmDelete(e,true),"Shift+Del");
            ((MenuItem)menu.Items[menu.Items.Count-1]).IsEnabled=CanDelete(e);
        }
        menu.Items.Add(new Separator());
        Option(menu,"Details",()=>Notify($"{e.FullPath}\n\nSize   {e.Size:N0} bytes\nAllocated   {e.Allocated:N0} bytes\nModified   {Format.Date(e.Modified)}"+
            (e.IsFolder?$"\n{e.Files:N0} files   ·   {e.Folders:N0} folders":"")));
        menu.IsOpen=true;
    }
    void ResetView()
    {
        query?.Cancel();
        expanded.Clear();
        filter=null;
        Search.Clear();
        reveal=null;
        SelectItem(null);
    }
    void Navigate(Entry next,int zoom=0)
    {
        if (scope!=null && (next!=scope || detail!=zoom || Map.Area!=TreeMap.Full)) Remember();
        Map.SetArea(TreeMap.Full);
        detail=zoom;
        scope=next;
        files=false;
        ResetView();
        UpdateCrumbs();
        Refresh(true);
    }
    void UpdateSelection()
    {
        SelectedPath.Text=Picks.Count>1?Picks.Summary:selected?.FullPath ?? (scope==active?.Root ? SourceText.Text : scope?.FullPath);
        SelectedPath.ToolTip=SelectedPath.Text;
    }
    void UpdateCrumbs()
    {
        UpdateSelection();
        BackButton.IsEnabled=back.Count>0;
        ForwardButton.IsEnabled=forward.Count>0;
        UpButton.IsEnabled=scope?.Parent!=null;
        FitButton.Visibility=Map.Area==TreeMap.Full?Visibility.Collapsed:Visibility.Visible;
        FitButton.Content=$"{Map.Scale:0.#}×  Fit";
        Crumbs.Children.Clear();
        var path=new Stack<Entry>();
        for(var e=scope;e!=null;e=e.Parent) path.Push(e);
        foreach(var dir in path)
        {
            if (Crumbs.Children.Count>0) Crumbs.Children.Add(new TextBlock { Text="›", FontSize=17, Foreground=Get("Muted") });
            var b=new Button{Content=dir.Parent==null?"["+dir.Name+"]":dir.Name,Padding=new Thickness(4,0,4,0),ToolTip=dir.FullPath};
            b.Click+=(_,_)=>Navigate(dir);
            Crumbs.Children.Add(b);
        }
        Trail.ScrollToRightEnd();
    }
    void Remember() { back.Push(Current); forward.Clear(); }
    void Zoom(Rect area)
    {
        if(scope==null || area==Map.Area) return;
        Remember();
        Map.SetArea(area);
        UpdateCrumbs();
    }
    void Fit(object sender,RoutedEventArgs e)=>Zoom(TreeMap.Full);
    void Restore(Stack<Location> from,Stack<Location> to)
    {
        if(scope==null || !from.TryPop(out var location)) return;
        var current=Current;
        to.Push(current);
        if((current with {Area=location.Area})!=location)
        {
            scope=location.Folder;
            detail=location.Detail;
            files=location.Files;
            fileMap=location.FileMap;
            expanded.Clear();
            filter=location.Filter;
            Search.Text=location.Search;
            Refresh(true);
        }
        Map.SetArea(location.Area);
        UpdateCrumbs();
    }
    void GoBack(object? sender,RoutedEventArgs e)=>Restore(back,forward);
    void GoForward(object? sender,RoutedEventArgs e)=>Restore(forward,back);
    void GoUp(object? sender,RoutedEventArgs e) { if(scope?.Parent!=null) Navigate(scope.Parent); }
    void TreeMode(object? sender,RoutedEventArgs e)
    {
        files=fileMap=false; filter=null; Search.Clear(); Refresh(true);
    }
    void FilesMode(object? sender,RoutedEventArgs e)
    {
        files=fileMap=true;
        if (sort.Key is Column.Items or Column.Files or Column.Folders) sort=new(Column.Size);
        Refresh(true);
    }
    void RemoveFilter(object sender,RoutedEventArgs e) { filter=null; Refresh(true); }
    void MapFolders(object sender,RoutedEventArgs e)
    {
        fileMap=false;
        if (Filtering || files) TreeMode(sender,e);
        else Refresh();
    }
    void MapFiles(object sender,RoutedEventArgs e) { fileMap=true; Refresh(); }
    void SearchChanged(object sender,TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        Hint.Visibility=Search.Text.Length>0?Visibility.Collapsed:Visibility.Visible;
        ClearButton.Visibility=Search.Text.Length>0?Visibility.Visible:Visibility.Collapsed;
        Refresh(true,160);
    }
    void ClearSearch(object sender,RoutedEventArgs e) { Search.Clear(); Search.Focus(); }
    void ScanClick(object? sender,RoutedEventArgs e)
    {
        if (active==null) return;
        if (!active.Done) active.Stop.Cancel();
        else StartScan(active.Root.Name);
    }
    void ChooseDrive(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=SourceButton,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom};
        foreach (var drive in DriveInfo.GetDrives())
        {
            string name=drive.Name;
            try { if (drive.DriveType==DriveType.Fixed && drive.IsReady) name=DriveName(drive); } catch(IOException) { }
            Option(menu,name,()=>StartScan(drive.Name));
        }
        menu.Items.Add(new Separator());
        Option(menu,"Choose folder…",()=>Browse(sender,e),"Ctrl+O");
        menu.IsOpen=true;
    }
    ContextMenu DropDown(object sender) => new ContextMenu
    {
        PlacementTarget=(Button)sender,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom
    };
    void FileMenu(object sender,RoutedEventArgs e)
    {
        var menu=DropDown(sender);
        Option(menu,"Select drive…",()=>ChooseDrive(sender,e));
        Option(menu,"Scan folder…",()=>Browse(sender,e),"Ctrl+O");
        Option(menu,active?.Done==true?"Scan again":"Stop scan",()=>ScanClick(sender,e),"F5");
        Option(menu,"Export CSV…",()=>Export(sender,e),"Ctrl+E");
        ((MenuItem)menu.Items[3]).IsEnabled=ExportButton.IsEnabled;
        bool ntfs=active!=null && EnableMft && MftScan.Supported(active.Root.Name);
        Option(menu,ntfs?"Full scan (MFT, administrator)":"Full scan (bypass index)",()=>StartScan(active!.Root.Name,true),"Ctrl+F5");
        ((MenuItem)menu.Items[4]).IsEnabled=active?.Done==true;
        if(ntfs)
        {
            Option(menu,"Full scan without elevation",()=>StartScan(active!.Root.Name,true,true));
            ((MenuItem)menu.Items[5]).IsEnabled=active?.Done==true;
        }
        menu.Items.Add(new Separator());
        Option(menu,"Exit",Close,"Alt+F4");
        menu.IsOpen=true;
    }
    void OptionsMenu(object sender,RoutedEventArgs e)
    {
        var menu=DropDown(sender);
        Option(menu,Dark?"Switch to light mode":"Switch to dark mode",()=>ToggleTheme(sender,e));
        Option(menu,"File manager defaults…",()=>Notify($"DiscScope file double-click\nOneCommander  ·  Selects the file in its folder\n\nWindows folder handler\n{FileActions.FolderHandler()}"));
        Option(menu,"Folder treemap",()=>MapFolders(sender,e));
        Option(menu,"File treemap",()=>MapFiles(sender,e));
        Option(menu,"Search files",()=>{Search.Focus();Search.SelectAll();},"Ctrl+F");
        menu.IsOpen=true;
    }
    void HelpMenu(object sender,RoutedEventArgs e)
    {
        var menu=DropDown(sender);
        Option(menu,"Navigation and controls",()=>Notify("Double-click a folder to explore it, or click + to expand it.\nClick an extension to filter. Press Esc to clear filters.\nDouble-click a file to select it in OneCommander. Right-click for File Explorer.\nCtrl-click files to toggle selection. Shift-click a range in the list. Ctrl+A selects listed files.\nDelete moves files to the Recycle Bin. Shift+Delete permanently deletes them after confirmation.\nDrag a box on the treemap to zoom. Press Esc to fit the map.\n\nMouse side buttons or Alt+Left and Alt+Right navigate history. Alt+Up opens the parent folder."));
        Option(menu,"About DiscScope",()=>About(sender,e));
        menu.IsOpen=true;
    }
    void About(object sender,RoutedEventArgs e) => Notify($"DiscScope {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}  ·  Windows x64\n\nDisk scans are read-only. Delete uses the Recycle Bin. Shift+Delete is permanent. Size counts logical bytes. Allocated counts hard-linked storage once.");
    void Browse(object? sender,RoutedEventArgs e)
    {
        var picker=new OpenFolderDialog{Title="Choose a folder to scan"};
        if (picker.ShowDialog(this)==true) StartScan(picker.FolderName);
    }
    async void Export(object? sender,RoutedEventArgs e)
    {
        var snapshot=data;
        if (!ExportButton.IsEnabled || snapshot==null) return;
        var dialog=new SaveFileDialog{Filter="CSV file|*.csv",FileName="DiscScope.csv"};
        if(dialog.ShowDialog(this)!=true) return;
        exporting=true; StyleView();
        var path=dialog.FileName;
        try { await Task.Run(()=>snapshot.Export(path)); Details.Text=$"Exported {snapshot.Rows.Length:N0} rows to {path}"; }
        catch(Exception ex) { Notify(ex.Message); }
        finally { exporting=false; StyleView(); }
    }
    void ToggleTheme(object sender,RoutedEventArgs e)
    {
        Theme.Set(!Dark);
        ThemeIcon.Text=Dark?"\uE706":"\uE708";
        StyleView(); UpdateCrumbs(); MainList.Redraw(); TypeList.Redraw(); Map.Refresh();
    }
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        if(e.ChangedButton is MouseButton.XButton1 or MouseButton.XButton2)
        {
            e.Handled=true;
            if(e.ChangedButton==MouseButton.XButton1) GoBack(this,e);
            else GoForward(this,e);
            return;
        }
        base.OnPreviewMouseDown(e);
    }
    void Shortcut(object sender,KeyEventArgs e)
    {
        var key=e.Key==Key.System?e.SystemKey:e.Key;
        var mod=Keyboard.Modifiers;
        if (mod==ModifierKeys.Control && key==Key.F) { Search.Focus(); Search.SelectAll(); }
        else if (mod==ModifierKeys.Control && key==Key.A && MainList.IsKeyboardFocusWithin) MainList.PickAll();
        else if (mod==ModifierKeys.Control && key==Key.O) Browse(sender,e);
        else if (mod==ModifierKeys.Control && key==Key.E) Export(sender,e);
        else if (mod==ModifierKeys.Control && key==Key.C && !Search.IsKeyboardFocusWithin && selected!=null) Copy(selected);
        else if ((mod is ModifierKeys.None or ModifierKeys.Shift) && key==Key.Delete && !e.IsRepeat && !Search.IsKeyboardFocusWithin &&
            !TypeList.IsKeyboardFocusWithin && selected is {} file && CanDelete(file)) ConfirmDelete(file,mod==ModifierKeys.Shift);
        else if (key==Key.BrowserBack) GoBack(sender,e);
        else if (key==Key.BrowserForward) GoForward(sender,e);
        else if (key==Key.Escape && Map.CancelDrag()) { }
        else if (key==Key.Escape && deleting) deleteStop?.Cancel();
        else if (key==Key.Escape && !Search.IsKeyboardFocusWithin && Map.Area!=TreeMap.Full) Zoom(TreeMap.Full);
        else if (key==Key.Escape) { Search.Clear(); filter=null; MainList.Focus(); Refresh(true); }
        else if (key==Key.F5 && active?.Done==true) StartScan(active.Root.Name,mod==ModifierKeys.Control);
        else if (mod==ModifierKeys.Alt && key==Key.Left) GoBack(sender,e);
        else if (mod==ModifierKeys.Alt && key==Key.Right) GoForward(sender,e);
        else if (mod==ModifierKeys.Alt && key==Key.Up || key==Key.Back && !Search.IsKeyboardFocusWithin) GoUp(sender,e);
        else return;
        e.Handled=true;
    }
    void OnClosed(object? sender,EventArgs e) { closing=true; deleteStop?.Cancel(); pulse.Stop(); active?.Stop.Cancel(); query?.Cancel(); }
    void OnState(object? sender,EventArgs e)
    {
        bool max=WindowState==WindowState.Maximized;
        Shell.Margin=new Thickness(max?8:0);
        MaxIcon.Text=max?"\uE923":"\uE922";
    }
    void Minimize(object sender,RoutedEventArgs e)=>WindowState=WindowState.Minimized;
    void Maximize(object sender,RoutedEventArgs e)=>WindowState=WindowState==WindowState.Maximized?WindowState.Normal:WindowState.Maximized;
    void Quit(object sender,RoutedEventArgs e)=>Close();
}
