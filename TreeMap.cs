using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using static DiskScope.Theme;
namespace DiskScope;

sealed class TreeMap : Surface
{
    record Cell(Entry Entry, Rect Bounds);
    // Bucket by screen position. Hover work stays local even with thousands of cells.
    const int Bucket = 32;
    readonly Dictionary<(int,int),List<Cell>> hit = [];
    readonly Dictionary<Entry,Cell> cells = [];
    readonly Dictionary<Entry,Rect> headings = [];
    internal Rect? Heading(Entry item) => headings.TryGetValue(item,out var r) ? r : null;
    internal ViewData? PaintedView;
    internal Entry? ProbeSelection()
    {
        if(Data==null) return null;
        foreach(var tile in Data.Tiles)
        {
            if(tile.Item.IsGroup || !cells.TryGetValue(tile.Item,out var cell)) continue;
            var r=cell.Bounds;
            if(At(new Point(r.Left+1,r.Top+1))?.Entry!=tile.Item) continue;
            Select?.Invoke(tile.Item);
            return tile.Item;
        }
        return null;
    }
    DrawingGroup? picture,selectionOverlay;
    public void SelectionChanged()
    {
        selectionOverlay=null;
        InvalidateVisual();
    }
    Cell? hover;
    public ViewData? Data;
    public Entry? Selected;
    public FileSelection Picks=new();
    public static readonly Rect Full=new(0,0,1,1);
    public Rect Area { get; private set; }=Full;
    public Action<Rect>? ZoomRequested;
    Rect viewport,marquee=Rect.Empty;
    Point? origin;
    public double Scale=>1/Area.Width;
    public void SetArea(Rect area)
    {
        if(area==Area) return;
        Area=area;
        Refresh();
    }
    internal void ZoomTo(Rect box)
    {
        box.Intersect(new Rect(RenderSize));
        if(Data==null || box.Width<6 || box.Height<6 || box.IsEmpty) return;
        // Fit the entire selection, preserving both aspect ratio and file proportions.
        double span=Math.Max(1.0/128,Area.Width*Math.Max(box.Width/ActualWidth,box.Height/ActualHeight));
        double x=Area.X+Area.Width*(box.X+box.Width/2)/ActualWidth;
        double y=Area.Y+Area.Height*(box.Y+box.Height/2)/ActualHeight;
        ZoomRequested?.Invoke(new Rect(Math.Clamp(x-span/2,0,1-span),Math.Clamp(y-span/2,0,1-span),span,span));
    }
    Rect Project(Rect r)
    {
        if(Area==Full) return r;
        r.Intersect(viewport);
        if(r.IsEmpty) return r;
        return new Rect((r.X-viewport.X)*Scale,(r.Y-viewport.Y)*Scale,r.Width*Scale,r.Height*Scale);
    }
    public Action<Entry>? Select, Open, Menu;
    public Action<Entry?>? Inspect;
    internal int CellCount => cells.Count;

    // Paint small rectangles directly into one device-resolution layer. WPF
    // only needs to retain one image and the relatively few readable labels.
    sealed class Raster(Size bounds, DpiScale dpi)
    {
        readonly int width=Math.Max(1,(int)Math.Ceiling(bounds.Width*dpi.DpiScaleX));
        readonly int height=Math.Max(1,(int)Math.Ceiling(bounds.Height*dpi.DpiScaleY));
        int[]? pixels;
        public void Fill(Rect rect, Brush fill)
        {
            if(rect.IsEmpty) return;
            pixels??=new int[width*height];
            var color=((SolidColorBrush)fill).Color;
            int value=unchecked((int)0xff000000) | color.R<<16 | color.G<<8 | color.B;
            int x=Math.Clamp((int)Math.Round(rect.Left*dpi.DpiScaleX),0,width);
            int right=Math.Clamp((int)Math.Round(rect.Right*dpi.DpiScaleX),0,width);
            int y=Math.Clamp((int)Math.Round(rect.Top*dpi.DpiScaleY),0,height);
            int bottom=Math.Clamp((int)Math.Round(rect.Bottom*dpi.DpiScaleY),0,height);
            int w=right-x, h=bottom-y;
            if(w<=0 || h<=0) return;
            if (fill==TinyFill)
            {
                // Draw each shared edge once, inside the original device-pixel bounds.
                // Leave slivers intact and soften the seams on very dense patches.
                int seam=Math.Min(w,h)<5 ? unchecked((int)0xff37393d) : unchecked((int)0xff2e3034);
                for(;y<bottom;y++)
                {
                    var row=pixels.AsSpan(y*width+x,w);
                    row.Fill(h>=3 && y==bottom-1 ? seam : value);
                    if(w>=3) row[^1]=seam;
                }
                return;
            }
            for(;y<bottom;y++) pixels.AsSpan(y*width+x,w).Fill(value);
        }
        public BitmapSource Image()
        {
            var bitmap=BitmapSource.Create(width,height,dpi.PixelsPerInchX,dpi.PixelsPerInchY,
                PixelFormats.Bgra32,null,pixels!,width*4);
            bitmap.Freeze();
            return bitmap;
        }
    }

