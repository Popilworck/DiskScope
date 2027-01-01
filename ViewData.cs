using System.IO;
namespace DiscScope;

enum Column { Name, Size, Allocated, Items, Files, Folders, Modified, Share, Path }
readonly record struct Order(Column Key, bool Desc = true)
{
    public Order Toggle(Column key) => new(key, Key == key ? !Desc : key is not (Column.Name or Column.Path));
}
sealed class Kind(string name)
{
    public readonly string Name = name;
    public long Size;
    public int Files, Color;
}
record Tile(Entry Item, long Size, int Color, Tile[]? Children = null);
record Request(Entry Scope, bool Flat, string Search, string? Filter, Order Order, Order TypeOrder,
    HashSet<Entry> Expanded, bool FileMap, bool Complete,int Detail=0);
record ViewData(Request Request, RowList Rows, Kind[] Types, Tile[] Tiles, long Total, long Visible, int Files)
{
    public long Mapped { get; } = Tiles.Sum(t=>t.Size);
    const int TileBudget = 65536;

    public static ViewData Build(Request q, CancellationToken token, ViewData? previous = null)
    {
        var lookup = new Dictionary<string,Kind>();
        long total = 0, visible = 0;
        int files = 0;
        RowList rows;
        Kind[] types;
        Tile[] tiles;
        bool flat = q.Flat || q.Filter != null || q.Search.Length > 0;
        bool fileMap = q.FileMap || q.Filter != null || q.Search.Length > 0;
        var last = previous?.Request;
        bool sameScope = q.Complete && last?.Complete == true && q.Scope == last.Scope && q.Search == last.Search;
        bool sameFilter = sameScope && last!.Filter == q.Filter;
        bool sameRows = sameFilter && q.Flat == last!.Flat && q.Order == last.Order && q.Expanded.SetEquals(last.Expanded);
        bool sameMap = sameFilter && q.Detail==last!.Detail && q.FileMap == last!.FileMap;
        var found = flat && !sameRows ? new List<RowKey>(q.Filter==null && q.Search.Length==0 ? q.Scope.Files : 0) : null;
        bool indexed = q.Search.Length==0 && q.Scope.Index!=null;
        var largest = new PriorityQueue<RowKey,long>();
        if (found != null || (fileMap && !sameMap) || (!sameFilter && (!indexed || q.Filter!=null)))
        {
            foreach (var item in q.Scope.FileKeys(token))
            {
                if (q.Search.Length > 0 && !item.Name.Contains(q.Search, StringComparison.OrdinalIgnoreCase)) continue;
                var ext = item.Extension!;
                if (!sameScope && !indexed)
                {
                    if (!lookup.TryGetValue(ext, out var kind)) lookup.Add(ext, kind = new Kind(ext));
                    kind.Size += item.Size;
                    kind.Files++;
                    total += item.Size;
                }
                if (q.Filter != null && ext != q.Filter) continue;
                visible += item.Size;
                files++;
                found?.Add(item);
                if (fileMap && !sameMap && item.Size > 0)
                {
                    if (largest.Count < TileBudget) largest.Enqueue(item, item.Size);
                    else if (largest.TryPeek(out _, out long min) && item.Size > min) largest.DequeueEnqueue(item, item.Size);
                }
            }
        }
        if (sameScope)
        {
            total = previous!.Total;
            types = previous.Types;
            if (sameFilter) { files = previous.Files; visible = previous.Visible; }
            else if (q.Filter == null) { files=types.Sum(t=>t.Files); visible=total; }
            if (fileMap && !sameMap) lookup = types.ToDictionary(t => t.Name);
        }
        else
        {
            var unsorted = indexed ? q.Scope.Index!.Totals() : lookup.Values.ToArray();
            types = unsorted.OrderByDescending(t => t.Size).ToArray();
            if (indexed)
            {
                total = types.Sum(t => t.Size);
                if (q.Filter == null) { visible = total; files = types.Sum(t=>t.Files); }
                if (fileMap) lookup = types.ToDictionary(t => t.Name);
            }
            for (int i = 0; i < types.Length; i++) types[i].Color = i;
        }
        var order = q.TypeOrder;
        if (sameScope ? order != last!.TypeOrder : order != new Order(Column.Size))
        {
            types = order.Key switch
            {
                Column.Name => types.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                Column.Files => types.OrderBy(t => t.Files).ToArray(),
                _ => types.OrderBy(t => t.Size).ToArray()
            };
            if (order.Desc) Array.Reverse(types);
        }
        if (sameMap) tiles = previous!.Tiles;
        else if (fileMap) tiles = largest.UnorderedItems.OrderByDescending(p => p.Priority)
            .Select(p => new Tile(p.Element.Resolve(), p.Priority, lookup[p.Element.Extension!].Color)).ToArray();
        else
        {
            long largestFolder=0;
            foreach(var dir in q.Scope.Children!) if(dir.IsFolder) largestFolder=Math.Max(largestFolder,dir.Size);
            // Roughly one MiB for a 200 GiB sibling. A leaf-only folder
            // has no larger sibling to obscure detail, so use its total.
            long cutoff=(largestFolder>0?largestFolder:q.Scope.Size)/204800;
            for(int step=0;step<q.Detail && cutoff>0;step++) cutoff/=10;
            tiles=FolderTiles(q.Scope,TileBudget << Math.Min(q.Detail,2),0,cutoff,token);
        }
        token.ThrowIfCancellationRequested();
        if (sameRows) rows = previous!.Rows;
        else if (flat)
        {
            var keys=found!.ToArray();
            found = null;
            Sort(keys, q.Order, token);
            rows=new(keys,keys.Length,visible,0);
        }
        else
        {
            var tree = new List<RowKey>();
            int fileCount=0,firstFile=-1;
            long fileBytes=0;
            void Append(Entry parent)
            {
                var children = parent.ChildKeys().ToArray();
                Sort(children, q.Order, token);
                foreach (var child in children)
                {
                    tree.Add(child);
                    if (child.Direct is {IsFolder:true} folder)
                    {
                        if(q.Expanded.Contains(folder)) Append(folder);
                    }
                    else
                    {
                        if(fileCount++==0) firstFile=tree.Count-1;
                        fileBytes+=child.Size;
                    }
                }
            }
            Append(q.Scope);
            rows = new(tree.ToArray(),fileCount,fileBytes,firstFile);
        }
        token.ThrowIfCancellationRequested();
        return new(q, rows, types, tiles, total, visible, files);
    }

