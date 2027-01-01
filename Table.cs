using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using static DiskScope.Theme;
namespace DiskScope;

sealed class Table : Grid
{
    public bool IsTypes;
    public string RootLabel="";
    public ViewData? Data;
    public Entry? Selection;
    internal Entry? PaintedSelection;
    internal ViewData? PaintedView;
    public string? Filter;
    public Action<Entry>? Expand, Open, Menu;
    public Action<Entry?>? Picked;
    public FileSelection Picks=null!;
    int anchor=-1;
    public Action<string>? FilterClick;
    public Action<Column>? SortClick;
    readonly ScrollBar scroll = new() { Width = 12, Margin = new Thickness(0,Head,0,0), HorizontalAlignment = HorizontalAlignment.Right, SmallChange=1, Focusable=false };
    readonly Rows canvas;
    const int Head = 23, Row = 19;
    bool collapsed;
    bool ShowRoot => !IsTypes && Data?.Request.Flat==false;
    int Count => Data == null ? 0 : IsTypes ? Data.Types.Length :
        ShowRoot ? (collapsed ? 1 : Data.Rows.Length+1) : Data.Rows.Length;
    Entry AtRow(int i) => ShowRoot && i==0 ? Data!.Request.Scope : Data!.Rows[i-(ShowRoot?1:0)];
    void Toggle(Entry entry)
    {
        if(ShowRoot && entry==Data!.Request.Scope) { collapsed=!collapsed; LayoutScroll(); }
        else Expand?.Invoke(entry);
    }
    int First => (int)scroll.Value;
    int Page => Math.Max(1, (int)(ActualHeight-Head)/Row);
    int hover = -1;
    int current = -1;
    public Table()
    {
        ClipToBounds = true;
        Focusable = true;
        canvas = new Rows(this);
        Children.Add(canvas);
        Children.Add(scroll);
        scroll.ValueChanged += (_,_) => { hover = -1; Redraw(); };
        SizeChanged += (_,_) => LayoutScroll();
        canvas.MouseMove += Move;
        canvas.MouseLeave += (_,_) => { hover = -1; Redraw(); };
        canvas.MouseDown += Click;
        ToolTipService.SetInitialShowDelay(canvas, 650);
        ToolTipService.SetShowDuration(canvas, 12000);
    }

