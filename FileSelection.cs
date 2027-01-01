using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DiskScope;

// Compact MFT entries are recreated as rows scroll into view. Keep keys, not row objects.
sealed class FileSelection
{
    HashSet<RowKey> keys=[];
    long bytes;
    public int Count=>keys.Count;
    public IEnumerable<RowKey> Keys=>keys;
    public Entry? First=>Count==0?null:keys.First().Resolve();
    public string Summary=>$"{Count:N0} files selected · {Format.Size(bytes)}";
    public bool Contains(Entry file)=>keys.Contains(new(file));
    public void Clear()
    {
        if(keys.Count>65536) keys=[];
        else keys.Clear();
        bytes=0;
    }
    public void Set(Entry? file)
    {
        Clear();
        if(file!=null) Add(new(file));
    }
    public void Add(RowKey key)
    {
        if(key.Parent!=null && (key.Direct==null || FileActions.IsFile(key.Direct)) && keys.Add(key)) bytes+=key.Size;
    }
    public void Toggle(Entry file)
    {
        var key=new RowKey(file);
        if(keys.Remove(key)) bytes-=key.Size;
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