    // Divide the work budget by byte weight. A large subtree keeps its share
    // through single-child directories, even when its files are many levels down.
    static Tile[] FolderTiles(Entry dir,double budget,int depth,long cutoff,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int limit=Math.Max(2,(int)Math.Ceiling(budget));
        var items=new List<(RowKey key,long bytes)>();
        long small=0, total=0;
        int checkedCount=0;
        foreach(var row in dir.ChildKeys())
        {
            if((++checkedCount&4095)==0) token.ThrowIfCancellationRequested();
            long size=row.Size;
            if(size<=0) continue;
            total+=size;
            if(size<cutoff) small+=size;
            else items.Add((row,size));
        }
        if(total==0) return [];
        items.Sort((a,b)=>b.bytes.CompareTo(a.bytes));
        // Preserve the area of every byte, including entries beyond the tile budget.
        for(int j=limit;j<items.Count;j++) small+=items[j].bytes;
        int n=Math.Min(limit,items.Count);
        var result=new Tile[n+(small>0?1:0)];
        void BuildTile(int i)
        {
            var (key,size)=items[i];
            var item=key.Resolve();
            double share=budget*size/total;
            var children=item.IsFolder && share>=3 && depth<64
                ? FolderTiles(item,share,depth+1,cutoff,token) : null;
            result[i]=new Tile(item,size,i,children);
        }
        // Only fan out the top level. Each branch owns its output slots.
        if(depth==0 && dir.Files>=100000 && n>1)
            Parallel.For(0,n,new ParallelOptions{CancellationToken=token},BuildTile);
        else for(int i=0;i<n;i++) BuildTile(i);
        if(small>0)
        {
            var group=new Entry("Smaller items",dir){Size=small,IsGroup=true};
            result[n]=new Tile(group,small,n);
        }
        return result;
    }

    // Snapshot numeric sort keys so a running scan never changes the comparator mid-sort.
    static void Sort(RowKey[] items, Order sort, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (items.Length < 2) return;
        int checks = 0;
        int Compare(RowKey a, RowKey b)
        {
            if ((++checks & 16383) == 0) token.ThrowIfCancellationRequested();
            return a.Name.CompareTo(b.Name,StringComparison.OrdinalIgnoreCase);
        }
        try
        {
            if (sort.Key == Column.Name) Array.Sort(items, Compare);
            else
            {
                var keys = new long[items.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    var e = items[i];
                    keys[i] = sort.Key switch
                    {
                        Column.Allocated => e.Allocated, Column.Items => (e.Direct?.Files??0)+(e.Direct?.Folders??0), Column.Files => e.Direct?.Files??0, Column.Folders => e.Direct?.Folders??0,
                        Column.Modified => e.Modified, _ => e.Size
                    };
                }
                Array.Sort(keys, items);
            }
            if (sort.Desc) Array.Reverse(items);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is OperationCanceledException)
        { throw new OperationCanceledException(token); }
    }

    public void Export(string path) => WriteCsv(path,Export);
    internal static void WriteCsv(string path,Action<TextWriter> write)
    {
        string destination=Path.GetFullPath(path);
        string temp=Path.Join(Path.GetDirectoryName(destination)!,Path.GetRandomFileName());
        var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        try
        {
            using(stream)
            using(var output=new StreamWriter(stream,new System.Text.UTF8Encoding(true)))
                write(output);
            File.Move(temp,destination,true);
        }
        finally { File.Delete(temp); }
    }
    internal void Export(TextWriter output)
    {
        output.WriteLine("Path,Type,Size (bytes),Allocated (bytes),Files,Folders,Modified (UTC)");
        for(int i=0;i<Rows.Length;i++)
        {
            var item=Rows.Key(i);
            var e=item.Direct;
            var name=(e?.FullPath??Path.Join(item.Parent!.FullPath,item.Name)).Replace("\"", "\"\"");
            var stamp = Format.Date(item.Modified, true);
            output.WriteLine($"\"{name}\",{(e?.IsFolder==true ? "Folder" : "File")},{item.Size},{item.Allocated},{e?.Files??0},{e?.Folders??0},{stamp}");
        }
    }
}

static class Format
{
    static readonly string[] Units = ["B","KB","MB","GB","TB","PB","EB"];
    public static string Size(long bytes)
    {
        int u = 0;
        double v = bytes;
        while (v >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        return v.ToString(u == 0 ? "N0" : "N1") + " " + Units[u];
    }
    public static string Date(long value, bool utc = false)
    {
        if (value <= 0 || value > 2650467743999999999L) return "";
        var date = DateTime.FromFileTimeUtc(value);
        return utc ? date.ToString("O") : date.ToLocalTime().ToString("MMM d, yyyy");
    }
    public static string Percent(double ratio) => ratio is >0 and <0.001 ? "<0.1%" : (ratio*100).ToString("0.#") + "%";
}
