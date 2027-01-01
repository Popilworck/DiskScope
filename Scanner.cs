using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiscScope;

// Compact blocks make drive-wide searches sequential. A single writer at a time
// appends a directory. Readers snapshot the used lengths, never the whole index.
sealed class FileIndex
{
    public CompactFiles? Store;
    const int Capacity = 8192;
    readonly List<Entry[]> blocks = [];
    readonly Dictionary<string, Kind> types = new();
    int used = Capacity;
    public void Add(Entry[] entries)
    {
        lock (blocks)
        {
            foreach (var file in entries)
            {
                if (file.IsFolder) continue;
                if (used == Capacity) { blocks.Add(new Entry[Capacity]); used = 0; }
                blocks[^1][used++] = file;
                string ext = file.Extension!;
                if (!types.TryGetValue(ext, out var kind)) types.Add(ext, kind = new Kind(ext));
                kind.Size += file.Size;
                kind.Files++;
            }
        }
    }
    // Directory scans keep object references in blocks. Keep their slots
    // stable for other views and skip retired paths in subsequent searches.
    public void RemoveFiles(IEnumerable<RowKey> files)
    {
        HashSet<Entry> parents=[];
        lock(blocks)
        {
            foreach(var row in files)
            {
                var file=row.Resolve();
                parents.Add(file.Parent!);
                if(Store!=null) Store.Retire(file);
                else
                {
                    file.Retired=true;
                    var kind=types[file.Extension!];
                    kind.Size-=file.Size;
                    if(--kind.Files==0) types.Remove(kind.Name);
                }
            }
            foreach(var parent in parents)
                if(Store!=null) Store.UnlinkRetired(parent);
                else parent.Children=Array.FindAll(parent.Children!,e=>!e.Retired);
        }
    }
    public Kind[] Totals()
    {
        if(Store!=null) return Store.Totals();
        lock (blocks) return types.Values.Select(t=>new Kind(t.Name) { Size=t.Size, Files=t.Files }).ToArray();
    }
    public IEnumerable<Entry> Files(CancellationToken token)
    {
        if(Store!=null)
        {
            foreach(var row in Store.All(token)) yield return row.Resolve();
            yield break;
        }
        Entry[][] snapshot;
        int last;
        lock (blocks) { snapshot = blocks.ToArray(); last = used; }
        for (int i=0; i<snapshot.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var block=snapshot[i];
            int count=i==snapshot.Length-1 ? last : Capacity;
            for (int j=0; j<count; j++) if(!block[j].Retired) yield return block[j];
        }
    }
}

sealed class Entry(string name, Entry? parent, long modified = 0)
{
    public string Name {get; internal set;} = name;
    public Entry? Parent = parent;
    public long Modified {get; internal set;} = modified;
    public long Size, Allocated, FileId;
    public int Files, Folders, LinkCount;
    public string? Extension;
    public FileIndex? Index;
    public bool IsGroup, Retired;
    public bool Removed=>Slot<0?Retired:Store!.At(Slot).Parent==null;
    public CompactFiles? Store;
    public int FirstFile=-1,LocalFiles,Slot=-1;
    public int ChildCount=>(Children?.Length??0)+LocalFiles;
    public override bool Equals(object? obj)=>ReferenceEquals(this,obj) ||
        Slot>=0 && obj is Entry e && e.Store==Store && e.Slot==Slot;
    public override int GetHashCode()=>Slot<0?base.GetHashCode():HashCode.Combine(Store,Slot);

