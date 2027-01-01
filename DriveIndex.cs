using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DiscScope;

// A snapshot is usable only if the same NTFS journal still covers the entire
// interval from BEFORE its enumeration started. Unprivileged reads omit names,
// so matching uses file reference numbers, never paths or directory timestamps.
sealed class DriveIndex
{
    const int Chunk=4*1024*1024;
    readonly string file;
    readonly long journalId, start;
    readonly Dictionary<long,(byte[] data,int pos)> records=new();
    readonly HashSet<long> changed=new();
    readonly HashSet<long> parents=new();
    public bool HasRecords => records.Count>0;
    bool refresh;
    public bool ShouldWrite => !HasRecords || refresh || parents.Count>5000 || changed.Count>25000;
    public void Release() { records.Clear(); records.TrimExcess(); changed.Clear(); parents.Clear(); }

    DriveIndex(string file,long id,long start)
    {
        this.file=file; journalId=id; this.start=start;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern unsafe bool DeviceIoControl(SafeFileHandle handle,uint code,void* input,int length,
        byte* output,int capacity,out int written,IntPtr overlapped);

    [StructLayout(LayoutKind.Sequential)]
    struct Request
    {
        public long From;
        public uint Mask,Close;
        public long Timeout,Wait,Journal;
        public ushort Min,Max;
        public int Padding;
    }
    static unsafe (long id,long first,long next) Query(SafeFileHandle h)
    {
        byte* result=stackalloc byte[128];
        if (!DeviceIoControl(h,0x900f4,null,0,result,128,out int count,0) || count<56)
            throw new IOException("Journal unavailable");
        return (*(long*)result,*(long*)(result+8),*(long*)(result+16));
    }
    unsafe void ReadChanges(SafeFileHandle h,long since,CancellationToken token)
    {
        var req=new Request {From=since,Mask=uint.MaxValue,Journal=journalId,Min=2,Max=2};
        var buffer=new byte[256*1024];
        while (req.From<start)
        {
            token.ThrowIfCancellationRequested();
            fixed(byte* ptr=buffer)
            {
                // FSCTL_READ_UNPRIVILEGED_USN_JOURNAL, requesting USN_RECORD_V2.
                if (!DeviceIoControl(h,0x903ab,&req,sizeof(Request),ptr,buffer.Length,out int count,0) ||
                    count<8 || *(long*)ptr<=req.From) throw new IOException("Journal gap");
                for(int i=8;i<count;)
                {
                    byte* p=ptr+i;
                    if (count-i<60 || *(ushort*)(p+4)!=2) throw new IOException("Unsupported change record");
                    int len=*(int*)p;
                    if (len<60 || len>count-i) throw new IOException("Incomplete change record");
                    long id=*(long*)(p+8),parent=*(long*)(p+16);
                    if(id==0 || parent==0) throw new IOException("Missing change identifier");
                    changed.Add(id);
                    parents.Add(parent);
                    i+=len;
                }
                req.From=*(long*)ptr;
            }
        }
        var after=Query(h);
        if (after.id!=journalId || after.first>since || after.next<start)
            throw new IOException("Journal changed during scan");
    }

    public static DriveIndex? Open(string path,bool force,string? testCache,CancellationToken token)
    {
        try
        {
            var root=Path.GetPathRoot(path);
            if (root==null || root.Length!=3 || (testCache==null && root!=path)) return null;
            var volume=new DriveInfo(root);
            if(volume.DriveType!=DriveType.Fixed || volume.DriveFormat!="NTFS") return null;
            using var h=CreateFileW(root,0,7,0,3,0x02000000,0);
            if(h.IsInvalid) return null;
            var state=Query(h);
            if(state.id==0 || state.next<=0) return null;
            using var user=System.Security.Principal.WindowsIdentity.GetCurrent();
            bool admin=new System.Security.Principal.WindowsPrincipal(user)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            string local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string name=char.ToUpperInvariant(root[0])+(admin?"-admin":"")+".dsi";
            string file=testCache??Path.Join(local,"DiscScope",name);
            // Reuse indexes from before the rename without copying large files.
            if(testCache==null && !File.Exists(file))
            {
                string legacy=Path.Join(local,"DiskScope",name);
                if(File.Exists(legacy)) file=legacy;
            }
            var index=new DriveIndex(file,state.id,state.next);
            if(!force && File.Exists(file))
            {
                try { index.Load(h,state.first,token); }
                catch(OperationCanceledException){throw;}
                catch(Exception) { index=new DriveIndex(file,state.id,state.next); }
            }
            return index;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception){return null;}
    }

    // Each block contains length-prefixed directories. File IDs double as
    // invalidation keys for changes made via another name of a hard link.
    public bool TryRead(Entry dir,Action<string,FileAttributes,long,long,long,long> add,out int links)
    {
        links=0;
        if(dir.FileId==0 || !records.TryGetValue(dir.FileId,out var record)) return false;
        var (data,pos)=record;
        int count=BitConverter.ToInt32(data,pos);
        links=BitConverter.ToInt32(data,pos+4);
        pos+=8;
        for(int i=0;i<count;i++)
        {
            long id=BitConverter.ToInt64(data,pos),time=BitConverter.ToInt64(data,pos+8);
            long size=BitConverter.ToInt64(data,pos+16),disk=BitConverter.ToInt64(data,pos+24);
            int bytes=BitConverter.ToUInt16(data,pos+32);
            pos+=34;
            var name=new string(MemoryMarshal.Cast<byte,char>(data.AsSpan(pos,bytes)));
            add(name,size<0?FileAttributes.Directory:0,time,size,disk,id);
            pos+=bytes;
        }
        return true;
    }

    void Load(SafeFileHandle h,long first,CancellationToken token)
    {
        using var input=new BinaryReader(File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete));
        if(input.ReadInt32()!=0x44534931 || input.ReadInt64()!=journalId) return;
        long since=input.ReadInt64();
        if(since<first || since>start || since<=0) return;
        refresh=start-since>16*1024*1024;
        ReadChanges(h,since,token);
        int blocks=input.ReadInt32();
        if(blocks<1 || blocks>4096) throw new InvalidDataException();
        var opts=new ParallelOptions{MaxDegreeOfParallelism=4,CancellationToken=token};
        Parallel.For(0,blocks,opts,_=>{
            byte[] encrypted;
            lock(input)
            {
                int size=input.ReadInt32();
                if(size<1 || size>Chunk*3) throw new InvalidDataException();
                encrypted=input.ReadBytes(size);
            }
            var compressed=ProtectedData.Unprotect(encrypted,BitConverter.GetBytes(since),DataProtectionScope.CurrentUser);
            using var zip=new DeflateStream(new MemoryStream(compressed),CompressionMode.Decompress);
            byte[] data=GC.AllocateUninitializedArray<byte>(Chunk+65536);
            int length=zip.ReadAtLeast(data,data.Length,false);
            if(length==data.Length)
            {
                Array.Resize(ref data,Chunk*2);
                length+=zip.ReadAtLeast(data.AsSpan(length),data.Length-length,false);
            }
            if(length==0 || length==data.Length) throw new InvalidDataException();
            var table=new List<(long id,int pos)>();
            for(int pos=0;pos<length;)
            {
                long id=BitConverter.ToInt64(data,pos);
                int next=checked(pos+BitConverter.ToInt32(data,pos+8));
                int count=BitConverter.ToInt32(data,pos+12);
                if(next<pos+20 || next>length || count<0) throw new InvalidDataException();
                bool dirty=parents.Contains(id) || changed.Contains(id);
                int cursor=pos+20;
                for(int i=0;i<count;i++)
                {
                    if(!dirty && changed.Contains(BitConverter.ToInt64(data,cursor))) dirty=true;
                    cursor+=34+BitConverter.ToUInt16(data,cursor+32);
                    if(cursor>next) throw new InvalidDataException();
                }
                if(cursor!=next) throw new InvalidDataException();
                if(!dirty) table.Add((id,pos+12));
                pos=next;
            }
            lock(records) foreach(var entry in table) records.Add(entry.id,(data,entry.pos));
        });
        if(input.BaseStream.Position!=input.BaseStream.Length) throw new InvalidDataException();
    }

