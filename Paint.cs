using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DiskScope;

static class Theme
{
    public static bool Dark;
    public static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
    public static readonly SolidColorBrush[] Colors =
        new[]{"#3375DD","#0C9D91","#8159D7","#E28A36","#DB5976","#348BBF","#62A04D","#5359C9","#CA61BC","#1184A3","#BA7251","#42997C"}
        .Select(Brush).ToArray();
    public static SolidColorBrush Get(string name) => (SolidColorBrush)Application.Current.Resources[name];
    public static void Set(bool dark)
    {
        Dark = dark;
        void SetColor(string key, string day, string night) => Application.Current.Resources[key] = Brush(dark ? night : day);
        SetColor("Panel","#FFFFFF","#1F1F1F");
        SetColor("Soft","#F6F8FC","#333333");
        SetColor("Line","#DDE3EC","#515151");
        SetColor("RowRule","#EDF0F6","#202020");
        SetColor("Ink","#1A2840","#F1F1F1");
        SetColor("Muted","#5E6D85","#C6C6C6");
        SetColor("SmallSize","#68707A","#989898");
        SetColor("Hover","#F0F4FB","#414141");
        SetColor("Blue","#235FD7","#96CDF7");
        SetColor("Select","#E6EFFF","#194A72");
        SetColor("Track","#E7ECF4","#464646");
        SetColor("Bar","#548BFA","#0078D4");
        SetColor("Divider","#EDF1F7","#0D1119");
        SetColor("FolderHeading","#DCE5F4","#393939");
        SetColor("Chrome","#F3F3F3","#292929");
        SetColor("Control","#F3F3F3","#414141");
    }
}

class Surface : FrameworkElement
{
    internal static bool SmallSize(long bytes,long total) => total>0 && bytes<total*.001;
    readonly Typeface regular = new("Segoe UI");
    readonly Typeface bold = new("Segoe UI Semibold");
    protected double MeasureTitle(string title,double size) =>
        new FormattedText(title,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,bold,size,
            Brushes.White,VisualTreeHelper.GetDpi(this).PixelsPerDip).Width;
    readonly Dictionary<(string, double, bool, Brush, double, double),FormattedText> cache = new();
    protected void Label(DrawingContext dc, string value, double x, double y, double w, Brush color,
        bool strong = false, double size = 13, bool right = false)
    {
        if (w < 5 || value.Length == 0) return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var key = (value,size,strong,color,w,dpi);
        if (!cache.TryGetValue(key, out var t))
        {
            if (cache.Count > 2400) cache.Clear();
            t = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                strong ? bold : regular, size, color, dpi) {
                MaxLineCount=1, MaxTextWidth=w, Trimming=TextTrimming.CharacterEllipsis
            };
            cache[key] = t;
        }
        dc.DrawText(t,new Point(Math.Round(right ? x+w-t.Width : x), Math.Round(y-t.Height/2)));
    }
}