    public IEnumerable<RowKey> ChildKeys()
    {
        foreach(var e in Children!) yield return new(e);
        for(int id=FirstFile;id>=0;id=Store!.At(id).Next) yield return new(Store!,id);
    }
    public IEnumerable<RowKey> FileKeys(CancellationToken token)
    {
        if(Index?.Store is {} store)
        {
            foreach(var key in store.All(token)) yield return key;
            yield break;
        }
        if(Store==null)
        {
            foreach(var e in WalkFiles(token)) yield return new(e);
            yield break;
        }
        var pending=new Stack<Entry>();
        pending.Push(this);
        while(pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            foreach(var e in folder.Children!) pending.Push(e);
            for(int id=folder.FirstFile;id>=0;id=Store.At(id).Next)
            {
                if((id&4095)==0) token.ThrowIfCancellationRequested();
                yield return new(Store,id);
            }
        }
    }
    // Publish each directory in one step so readers never walk a changing list.
    public volatile Entry[]? Children;
    public bool IsFolder => Children != null;
    public string FullPath
    {
        get
        {
            if (Parent==null) return Name;
            int length=Name.Length;
            for (var n=Parent; n!=null; n=n.Parent)
                length+=n.Name.Length+(Path.EndsInDirectorySeparator(n.Name)?0:1);
            return string.Create(length,this,static (span,item)=>{
                for (Entry? n=item;n!=null;n=n.Parent)
                {
                    if (n!=item && !Path.EndsInDirectorySeparator(n.Name))
                    {
                        span[^1]='\\';
                        span=span[..^1];
                    }
                    n.Name.CopyTo(span[^n.Name.Length..]);
                    span=span[..^n.Name.Length];
                }
            });
        }
    }
    public IEnumerable<Entry> WalkFiles(CancellationToken token)
    {
        if(Store!=null){
            foreach(var key in FileKeys(token)) yield return key.Resolve();
            yield break;
        }
        if (Index != null)
        {
            foreach (var file in Index.Files(token)) yield return file;
            yield break;
        }
        var pending = new Stack<Entry>();
        pending.Push(this);
        int count = 0;
        while (pending.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            foreach (var child in dir.Children!)
            {
                if ((++count & 4095) == 0) token.ThrowIfCancellationRequested();
                if (child.IsFolder) pending.Push(child);
                else yield return child;
            }
        }
    }
}