    IEnumerable<byte[]> Encode(Entry root,Dictionary<long,long> original,CancellationToken token)
    {
        using var block=new MemoryStream(Chunk);
        using var writer=new BinaryWriter(block);
        var stack=new Stack<Entry>();
        stack.Push(root);
        while(stack.TryPop(out var dir))
        {
            token.ThrowIfCancellationRequested();
            foreach(var e in dir.Children!) if(e.IsFolder) stack.Push(e);
            // The root, unreadable directories and huge individual directories
            // are always enumerated again. Nothing partial is persisted.
            if(dir.FileId==0 || dir.ChildCount>100000) continue;
            long offset=block.Position;
            writer.Write(dir.FileId);
            writer.Write(0);
            writer.Write(dir.ChildCount);
            writer.Write(dir.LinkCount);
            foreach(var e in dir.ChildKeys())
            {
                writer.Write(e.FileId);
                writer.Write(e.Modified);
                writer.Write(e.Direct?.IsFolder==true?-1:e.Size);
                writer.Write(e.Direct?.IsFolder==true?0:e.Allocated==0?original.GetValueOrDefault(e.FileId):e.Allocated);
                writer.Write(checked((ushort)(e.Name.Length*2)));
                writer.Write(MemoryMarshal.AsBytes(e.Name));
            }
            if(block.Position-offset>=Chunk)
            {
                block.SetLength(offset);
                continue;
            }
            BitConverter.TryWriteBytes(block.GetBuffer().AsSpan((int)offset+8),(int)(block.Position-offset));
            if(block.Position>=Chunk)
            {
                yield return block.ToArray();
                block.SetLength(0);
            }
        }
        if(block.Position>0) yield return block.ToArray();
    }

    public void Save(Entry root,Dictionary<long,long> original,CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var output=new BinaryWriter(File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)))
            {
                output.Write(0x44534931);
                output.Write(journalId);
                output.Write(start);
                output.Write(0);
                int blocks=0;
                var opts=new ParallelOptions{MaxDegreeOfParallelism=3,CancellationToken=token};
                var source=System.Collections.Concurrent.Partitioner.Create(Encode(root,original,token),
                    System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering);
                Parallel.ForEach(source,opts,raw=>{
                    using var compressed=new MemoryStream();
                    using(var zip=new DeflateStream(compressed,CompressionLevel.Fastest,true)) zip.Write(raw);
                    var bytes=ProtectedData.Protect(compressed.ToArray(),BitConverter.GetBytes(start),DataProtectionScope.CurrentUser);
                    lock(output){output.Write(bytes.Length);output.Write(bytes);blocks++;}
                });
                output.BaseStream.Position=20;
                output.Write(blocks);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temp,file,true);
        }
        finally { File.Delete(temp); }
    }
}