    void LayoutScroll()
    {
        scroll.ViewportSize = scroll.LargeChange = Page;
        scroll.Maximum = Math.Max(0, Count - Page);
        scroll.Visibility = scroll.Maximum == 0 ? Visibility.Collapsed : Visibility.Visible;
        Redraw();
    }
    public void Redraw() => canvas.InvalidateVisual();
    public void Update(ViewData? result, bool reset)
    {
        if (reset || Data?.Request.Scope!=result?.Request.Scope) collapsed=false;
        if(reset || Data?.Rows!=result?.Rows) anchor=-1;
        Data = result;
        PaintedSelection=null;
        PaintedView=null;
        if (reset) { scroll.Value = 0; current = -1; }
        if (!IsTypes && current>=0 && (current>=Count || !Equals(AtRow(current),Selection))) current=-1;
        hover = -1;
        LayoutScroll();
    }
    public void Reveal(int i)
    {
        if (ShowRoot && collapsed) { collapsed=false; LayoutScroll(); }
        RevealRow(i+(ShowRoot?1:0));
        anchor=current;
    }
    void RevealRow(int i)
    {
        current = i;
        if (i < First || i >= First + Page) scroll.Value = Math.Max(0, i-Page/2);
        Redraw();
    }
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        scroll.Value -= Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta)/40);
        e.Handled = true;
    }
    int Index(Point p) => p.Y < Head ? -1 : First + (int)(p.Y-Head)/Row;
    int Indent(Entry item)
    {
        if (Data!.Request.Flat || item==Data.Request.Scope) return 0;
        int d=1;
        for (var a=item.Parent; a!=null && a!=Data.Request.Scope; a=a.Parent) d++;
        return Math.Min(d*17, Math.Max(0, (int)canvas.NameWidth-95));
    }
    void Move(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(canvas);
        int i = Index(p);
        canvas.Cursor = i < 0 || IsTypes ? Cursors.Hand : Cursors.Arrow;
        if (i == hover) return;
        hover = i;
        Redraw();
        if (i < 0 || i >= Count) { canvas.ToolTip = null; return; }
        if (IsTypes) canvas.ToolTip = $"Filter by {Data!.Types[i].Name}";
        else
        {
            var item = AtRow(i);
            canvas.ToolTip = $"{item.FullPath}\n{item.Size:N0} bytes   ·   {Format.Size(item.Allocated)} allocated";
        }
    }
    internal void Pick(int i,ModifierKeys modifiers,bool context=false)
    {
        if(IsTypes || i<0 || i>=Count) return;
        var entry=AtRow(i);
        current=i;
        if(context && Picks.Contains(entry)) return;
        bool toggle=!context && modifiers.HasFlag(ModifierKeys.Control);
        if(!context && modifiers.HasFlag(ModifierKeys.Shift) && anchor>=0 && anchor<Count)
        {
            if(!toggle) Picks.Clear();
            int offset=ShowRoot?1:0;
            for(int j=Math.Max(offset,Math.Min(anchor,i));j<=Math.Max(anchor,i);j++)
                Picks.Add(Data!.Rows.Key(j-offset));
            Picked?.Invoke(Picks.Contains(entry)?entry:Picks.First);
            return;
        }
        anchor=i;
        if(toggle && FileActions.IsFile(entry))
        {
            Picks.Toggle(entry);
            Picked?.Invoke(Picks.Contains(entry)?entry:Picks.First);
        }
        else
        {
            Picks.Set(entry);
            Picked?.Invoke(entry);
        }
    }
    internal void PickAll()
    {
        if(Data==null || IsTypes || collapsed) return;
        Picks.Clear();
        for(int i=0;i<Data.Rows.Length;i++) Picks.Add(Data.Rows.Key(i));
        Picked?.Invoke(Picks.First);
    }
    void Click(object sender, MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(canvas);
        int i = Index(p);
        if (Data == null) return;
        if (i < 0)
        {
            var col = canvas.Columns.Find(c => p.X >= c.X && p.X < c.X+c.W);
            if (col.W>0 && col.Id != Column.Path) SortClick?.Invoke(col.Id);
            return;
        }
        if (i >= Count) return;
        current = i;
        if (IsTypes) { if (e.ClickCount == 1) FilterClick?.Invoke(Data.Types[i].Name); return; }
        var item = AtRow(i);
        Pick(i,Keyboard.Modifiers,e.ChangedButton==MouseButton.Right);
        if (e.ChangedButton == MouseButton.Right) Menu?.Invoke(item);
        else if (item.IsFolder && p.X <= Indent(item)+21)
        {
            if (e.ClickCount == 1) Toggle(item);
        }
        else if (e.ClickCount == 2 && item==Data.Request.Scope) Toggle(item);
        else if (e.ClickCount == 2 && Keyboard.Modifiers==ModifierKeys.None) Open?.Invoke(item);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Count == 0 || Data == null) return;
        int i = e.Key switch {
            Key.Up => current-1, Key.Down => current+1, Key.Home => 0,
            Key.End => Count-1, Key.PageUp => current-Page, Key.PageDown => current+Page, _ => -2
        };
        if (i != -2)
        {
            i = Math.Clamp(i, 0, Count-1);
            RevealRow(i);
            if (IsTypes) { hover = i; Redraw(); }
            else Pick(i,Keyboard.Modifiers);
        }
        else if (current >= 0 && current < Count)
        {
            if (IsTypes && e.Key == Key.Enter) FilterClick?.Invoke(Data.Types[current].Name);
            else if (!IsTypes)
            {
                var entry = AtRow(current);
                if (e.Key == Key.Enter && entry==Data.Request.Scope) Toggle(entry);
                else if (e.Key == Key.Enter) Open?.Invoke(entry);
                else if (e.Key == Key.Apps) { Pick(current,ModifierKeys.None,true); Menu?.Invoke(entry); }
                else if (entry==Data.Request.Scope && e.Key is Key.Left or Key.Right)
                {
                    if ((e.Key==Key.Right)==collapsed) Toggle(entry);
                }
                else if (entry.IsFolder && (e.Key == Key.Right && !Data.Request.Expanded.Contains(entry) ||
                    e.Key == Key.Left && Data.Request.Expanded.Contains(entry))) Toggle(entry);
                else return;
            }
        }
        e.Handled = true;
    }

    record struct Col(Column Id, double X, double W);
    sealed class Rows(Table table) : Surface
    {
        public readonly List<Col> Columns = [];
        public double NameWidth;
        static readonly Brush Gold = Brush("#F4B337"), Yellow = Brush("#FFCC56");
        void LayoutColumns(bool flat)
        {
            Columns.Clear();
            double w = ActualWidth - (table.scroll.IsVisible ? 12 : 0);
            double x = 0;
            void Add(Column id, double width) { if (width>0) { Columns.Add(new(id, x, width)); x+=width; } }
            if (table.IsTypes)
            {
                double files = w>=275 ? 66 : 0, share = w>=370 ? 100 : 58;
                Add(Column.Name,w-files-share-78);
                Add(Column.Share,share);
                Add(Column.Size,78);
                Add(Column.Files,files);
                return;
            }
            double modified=w>=(flat?695:790)?105:0, alloc=w>=563?88:0, folders=!flat && w>=660?70:0;
            double count=!flat && w>=524?68:0, bar=w<675?76:Math.Min(103,w*.103);
            double items=!flat && w>=920 ? 66 : 0;
            double free=w-modified-alloc-folders-count-bar-84-items;
            NameWidth = flat ? Math.Round(free*.48) : free;
            Add(Column.Name,NameWidth);
            Add(Column.Share,bar);
            Add(Column.Size,84);
            Add(Column.Allocated,alloc);
            Add(Column.Items,items);
            Add(Column.Files,count);
            Add(Column.Folders,folders);
            Add(Column.Modified,modified);
            if (flat) Add(Column.Path,free-NameWidth);
        }

        protected override void OnRender(DrawingContext dc)
        {
            var data=table.Data;
            var ink=Get("Ink"); var muted=Get("Muted"); var blue=Get("Blue");
            bool types=table.IsTypes;
            var sort=types? data?.Request.TypeOrder : data?.Request.Order;
            dc.DrawRectangle(Get("Panel"),null,new Rect(RenderSize));
            dc.DrawRectangle(Get("Soft"),null,new Rect(0,0,ActualWidth,Head));
            dc.DrawRectangle(Get("Line"),null,new Rect(0,Head-1,ActualWidth,1));
            dc.DrawRectangle(Get("Line"),null,new Rect(0,0,ActualWidth,1));
            LayoutColumns(data?.Request.Flat == true);
            foreach (var col in Columns)
            {
                bool active=sort?.Key == col.Id;
                string title = col.Id switch {
                    Column.Name when types => "Extension", Column.Path => "Location",
                    Column.Share => types || data?.Request.Flat==true ? "Percent" : "% of Parent", Column.Modified => "Last Modified", _ => col.Id.ToString()
                };
                if (active) title += sort!.Value.Desc ? " ↓" : " ↑";
                dc.DrawRectangle(Get("Line"),null,new Rect(col.X+col.W-1,0,1,Head));
                Label(dc,title,col.X+5,Head/2.0,col.W-9,ink,false,12);
            }
            table.PaintedView=data;
            table.PaintedSelection=null;
            if (data == null || table.Count == 0)
            {
                Label(dc,data == null || !data.Request.Complete ? "Scanning…" : types ? "No file types" :
                    data.Request.Flat ? "No matching files" : "No items to show",16,Head+25,ActualWidth-24,muted);
                return;
            }
            for (int i=table.First; i<table.Count && i<=table.First+table.Page; i++)
            {
                double y=Head+(i-table.First)*Row, cy=y+Row/2;
                Entry? f=types?null:table.AtRow(i);
                Kind? k=types?data.Types[i]:null;
                long size=f?.Size??k!.Size;
                long total=types?data.Total : data.Request.Flat || f==data.Request.Scope ? data.Visible : f!.Parent!.Size;
                double ratio=total==0?0:Math.Clamp((double)size/total,0,1);
                bool sel=types?k!.Name==table.Filter:f!.IsFolder?Equals(f,table.Selection):table.Picks.Contains(f);
                var accent=types?Theme.Colors[k!.Color%Theme.Colors.Length]:Get("Bar");
                if (sel || table.hover==i) dc.DrawRectangle(Get(sel?"Select":"Hover"),null,new Rect(0,y,ActualWidth,Row));
                if(sel && !types && Equals(f,table.Selection)) table.PaintedSelection=f;
                if (sel) dc.DrawRectangle(blue,null,new Rect(0,y,3,Row));
                if (!Dark) dc.DrawRectangle(Get("RowRule"),null,new Rect(0,y+Row-1,ActualWidth,1));
                foreach (var c in Columns)
                {
                    double x=c.X+5,w=c.W-10;
                    if (c.Id==Column.Name)
                    {
                        if (types)
                        {
                            dc.DrawRectangle(accent,null,new Rect(x-2,cy-8,16,16));
                            Label(dc,k!.Name,x+19,cy,w-15,ink,false,12);
                        }
                        else
                        {
                            double left=x+table.Indent(f!);
                            if (!data.Request.Flat)
                            {
                                if (f!.IsFolder && f.ChildCount>0)
                                    {
                                    bool open=f==data.Request.Scope ? !table.collapsed : data.Request.Expanded.Contains(f);
                                    dc.DrawRectangle(null,new Pen(muted,1),new Rect(left+1.5,cy-4.5,9,9));
                                    dc.DrawRectangle(muted,null,new Rect(left+3,cy-.5,6,1));
                                    if(!open) dc.DrawRectangle(muted,null,new Rect(left+5.5,cy-3,1,6));
                                }
                                left+=16;
                            }
                            if (f!.IsFolder)
                            {
                                dc.DrawRoundedRectangle(Gold,null,new Rect(left,cy-7,8,6),1.4,1.4);
                                dc.DrawRoundedRectangle(Gold,null,new Rect(left,cy-5,16,11),1.5,1.5);
                                dc.DrawRoundedRectangle(Yellow,null,new Rect(left,cy-3,16,9),1.4,1.4);
                            }
                            else
                            {
                                dc.DrawRoundedRectangle(null,new Pen(muted,1),new Rect(left+2,cy-7,11,14),1,1);
                                dc.DrawRectangle(muted,null,new Rect(left+5,cy-2,5,1));
                                dc.DrawRectangle(muted,null,new Rect(left+5,cy+1,5,1));
                            }
                            Label(dc,f==data.Request.Scope && f.Parent==null ? table.RootLabel : f.Name,left+20,cy,c.W-left-23,ink,false,12);
                        }
                    }
                    else if (c.Id==Column.Share)
                    {
                        double bw=w-46;
                        if (bw>=12)
                        {
                            dc.DrawRectangle(Get("Track"),null,new Rect(x,cy-6,bw,12));
                            if (size>0) dc.DrawRectangle(accent,null,new Rect(x,cy-6,Math.Max(1,bw*ratio),12));
                        }
                        Label(dc,Format.Percent(ratio),x,cy,w,ink,false,12,true);
                    }
                    else
                    {
                        string val=c.Id switch {
                            Column.Size => Format.Size(size), Column.Allocated=>Format.Size(f!.Allocated),
                            Column.Modified=>Format.Date(f!.Modified), Column.Path=>f!.Parent!.FullPath,
                            Column.Items=>f!.IsFolder?(f.Files+f.Folders).ToString("N0"):"",
                            Column.Files=>types?k!.Files.ToString("N0"):f!.IsFolder?f.Files.ToString("N0"):"",
                            Column.Folders=>f!.IsFolder?f.Folders.ToString("N0"):"",_=>""
                        };
                        long basis=types?data.Total:data.Visible;
                        bool small=!sel && table.hover!=i && c.Id switch
                        {
                            Column.Size=>SmallSize(size,basis),
                            Column.Allocated=>SmallSize(f!.Allocated,basis),
                            _=>false
                        };
                        Label(dc,val,x,cy,w,small?Get("SmallSize"):ink,false,12,c.Id!=Column.Path);
                    }
                }
            }
        }
    }
}
