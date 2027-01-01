using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiscScope;

static class MftScan
{
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);
    const int Buffer=1024*1024;
    internal static string HelperPath=>Path.Join(AppContext.BaseDirectory,"DiscScope.Mft.exe");

    public static bool Supported(string path)
    {
        try
        {
            if(path.Length!=3 || path!=Path.GetPathRoot(path) || !char.IsAsciiLetter(path[0])) return false;
            var d=new DriveInfo(path);
            return d.DriveType==DriveType.Fixed && d.DriveFormat=="NTFS";
        }
        catch(IOException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }
    internal sealed class LinkAccounting
    {
        public int Duplicates;
        public readonly Dictionary<long,long> Sizes=new();
        // Each live base record contributes at most one allocation. Its other
        // names have identical metadata. Track record numbers in a compact bitmap.
        uint[] seen=[];
        public void Initialize(int count)=>seen=new uint[((long)count+31)/32];
        public long Count(long id,long disk)
        {
            if(disk==0) return 0;
            int n=checked((int)(id&Mask));
            uint bit=1u<<(n&31);
            ref uint word=ref seen[n>>5];
            if((word&bit)==0) {word|=bit;return disk;}
            Sizes[id]=disk;
            Duplicates++;
            return 0;
        }
    }

    internal sealed class Timings
    {
        public long Connected,Decoded,Built,Bytes,ReadMs,ParseMs,SendMs;
        public int Depth;
        public TimeSpan Approval,Diagnostics;
        public static Action<string>? ProfileLog;
        public static bool Tune;
        public override string ToString()=>
            $"Helper startup {Connected} ms, read and decode {Decoded-Connected} ms, tree {Built-Decoded} ms. "+
            $"{Bytes/1048576:N0} MiB, {Depth} workers, cumulative reads {ReadMs} ms, parsing {ParseMs} ms, pipe writes {SendMs} ms.";
    }

    public static async Task<Entry> Read(string path,CancellationToken token,Action<string> status,Stopwatch clock,Timings times,LinkAccounting links)
    {
        string nonce=Guid.NewGuid().ToString("N");
        using var pipe=new NamedPipeServerStream("DiscScope-"+nonce,PipeDirection.In,1,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,Buffer,0);
        var launch=new ProcessStartInfo(HelperPath){
            Arguments=$"{char.ToUpperInvariant(path[0])} {nonce} {Environment.ProcessId}"+(Timings.Tune?" --tune":Timings.ProfileLog!=null?" --profile":""),
            WorkingDirectory=AppContext.BaseDirectory,UseShellExecute=true,Verb="runas",WindowStyle=ProcessWindowStyle.Hidden
        };
        status("Waiting for Windows approval");
        token.ThrowIfCancellationRequested();
        Process StartReader()
        {
            var approval=Stopwatch.StartNew();
            clock.Stop(); // Exclude time spent on the secure desktop approving the prompt.
            try { return Process.Start(launch)??throw new IOException("Could not start the MFT reader"); }
            finally { times.Approval=approval.Elapsed;clock.Start(); }
        }
        using var child=StartReader();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var connect=pipe.WaitForConnectionAsync(timeout.Token);
        if(await Task.WhenAny(connect,child.WaitForExitAsync(token))!=connect && !pipe.IsConnected)
            throw new IOException("MFT reader exited before connecting");
        await connect.ConfigureAwait(false);
        if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out uint pid) || pid!=child.Id)
            throw new IOException("Unexpected MFT reader");
        using var cancel=token.Register(pipe.Dispose);
        using var input=new BinaryReader(new BufferedStream(pipe,Buffer));
        status("Reading NTFS file table");
        times.Connected=clock.ElapsedMilliseconds;
        if(Timings.ProfileLog is {} log)
        {
            var timer=Stopwatch.StartNew();
            var scratch=new byte[Buffer];
            if(Timings.Tune)
            {
                log($"extents={input.ReadInt64()} valid={input.ReadInt64()} record={input.ReadInt64()} bitmapBytes={input.ReadInt64()} allocatedRecords={input.ReadInt64()}");
                for(int i=0;i<8;i++)
                {
                    status($"Testing MFT reads {i+1}/8");
                    long workers=input.ReadInt64();
                    if(workers==-1) throw new IOException(input.ReadString());
                    log($"workers={workers} MiB={input.ReadInt64()} gapKiB={input.ReadInt64()} readMiB={input.ReadInt64()/Buffer} jobs={input.ReadInt64()} ms={input.ReadInt64()}");
                }
            }
            else for(int i=0;i<14;i++)
            {
                status($"Profiling MFT reads {i+1}/14");
                if(i==9)
                {
                    int len;
                    while((len=input.ReadInt32())!=0)
                    {
                        if(len<0 || len>32*Buffer) throw new InvalidDataException("Bad profile frame");
                        while(len>0) { int take=Math.Min(scratch.Length,len); input.BaseStream.ReadExactly(scratch.AsSpan(0,take)); len-=take; }
                    }
                }
                long workers=input.ReadInt64();
                if(workers==-1) throw new IOException(input.ReadString());
                log($"{(i>=10?(i==13?"sparse":"overlapped"):i==9?"pipe":i==8?"parse":"read")} workers={workers} MiB={input.ReadInt64()/Buffer} ms={input.ReadInt64()}");
            }
            times.Diagnostics=timer.Elapsed;
        }
        var result=Decode(input,path,token,status,()=>{
            times.Bytes=input.ReadInt64();
            links.Initialize(input.ReadInt32());
            times.Depth=input.ReadInt32();
            times.ReadMs=input.ReadInt64();
            times.ParseMs=input.ReadInt64();
            times.SendMs=input.ReadInt64();
            times.Decoded=clock.ElapsedMilliseconds-(long)times.Diagnostics.TotalMilliseconds;
        },links);
        times.Built=clock.ElapsedMilliseconds-(long)times.Diagnostics.TotalMilliseconds;
        await child.WaitForExitAsync(token).ConfigureAwait(false);
        if(child.ExitCode!=0) throw new IOException($"MFT reader stopped ({child.ExitCode})");
        return result;
    }

    sealed class Folder(long id)
    {
        public readonly Entry Node=new("",null){FileId=id,Children=[]};
        public List<Folder>? Folders;
        public List<int>? Shared;
        public bool Attached;
    }

    sealed class Extra
    {
        public readonly List<(long parent,NameRef name)> Names=[];
        public byte Flags;
        public long Time,Size,Disk;
        public bool HasBase;
    }
    const long Mask=0x0000FFFFFFFFFFFF;
    static long Parent(long id)=>(id&Mask)==5 ? 5 : id;

    // Decode into a private tree. An interrupted reader can never leak a partial
    // tree to the UI, the fallback walker or the incremental drive index.
    internal static Entry Decode(BinaryReader input,string path,CancellationToken token,Action<string> status,Action? endOfStream=null,LinkAccounting? links=null)
    {
        token.ThrowIfCancellationRequested();
        var folders=new Dictionary<long,Folder>();
        var extra=new Dictionary<long,Extra>();
        var store=new CompactFiles();
        // MFT record order is unrelated to directory order. Placeholders let
        // us link files and accumulate their totals while the disk is busy.
        Folder Get(long id)
        {
            if(!folders.TryGetValue(id,out var folder)) folders.Add(id,folder=new Folder(id));
            return folder;
        }
        void Add(long parent,NameRef name,long id,byte flags,long time,long size,long allocated,bool shared)
        {
            var folder=Get(Parent(parent));
            var dir=folder.Node;
            if((flags&4)!=0){dir.LinkCount++;return;}
            if((flags&1)!=0)
            {
                var child=Get(id);
                if(child.Node.Parent!=null) throw new InvalidDataException("Duplicate directory reference");
                child.Node.Name=new string(store.Name(name));
                child.Node.Modified=time;
                child.Node.Parent=dir;
                (folder.Folders??=[]).Add(child);
            }
            else
            {
                int slot=store.Add(dir,name,id,time,size,allocated);
                if(shared && allocated>0) (folder.Shared??=[]).Add(slot);
            }
        }

        var names=new List<(long parent,NameRef name)>();
        Span<byte> nameBytes=stackalloc byte[510];
        int records=0;
        while(true)
        {
            long id=input.ReadInt64();
            if(id==0) break;
            if(id==-1) throw new IOException(input.ReadString());
            if((++records&65535)==0)
            {
                token.ThrowIfCancellationRequested();
                status($"Reading MFT   ·   {records:N0} records");
            }
            names.Clear();
            for(int n=input.ReadByte();n>0;n=input.ReadByte())
            {
                long parent=input.ReadInt64();
                var bytes=nameBytes[..(n*2)];
                input.BaseStream.ReadExactly(bytes);
                names.Add((parent,store.CopyName(MemoryMarshal.Cast<byte,char>(bytes))));
            }
            byte flags=input.ReadByte();
            long time=input.ReadInt64(),size=input.ReadInt64(),disk=input.ReadInt64();
            if((flags&10)!=0)
            {
                if(!extra.TryGetValue(id,out var info)) extra.Add(id,info=new Extra());
                if((flags&2)==0) info.HasBase=true;
                info.Flags|=flags;
                if(time!=0) info.Time=time;
                if(size>=0) {info.Size=size;info.Disk=disk;}
                info.Names.AddRange(names);
            }
            else foreach(var link in names) Add(link.parent,link.name,id,flags,time,size,disk,names.Count>1);
        }
        endOfStream?.Invoke();
        token.ThrowIfCancellationRequested();
        int joined=0;
        foreach(var (id,info) in extra)
        {
            if((++joined&4095)==0) token.ThrowIfCancellationRequested();
            if(info.HasBase)
                foreach(var link in info.Names) Add(link.parent,link.name,id,info.Flags,info.Time,info.Size,info.Disk,info.Names.Count>1);
        }

        status("Building folder totals");
        if(!folders.ContainsKey(5) && records>0) throw new IOException("Missing NTFS root");
        var start=Get(5);
        var root=start.Node;
        root.Name=path;
        root.Index=new FileIndex{Store=store};
        var order=new List<Folder>(folders.Count){start};
        for(int i=0;i<order.Count;i++)
        {
            if((i&2047)==0) token.ThrowIfCancellationRequested();
            var folder=order[i];
            var dir=folder.Node;
            folder.Attached=true;
            dir.Store=store;
            dir.LocalFiles=dir.Files;
            if(i!=0) root.LinkCount+=dir.LinkCount;
            if(folder.Folders is {} children)
            {
                var nodes=new Entry[children.Count];
                for(int j=0;j<children.Count;j++) nodes[j]=children[j].Node;
                dir.Children=nodes;
                order.AddRange(children);
            }
            // All names of one file are emitted together after joining
            // attribute lists. Only multi-name records need allocation checks.
            if(links!=null && folder.Shared is {} shared)
                for(int j=shared.Count-1;j>=0;j--)
                {
                    ref var file=ref store.At(shared[j]);
                    if(links.Count(file.Id,file.Disk)!=0) continue;
                    dir.Allocated-=file.Disk;
                    file.Disk=0;
                }
        }
        if(order.Count!=folders.Count)
            foreach(var dir in folders.Values)
                if(!dir.Attached) store.Detach(dir.Node,token);
        for(int i=order.Count-1;i>0;i--)
        {
            var dir=order[i].Node;
            var parent=dir.Parent!;
            parent.Files+=dir.Files;
            parent.Folders+=dir.Folders+1;
            parent.Size+=dir.Size;
            parent.Allocated+=dir.Allocated;
        }
        return root;
    }
}