    static readonly Brush Highlight = Brush("#33FFFFFF");
    static readonly Brush Subtext = Brush("#EBFFFFFF");
    static readonly Brush TinyFill = Brush("#424448");
    static readonly Brush[][] Shades = Theme.Colors.Select(b =>
        new[]{ 1.0, .85, 1.13, .75, .94, 1.22, .81, 1.06 }.Select(scale =>
        {
            byte Tone(byte value) => (byte)(scale<=1 ? value*scale : value+(255-value)*(scale-1));
            var c=b.Color;
            var brush=new SolidColorBrush(Color.FromRgb(Tone(c.R),Tone(c.G),Tone(c.B)));
            brush.Freeze();
            return (Brush)brush;
        }).ToArray()).ToArray();

    public TreeMap()
    {
        Focusable=true;
        ClipToBounds=true;
        Cursor=Cursors.Hand;
        ToolTipService.SetInitialShowDelay(this,320);
        SizeChanged+=(_,_)=>Refresh();
        MouseLeave+=(_,_)=>SetHover(null);
    }
    public void Refresh()
    {
        CancelDrag();
        picture=selectionOverlay=null;
        SetHover(null);
        InvalidateVisual();
    }
    void Register(Entry item, Rect bounds, bool heading=false)
    {
        var cell=new Cell(item,bounds);
        if (heading) headings[item]=bounds;
        else cells[item]=cell;
        for (int y=(int)bounds.Top/Bucket;y<=(int)bounds.Bottom/Bucket;y++)
            for (int x=(int)bounds.Left/Bucket;x<=(int)bounds.Right/Bucket;x++)
            {
                if (!hit.TryGetValue((x,y),out var bucket)) hit[(x,y)]=bucket=[];
                bucket.Add(cell);
            }
    }
    Cell? At(Point pos)
    {
        if(picture==null) return null;
        if (hit.TryGetValue(((int)pos.X/Bucket,(int)pos.Y/Bucket),out var bucket))
            for(int i=bucket.Count-1;i>=0;i--)
                if (bucket[i].Bounds.Contains(pos)) return bucket[i];
        return null;
    }
    void SetHover(Cell? cell)
    {
        if (hover == cell) return;
        hover=cell;
        ToolTip=cell==null?null:cell.Entry.IsGroup?$"{cell.Entry.Parent!.FullPath}\nSmaller items · {Format.Size(cell.Entry.Size)}\nDouble-click to zoom in":$"{cell.Entry.FullPath}\n{Format.Size(cell.Entry.Size)}";
        Inspect?.Invoke(cell?.Entry);
        InvalidateVisual();
    }
    Point Pointer(MouseEventArgs e)
    {
        var p=e.GetPosition(this);
        return new(Math.Clamp(p.X,0,ActualWidth),Math.Clamp(p.Y,0,ActualHeight));
    }
    public bool CancelDrag()
    {
        if(origin==null) return false;
        origin=null; marquee=Rect.Empty;
        if(IsMouseCaptured) ReleaseMouseCapture();
        InvalidateVisual();
        return true;
    }
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        CancelDrag();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p=Pointer(e);
        if(origin is not {} start) { SetHover(At(p)); return; }
        if(e.LeftButton!=MouseButtonState.Pressed) { CancelDrag(); return; }
        marquee=new Rect(start,p);
        InvalidateVisual();
    }
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if(e.ChangedButton is not (MouseButton.Left or MouseButton.Right)) return;
        Focus();
        var point=Pointer(e);
        var item=At(point)?.Entry;
        if(e.ChangedButton==MouseButton.Right)
        {
            CancelDrag();
            if(item==null) return;
            if(item.IsGroup) item=item.Parent!;
            if(!Picks.Contains(item)) Select?.Invoke(item);
            Menu?.Invoke(item);
        }
        else if(e.ClickCount==2 && item!=null && Keyboard.Modifiers==ModifierKeys.None) Open?.Invoke(item);
        else if(Data!=null && CaptureMouse())
        {
            SetHover(null);
            origin=point;
        }
        e.Handled=true;
    }
    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if(origin is not {} start || e.ChangedButton!=MouseButton.Left) return;
        var box=new Rect(start,Pointer(e));
        CancelDrag();
        e.Handled=true;
        if(box.Width>=6 && box.Height>=6) ZoomTo(box);
        else if(box.Width<6 && box.Height<6 && At(start)?.Entry is {} item)
            Select?.Invoke(item.IsGroup?item.Parent!:item);
    }
    protected override void OnRender(DrawingContext dc)
    {
        if (picture==null)
        {
            viewport=new Rect(Area.X*ActualWidth,Area.Y*ActualHeight,Area.Width*ActualWidth,Area.Height*ActualHeight);
            picture=new DrawingGroup();
            cells.Clear();
            headings.Clear();
            hit.Clear();
            using (var g=picture.Open())
            {
                var raster=new Raster(RenderSize,VisualTreeHelper.GetDpi(this));
                raster.Fill(new Rect(RenderSize),Get("Panel"));
                var labels=new DrawingGroup();
                using(var text=labels.Open())
                {
                    if (Data?.Tiles.Length>0) Layout(text,raster,Data.Tiles,new Rect(RenderSize),0,0);
                    else Label(text,Data==null || !Data.Request.Complete?"Calculating sizes…":"No data to display",8,22,ActualWidth-16,Get("Muted"));
                }
                g.DrawImage(raster.Image(),new Rect(RenderSize));
                g.DrawDrawing(labels);
            }
            picture.Freeze();
        }
        dc.DrawDrawing(picture);
        PaintedView=Data;
        if(Picks.Count>1)
        {
            // Reuse the overlay during hover and drag, even with thousands of selections.
            if(selectionOverlay==null)
            {
                selectionOverlay=new DrawingGroup();
                using(var layer=selectionOverlay.Open())
                {
                    if(!Picks.HasSnapshot && Picks.Count<cells.Count)
                    {
                        foreach(var key in Picks.Keys)
                            if(cells.TryGetValue(key.Resolve(),out var chosen)) Outline(layer,chosen,true);
                    }
                    else foreach(var cell in cells.Values)
                        if(Picks.Contains(cell.Entry)) Outline(layer,cell,true);
                }
                selectionOverlay.Freeze();
            }
            dc.DrawDrawing(selectionOverlay);
        }
        else if (Selected!=null && cells.TryGetValue(Selected,out var active)) Outline(dc,active,true);
        if(!marquee.IsEmpty) dc.DrawRectangle(Brush("#40519EFF"),new Pen(Brushes.White,1.5),marquee);
        if (hover!=null) Outline(dc,hover,false);
        static void Outline(DrawingContext dc,Cell cell,bool selected)
        {
            var r=cell.Bounds;
            if(selected && (r.Width<=5 || r.Height<=5))
            {
                dc.DrawRectangle(Highlight,null,r);
                return;
            }
            if (r.Width>5 && r.Height>5) r.Inflate(-1,-1);
            dc.DrawRectangle(selected?null:Highlight,new Pen(Brushes.White,2),r);
            if (selected) dc.DrawRectangle(null,new Pen(Get("Ink"),1),r);
        }
    }

    // Split the longer axis near half the bytes. Pixel-sized groups stop here
    // instead of producing zero-width children or long runs of invisible tiles.
    void Layout(DrawingContext dc, Raster raster, Tile[] list, Rect bounds, int depth, int family, int inline=0)
    {
        double[] bytes=new double[list.Length+1];
        for(int i=0;i<list.Length;i++) bytes[i+1]=bytes[i]+list[i].Size;
        Partition(0,list.Length,bounds);
        void Partition(int start,int end,Rect rect)
        {
            if (rect.Width<Area.Width || rect.Height<Area.Height || end<=start || !rect.IntersectsWith(viewport)) return;
            if (end-start==1) { DrawTile(dc,raster,list[start],rect,depth,family,start,start==0?inline:0); return; }
            if (rect.Width*rect.Height<=3*Area.Width*Area.Height)
            {
                raster.Fill(Project(rect),TinyFill);
                return;
            }
            double mid=(bytes[start]+bytes[end])/2;
            int k=Array.BinarySearch(bytes,start+1,end-start-1,mid);
            if(k<0) k=Math.Min(end-1,~k);
            if(k>start+1 && mid-bytes[k-1]<bytes[k]-mid) k--;
            double fraction=(bytes[k]-bytes[start])/(bytes[end]-bytes[start]);
            bool across=rect.Width>=rect.Height;
            double axis=across?rect.Width:rect.Height;
            double split=Math.Round(axis*fraction);
            if(Scale>1 && (split<=0 || split>=axis)) split=axis*fraction;
            if(split>=axis)
            {
                // Give a dominant entry its full area when the tail is sub-pixel.
                Partition(start,k,rect);
                return;
            }
            if (across)
            {
                Partition(start,k,new Rect(rect.X,rect.Y,split,rect.Height));
                Partition(k,end,new Rect(rect.X+split,rect.Y,axis-split,rect.Height));
            }
            else
            {
                Partition(start,k,new Rect(rect.X,rect.Y,rect.Width,split));
                Partition(k,end,new Rect(rect.X,rect.Y+split,rect.Width,axis-split));
            }
        }
    }

    void DrawTile(DrawingContext dc, Raster raster, Tile tile, Rect rect, int depth, int family, int index, int inline)
    {
        bool root=depth==0;
        bool byType=Data!.Request.FileMap;
        if (root) family=tile.Color%Shades.Length;
        else if (tile.Item.IsFolder && index>0) family=(family+index*5)%Shades.Length;
        var fill=Shades[family][root && !byType ? 0 : (index+depth)%8];
        double shortest=Math.Min(rect.Width,rect.Height);
        double gap=shortest<6 ? 0 : root && !byType ? .75 : .35;
        var r=rect;
        if (gap>0) r=new Rect(r.X,r.Y,r.Width-2*gap,r.Height-2*gap);
        if (r.IsEmpty) return;
        var screen=Project(rect);
        if(screen.IsEmpty || screen.Width<=0 || screen.Height<=0) return;
        Register(tile.Item,screen);
        var children=tile.Children;
        bool nested=children is {Length:>0} && shortest*Scale>=4 && r.Width*r.Height>=15*Area.Width*Area.Height;
        if (nested)
        {
            raster.Fill(Project(r),Get("Panel"));
            int remaining=Math.Max(0,inline-1);
            if(inline==0 && r.Width>=58 && r.Height>=39 && depth<12)
            {
                const int h=13;
                var band=new Rect(r.X,r.Y,r.Width,h);
                remaining=DrawPath(dc,raster,tile,Project(band));
                r=new Rect(r.X,r.Y+h,r.Width,r.Height-h);
            }
            else if (inline==0)
                while (children is {Length:1} && children[0].Children is {Length:>0} next) children=next;
            Layout(dc,raster,children!,r,depth+1,family,remaining);
            return;
        }
        r=Project(r);
        bool small=tile.Item.IsGroup || tile.Size<Data.Visible*.0001*Area.Width*Area.Height || screen.Width*screen.Height<12;
        // Paint edge to edge without changing partitioning or hit testing.
        raster.Fill(small ? screen : r,small ? TinyFill : fill);
        if (r.Width<50 || r.Height<17) return;
        bool roomy=r.Width>122 && r.Height>=64;
        double pad=roomy?9:4;
        var y=r.Y+(roomy?16:Math.Min(r.Height/2,11));
        Label(dc,tile.Item.Name,r.X+pad,y,r.Width-pad*2,Brushes.White,true,roomy?13:11);
        if (r.Height>=36 && r.Width>68)
            Label(dc,Format.Size(tile.Size),r.X+pad,y+(roomy?18:15),r.Width-pad*2,Subtext,false,11);
    }

    int DrawPath(DrawingContext dc,Raster raster,Tile tile,Rect band)
    {
        // Only merge the captions of the largest child chain. Siblings retain
        // their own layout, title and hit targets, even for an ellipsized path.
        var path=new List<Tile>{tile};
        while (path[^1].Children is {Length:>0} children &&
               children[0].Children is {Length:>0} && children[0].Size>=path[^1].Size*.75)
            path.Add(children[0]);
        raster.Fill(band,Get("FolderHeading"));
        if(band.IsEmpty || band.Width<12 || band.Height<10) return path.Count-1;
        double x=band.X+2, y=band.Y+band.Height/2, right=band.Right-2;
        const double gap=5;
        for(int i=0;i<path.Count;i++)
        {
            var item=path[i].Item;
            string name=item.Name;
            if (i==0 && path.Count>1 && name.StartsWith("The ",StringComparison.OrdinalIgnoreCase) && name.Length>4)
                name=name[4..];
            double width=MeasureTitle(name,10)+1;
            double available=right-x;
            bool more=i<path.Count-1;
            if (width+(more?gap+10:0)>available)
            {
                // WPF trims the remaining path with a trailing ellipsis.
                Register(item,new Rect(x,band.Y,available,band.Height),true);
                Label(dc,string.Join("/",path.Skip(i).Select(p=>p.Item.Name)),x,y,available,Get("Ink"),true,10);
                return path.Count-1;
            }
            Register(item,new Rect(x,band.Y,width,band.Height),true);
            Label(dc,name,x,y,width,Get("Ink"),true,10);
            x+=width;
            if (more)
            {
                Label(dc,"/",x,y,gap,Get("Muted"),true,10);
                x+=gap;
            }
        }
        string size=$"({Format.Size(tile.Size)})";
        if (right-x>=MeasureTitle(size,10)+5)
            Label(dc,size,x+4,y,right-x-4,SmallSize(tile.Size,Data!.Visible)?Get("SmallSize"):Get("Muted"),false,10);
        return path.Count-1;
    }
}