sealed class Scan(string path, bool forceFull=false, string? testCache=null, bool allowMft=false)
{
    public readonly Entry Root = new(path, null) { Children = [], Index = new() };
    public readonly Stopwatch Clock = new();
    public readonly CancellationTokenSource Stop = new();
    public volatile bool Done;
    public int Skipped, Links, Estimated, Duplicates;
    public string? Error;
    public string Current = path;
    readonly BlockingCollection<Entry> queue = new();
    int outstanding = 1;
    public int Reused;
    public volatile string? MftStatus;
    public string? MftFallback;
    public bool UsedMft;
    public readonly MftScan.Timings MftTimes=new();
    public long LoadedMs, WalkMs;
    public volatile bool Loading;
    public Task Saving=Task.CompletedTask;
    public TaskCompletionSource? FirstView;
    public string? CacheNote;
    DriveIndex? cache;
    public async Task Run(int workers = 0)
    {
        Clock.Start();
        try
        {
            Stop.Token.ThrowIfCancellationRequested();
            Loading=true;
            cache=DriveIndex.Open(Root.Name,forceFull,testCache,Stop.Token);
            Loading=false;
            LoadedMs=Clock.ElapsedMilliseconds;
            MftScan.LinkAccounting? accounting=null;
            if(allowMft && testCache==null && cache?.HasRecords!=true && MftScan.Supported(Root.Name))
            {
                try
                {
                    accounting=new();
                    var tree=await MftScan.Read(Root.Name,Stop.Token,message=>MftStatus=message,Clock,MftTimes,accounting).ConfigureAwait(false);
                    Stop.Token.ThrowIfCancellationRequested();
                    foreach(var child in tree.Children!) child.Parent=Root;
                    Root.Store=tree.Store;
                    Root.FirstFile=tree.FirstFile;
                    Root.LocalFiles=tree.LocalFiles;
                    for(int id=Root.FirstFile;id>=0;id=Root.Store!.At(id).Next) Root.Store!.At(id).Parent=Root;
                    Root.Index=tree.Index;
                    Root.Size=tree.Size;
                    Root.Allocated=tree.Allocated;
                    Root.Files=tree.Files;
                    Root.Folders=tree.Folders;
                    Links=tree.LinkCount;
                    Root.Children=tree.Children;
                    UsedMft=true;
                }
                catch(Exception e)
                {
                    Stop.Token.ThrowIfCancellationRequested();
                    MftFallback=e is System.ComponentModel.Win32Exception {NativeErrorCode:1223}
                        ? "Administrator approval declined" : e.Message;
                }
                finally { MftStatus=null; }
            }
            if(!UsedMft)
            {
                if(workers==0) workers=cache?.HasRecords==true ? Math.Clamp(Environment.ProcessorCount/2,4,12) : 6;
                queue.Add(Root);
                await Task.WhenAll(Enumerable.Range(0, workers).Select(_ =>
                    Task.Factory.StartNew(Worker, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)))
                    .ConfigureAwait(false);
            }
            WalkMs=Clock.ElapsedMilliseconds;
            bool save=cache!=null && cache.ShouldWrite && Error==null && !Stop.IsCancellationRequested && Estimated==0;
            cache?.Release();
            var duplicateSizes=save ? new Dictionary<long,long>() : null;
            if(UsedMft)
            {
                Duplicates=accounting!.Duplicates;
                duplicateSizes=accounting.Sizes;
            }
            else
            {
                // Assign hard-linked storage once. Keep the logical size on every path.
                // Directory records for other names can lag after a resize.
                // Prefer the most recently modified link, independent of worker order.
                var owners = new Dictionary<long,Entry>(Math.Min(4_000_000, Root.Files));
                foreach (var file in Root.Index!.Files(CancellationToken.None))
                {
                    long id=file.FileId;
                    if(id==0 || owners.TryAdd(id,file)) continue;
                    var retained=owners[id];
                    if(file.Allocated==0 && retained.Allocated==0) continue;
                    var duplicate=file;
                    if(file.Modified>retained.Modified ||
                        (file.Modified==retained.Modified && file.Allocated>retained.Allocated))
                    {
                        duplicate=retained;
                        owners[id]=retained=file;
                    }
                    Duplicates++;
                    long bytes=duplicate.Allocated;
                    if(duplicateSizes!=null) duplicateSizes[id]=retained.Allocated;
                    duplicate.Allocated=0;
                    for(var p=duplicate.Parent;p!=null;p=p.Parent) Interlocked.Add(ref p.Allocated,-bytes);
                }
            }
            if (save) Saving=Task.Run(async ()=>{
                try
                {
                    // Do not saturate the CPU with compression while WPF
                    // builds the first view. Minimized windows may never paint.
                    if(UsedMft && FirstView!=null)
                        await Task.WhenAny(FirstView.Task,Task.Delay(1200,Stop.Token));
                    Stop.Token.ThrowIfCancellationRequested();
                    cache!.Save(Root,duplicateSizes!,Stop.Token);
                    CacheNote="Index saved";
                }
                catch (OperationCanceledException) { }
                catch (Exception e) { CacheNote="Index not saved: "+e.Message; }
            });
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
        catch (Exception ex) { Error = ex.Message; }
        finally { Loading=false; Clock.Stop(); queue.Dispose(); Done = true; }
    }

    // Find survivors of all deleted hard links in one pass over the snapshot.
    public Dictionary<long,RowKey> OtherLinks(FileActions.DeleteResult result)
    {
        Dictionary<long,RowKey> other=[];
        if(Duplicates==0 || result.Linked.Count==0) return other;
        var removed=result.Deleted.ToHashSet();
        foreach(var row in Root.FileKeys(Stop.Token))
            if(result.Linked.Contains(row.FileId) && !removed.Contains(row))
            {
                other.TryAdd(row.FileId,row);
                if(other.Count==result.Linked.Count) break;
            }
        return other;
    }

    public void ForgetFiles(FileActions.DeleteResult result,Dictionary<long,RowKey> other)
    {
        var lastLinks=new HashSet<long>();
        foreach(var file in result.Deleted)
        {
            for(var p=file.Parent;p!=null;p=p.Parent)
            {
                p.Files--;
                p.Size-=file.Size;
                p.Allocated-=file.Allocated;
            }
            if(!result.Linked.Contains(file.FileId)) continue;
            if(other.TryGetValue(file.FileId,out var link))
            {
                if(file.Allocated>0)
                {
                    link.SetAllocated(file.Allocated);
                    for(var p=link.Parent;p!=null;p=p.Parent) p.Allocated+=file.Allocated;
                }
            }
            else if(lastLinks.Add(file.FileId)) continue;
            Duplicates=Math.Max(0,Duplicates-1);
        }
        Root.Index!.RemoveFiles(result.Deleted);
    }

    void Worker()
    {
        try
        {
            // LongRunning gives these workers dedicated threads. Leave priority to input and rendering.
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            var buffer = new byte[64 * 1024];
            var extensions = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var dir in queue.GetConsumingEnumerable(Stop.Token))
            {
                Stop.Token.ThrowIfCancellationRequested();
                var items = new List<Entry>();
                long size = 0, allocated = 0;
                int folders = 0, links = 0;

                void Add(string name, FileAttributes attributes, long modified, long length, long disk, long id)
                {
                    if ((attributes & FileAttributes.ReparsePoint) != 0) { links++; return; }
                    var child = new Entry(name, dir, modified) {FileId=id};
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        child.Children = [];
                        folders++;
                    }
                    else
                    {
                        var ext = Path.GetExtension(name.AsSpan());
                        if (ext.Length == 0) ext = "(none)";
                        if (!extensions.TryGetValue(ext, out var canonical))
                            extensions[ext] = canonical = ext.ToString().ToLowerInvariant();
                        child.Extension = canonical;
                        size += child.Size = length;
                        allocated += child.Allocated = disk;
                    }
                    items.Add(child);
                }

                try
                {
                    if(cache!=null && cache.TryRead(dir,Add,out links))
                    {
                        Interlocked.Increment(ref Reused);
                    }
                    else
                    {
                        var fullPath=dir.FullPath;
                        Current=fullPath;
                        if (!ReadNative(fullPath, buffer, Add, Stop.Token))
                        {
                            Interlocked.Increment(ref Estimated);
                            foreach (var info in new DirectoryInfo(fullPath).EnumerateFileSystemInfos())
                            {
                                Stop.Token.ThrowIfCancellationRequested();
                                long length = info is FileInfo f ? f.Length : 0;
                                Add(info.Name, info.Attributes, info.LastWriteTimeUtc.ToFileTimeUtc(), length, length, 0);
                            }
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                {
                    Interlocked.Increment(ref Skipped);
                    dir.FileId=0;
                    if (dir == Root) Error = e.Message;
                }
                dir.LinkCount=links;
                if(links!=0) Interlocked.Add(ref Links, links);
                dir.Children = items.ToArray();
                if (items.Count > folders) Root.Index!.Add(dir.Children);
                for (Entry? p = dir; p != null; p = p.Parent)
                {
                    Interlocked.Add(ref p.Size, size);
                    Interlocked.Add(ref p.Allocated, allocated);
                    Interlocked.Add(ref p.Files, items.Count - folders);
                    Interlocked.Add(ref p.Folders, folders);
                }
                if (folders > 0)
                {
                    Interlocked.Add(ref outstanding, folders);
                    foreach (var child in items) if (child.IsFolder) queue.Add(child);
                }
                if (Interlocked.Decrement(ref outstanding) == 0) queue.CompleteAdding();
            }
        }
        catch (OperationCanceledException) when (Stop.IsCancellationRequested) { }
        catch { Stop.Cancel(); throw; }
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, byte* buffer, int size);

    static unsafe bool ReadNative(string path, byte[] buffer,
        Action<string,FileAttributes,long,long,long,long> add, CancellationToken cancel)
    {
        string native = path.StartsWith(@"\\?\") ? path :
            path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        const uint backupSemantics = 0x02000000, openReparsePoint = 0x00200000;
        using var h = CreateFileW(native, 1, 7, 0, 3, backupSemantics | openReparsePoint, 0);
        if (h.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        bool first = true;
        fixed (byte* start = buffer)
        {
            while (true)
            {
                cancel.ThrowIfCancellationRequested();
                if (!GetFileInformationByHandleEx(h, 10, start, buffer.Length))
                {
                    int code = Marshal.GetLastWin32Error();
                    if (code == 18) return true;
                    if (first && code is 1 or 50 or 87 or 120) return false;
                    throw new System.ComponentModel.Win32Exception(code);
                }
                first = false;
                int offset = 0;
                while (true)
                {
                    // FILE_ID_BOTH_DIR_INFO on x64. Validate variable offsets before reading.
                    if ((uint)offset > buffer.Length - 104) throw new IOException("Invalid directory record");
                    var p = start + offset;
                    int next = *(int*)p, bytes = *(int*)(p+60);
                    if (bytes < 0 || bytes > buffer.Length - offset - 104 || (bytes & 1) != 0)
                        throw new IOException("Invalid directory name");
                    var name = new ReadOnlySpan<char>(p+104, bytes/2);
                    if (!name.SequenceEqual(".") && !name.SequenceEqual(".."))
                        add(name.ToString(), (FileAttributes)(*(uint*)(p+56)), *(long*)(p+24),
                            *(long*)(p+40), *(long*)(p+48), *(long*)(p+96));
                    if (next == 0) break;
                    if (next < 104 + bytes || next > buffer.Length - offset) throw new IOException("Invalid directory offset");
                    offset += next;
                }
            }
        }
    }
}
