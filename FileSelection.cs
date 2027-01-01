using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiscScope;

// Compact MFT entries are recreated as rows scroll into view. Keep keys, not row objects.
sealed class FileSelection
{
    // Select-all holds the displayed rows. Only individual changes need storage.
    ViewData? all;
    HashSet<RowKey> keys=[],excluded=[];
    long bytes;
    public bool HasSnapshot=>all!=null;
    public int Count=>(all?.Rows.FileCount??0)-excluded.Count+keys.Count;
    public IEnumerable<RowKey> Keys=>all==null ? keys :
        all.Rows.Files().Where(k=>!excluded.Contains(k)).Concat(keys);
    public Entry? First=>Count==0?null:Keys.First().Resolve();
    public string Summary=>$"{Count:N0} files selected · {Format.Size(bytes)}";

    bool InSnapshot(RowKey key)
    {
        if(all==null || key.Direct is {} item && !FileActions.IsFile(item)) return false;
        var q=all.Request;
        if(q.Filter!=null && key.Extension!=q.Filter) return false;
        if(q.Search.Length!=0 && !key.Name.Contains(q.Search,StringComparison.OrdinalIgnoreCase)) return false;
        for(var p=key.Parent;p!=null;p=p.Parent)
        {
            if(p==q.Scope) return true;
            if(!q.Flat && q.Filter==null && q.Search.Length==0 && !q.Expanded.Contains(p)) return false;
        }
        return false;
    }
    public bool Contains(Entry file)
    {
        var key=new RowKey(file);
        return keys.Contains(key) || (InSnapshot(key) && !excluded.Contains(key));
    }
    public void Clear()
    {
        all=null;
        if(keys.Count>65536) keys=[];
        else keys.Clear();
        if(excluded.Count>65536) excluded=[];
        else excluded.Clear();
        bytes=0;
    }
    public void SelectAll(ViewData data)
    {
        Clear();
        if(data.Rows.FileCount==0) return;
        all=data;
        bytes=data.Rows.FileBytes;
    }
    public void Set(Entry? file)
    {
        Clear();
        if(file!=null) Add(new(file));
    }
    public void Add(RowKey key)
    {
        if(key.Parent==null || key.Direct is {} item && !FileActions.IsFile(item)) return;
        if(InSnapshot(key)?excluded.Remove(key):keys.Add(key)) bytes+=key.Size;
    }
    public void Toggle(Entry file)
    {
        var key=new RowKey(file);
        if(keys.Remove(key) || (InSnapshot(key) && excluded.Add(key))) bytes-=key.Size;
        else Add(key);
    }
}

sealed class DeleteDialog : Window
{
    public DeleteDialog(Window owner,RowKey[] files,bool permanent)
    {
        Owner=owner;
        Title=permanent?"Delete permanently":"Move to Recycle Bin";
        WindowStartupLocation=WindowStartupLocation.CenterOwner;
        ShowInTaskbar=false;
        Width=660; Height=files.Length>3?380:255;
        MinWidth=440; MinHeight=240;
        Foreground=Theme.Get("Ink"); Background=Theme.Get("Panel");
        var panel=new DockPanel{Margin=new Thickness(16)};
        Content=panel;
        void Add(UIElement child,Dock dock){DockPanel.SetDock(child,dock);panel.Children.Add(child);}
        string count=files.Length==1?"1 file":$"{files.Length:N0} files";
        Add(new TextBlock{Text=$"{Title}  ·  {count}  ({Format.Size(files.Sum(k=>k.Size))})",
            FontWeight=FontWeights.SemiBold,FontSize=16},Dock.Top);
        Add(new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,8,0,12),Text=permanent?
            "This bypasses the Recycle Bin and cannot be undone.":"Disk space is freed when the Recycle Bin is emptied."},Dock.Top);
        var buttons=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Right,Margin=new Thickness(0,14,0,0)};
        var cancel=new Button{Content="Cancel",IsCancel=true,Padding=new Thickness(15,5,15,5)};
        var confirm=new Button{Content=Title,Padding=cancel.Padding,Margin=new Thickness(10,0,0,0),BorderBrush=Theme.Get("Line")};
        cancel.BorderBrush=Theme.Get("Line");
        if(permanent)
        {
            confirm.Background=Theme.Brush("#AE262E");
            confirm.Foreground=Brushes.White;
            confirm.Resources["Hover"]=Theme.Brush("#CA303B");
        }
        confirm.Click+=(_,_)=>DialogResult=true;
        buttons.Children.Add(cancel); buttons.Children.Add(confirm);
        Add(buttons,Dock.Bottom);
        var list=new ListBox{ItemsSource=files,Background=Background,Foreground=Foreground};
        ScrollViewer.SetHorizontalScrollBarVisibility(list,ScrollBarVisibility.Auto);
        panel.Children.Add(list);
        Loaded+=(_,_)=>cancel.Focus();
    }
}
