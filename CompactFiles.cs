using System.Collections;
using System.IO;

namespace DiskScope;

// Immutable once published. A slot identifies one path, not one NTFS ID.
// Folder objects own linked chains of slots. Names never cross a slab boundary.
readonly record struct NameRef(int Offset,ushort Length);
sealed class CompactFiles
{
    internal struct Record
    {
        public Entry? Parent;
        public Kind Type;
        public long Id,Time,Size,Disk;
        public NameRef Name;
        public int Next;
    }
    const int Shift=14, Capacity=1<<Shift, TextShift=18, TextCapacity=1<<TextShift;
    readonly List<Record[]> pages=[];
    readonly List<char[]> names=[];
    readonly Dictionary<string,Kind> types=new(StringComparer.OrdinalIgnoreCase);
    int count,used=TextCapacity;
    internal ref Record At(int id)=>ref pages[id>>Shift][id&(Capacity-1)];
    public ReadOnlySpan<char> Name(NameRef key)=>names[key.Offset>>TextShift].AsSpan(key.Offset&(TextCapacity-1),key.Length);
    public NameRef CopyName(ReadOnlySpan<char> value)
    {
        if(value.IsEmpty || value.Length>255 || value.IndexOfAny('\\','/','\0')>=0 ||
            value.SequenceEqual(".") || value.SequenceEqual("..")) throw new InvalidDataException("Invalid MFT name");
        if(used+value.Length>TextCapacity) { names.Add(new char[TextCapacity]); used=0; }
        var key=new NameRef(checked((names.Count-1)*TextCapacity+used),(ushort)value.Length);
        value.CopyTo(names[^1].AsSpan(used));
        used+=value.Length;
        return key;
    }
    public int Add(Entry parent,NameRef name,long id,long time,long size,long disk)
    {
        var ext=Path.GetExtension(Name(name));
        if(ext.IsEmpty) ext="(none)";
        var keys=types.GetAlternateLookup<ReadOnlySpan<char>>();
        if(!keys.TryGetValue(ext,out var type)) keys[ext]=type=new Kind(ext.ToString().ToLowerInvariant());
        if((count&(Capacity-1))==0) pages.Add(new Record[Capacity]);
        At(count)=new Record{Parent=parent,Next=parent.FirstFile,Name=name,Id=id,Time=time,Size=Math.Max(0,size),Disk=disk,Type=type};
        parent.Size+=At(count).Size;
        parent.Allocated+=disk;
        parent.Files++;
        type.Files++;
        type.Size+=At(count).Size;
        parent.FirstFile=count;
        return count++;
    }
    // Metadata may arrive before its parent. Remove paths that turned out
    // to be unreachable (e.g. underneath a reparse point) from both indexes.
    public void Detach(Entry dir,CancellationToken token)
    {
        int visited=0;
        for(int id=dir.FirstFile;id>=0;)
        {
            if((++visited&4095)==0) token.ThrowIfCancellationRequested();
            ref var r=ref At(id);
            r.Parent=null;
            r.Type.Files--;
            r.Type.Size-=r.Size;
            id=r.Next;
        }
    }
    public void Retire(Entry file)
    {
        var parent=file.Parent!;
        ref var record=ref At(file.Slot);
        parent.LocalFiles--;
        record.Parent=null;
        record.Type.Files--;
        record.Type.Size-=record.Size;
    }
    public void UnlinkRetired(Entry parent)
    {
        ref int cursor=ref parent.FirstFile;
        while(cursor>=0)
        {
            ref var record=ref At(cursor);
            if(record.Parent==null) cursor=record.Next;
            else cursor=ref record.Next;
        }
    }
    public Kind[] Totals()=>types.Values.Where(k=>k.Files>0).Select(k=>new Kind(k.Name){Files=k.Files,Size=k.Size}).ToArray();
    public IEnumerable<RowKey> All(CancellationToken token)
    {
        for(int i=0;i<count;i++)
        {
            if((i&4095)==0) token.ThrowIfCancellationRequested();
            if(At(i).Parent!=null) yield return new(this,i);
        }
    }
    public Entry Resolve(int index)
    {
        ref var r=ref At(index);
        return new Entry(new string(Name(r.Name)),r.Parent,r.Time)
        {FileId=r.Id,Extension=r.Type.Name,Size=r.Size,Allocated=r.Disk,Store=this,Slot=index};
    }
}

// Sort and filter cheap references. Resolve only rows requested by the UI.
readonly struct RowKey : IEquatable<RowKey>
{
    readonly object source;
    readonly int id;
    public RowKey(Entry e){source=e.Slot<0?e:e.Store!;id=e.Slot;}
    public bool Equals(RowKey other)=>ReferenceEquals(source,other.source) && id==other.id;
    public override bool Equals(object? obj)=>obj is RowKey key && Equals(key);
    public override int GetHashCode()=>HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(source),id);
    public override string ToString()=>Direct?.FullPath??Path.Join(Parent!.FullPath,Name);
    public RowKey(CompactFiles store,int index){source=store;id=index;}
    public Entry? Direct=>source as Entry;
    CompactFiles Store=>(CompactFiles)source;
    public Entry Resolve()=>id<0?(Entry)source:Store.Resolve(id);
    public ReadOnlySpan<char> Name=>id<0?((Entry)source).Name.AsSpan():Store.Name(Store.At(id).Name);
    public long Size=>id<0?((Entry)source).Size:Store.At(id).Size;
    public long Allocated=>id<0?((Entry)source).Allocated:Store.At(id).Disk;
    public void SetAllocated(long bytes)
    {
        if(id<0) ((Entry)source).Allocated=bytes;
        else Store.At(id).Disk=bytes;
    }
    public long Modified=>id<0?((Entry)source).Modified:Store.At(id).Time;
    public long FileId=>id<0?((Entry)source).FileId:Store.At(id).Id;
    public string? Extension=>id<0?((Entry)source).Extension:Store.At(id).Type.Name;
    public bool Matches(Entry item)=>id<0?source==item:source==item.Store && id==item.Slot;
    public Entry? Parent=>id<0?((Entry)source).Parent:Store.At(id).Parent;
}

sealed class RowList(RowKey[] keys,int fileCount,long fileBytes,int firstFile):IEnumerable<Entry>
{
    public int Length=>keys.Length;
    public int FileCount=>fileCount;
    public long FileBytes=>fileBytes;
    public IEnumerable<RowKey> Files()
    {
        for(int i=firstFile;i>=0 && i<keys.Length;i++)
            if(keys[i].Direct?.IsFolder!=true) yield return keys[i];
    }
    public Entry this[int i]=>keys[i].Resolve();
    public RowKey Key(int i)=>keys[i];
    public int IndexOf(Entry item)=>Array.FindIndex(keys,k=>k.Matches(item));
    public IEnumerator<Entry> GetEnumerator(){foreach(var key in keys) yield return key.Resolve();}
    IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
}
