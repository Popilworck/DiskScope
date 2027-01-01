using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace DiscScope;

static class MftChecks
{
    // Exercise the wire protocol independently from the Rust record parser.
    public static bool Verify(string output)
    {
        using var buffer=new MemoryStream();
        using var writer=new BinaryWriter(buffer);
        const long seq=1L<<48;
        void Packet(long id,long parent,string name,byte flags,long time,long size,long disk)
        {
            writer.Write(seq+id);
            writer.Write((byte)name.Length);
            writer.Write(seq+parent);
            writer.Write(Encoding.Unicode.GetBytes(name));
            writer.Write((byte)0);
            writer.Write(flags);
            writer.Write(time);
            writer.Write(size);
            writer.Write(disk);
        }
        Packet(16,5,"Games",1,0,-1,0);
        Packet(17,5,"link.dat",2,0,3100,4096);
        Packet(17,16,"test.DAT",8,123456,-1,0);
        Packet(18,16,"junction",5,0,-1,0);
        Packet(20,5,"small",0,0,7,0);
        Packet(21,5,"unreachable-junction",5,0,-1,0);
        Packet(22,21,"hidden.dat",0,0,999999,999999);
        writer.Write(0L);
        writer.Flush();
        buffer.Position=0;
        using var input=new BinaryReader(buffer);
        try
        {
            MftScan.Decode(input,@"C:\",new CancellationToken(true),_=>{});
            return false;
        }
        catch(OperationCanceledException) when(buffer.Position==0) { }
        var links=new MftScan.LinkAccounting();
        links.Initialize(23);
        var root=MftScan.Decode(input,@"C:\",CancellationToken.None,_=>{},links:links);
        var child=root.Children!.Single(e=>e.IsFolder);
        var entry=child.ChildKeys().Single().Resolve();
        var request=new Request(root,true,"",null,new Order(Column.Size),new Order(Column.Size),[],false,true);
        var all=ViewData.Build(request,default);
        var matches=ViewData.Build(request with {Search=".DAT"},default,all);
        matches.Export(output);
        var csv=File.ReadAllLines(output);
        bool valid=all.Rows.Length==3 && all.Types.Sum(k=>k.Files)==3 && all.Total==6207 &&
            matches.Rows.Length==2 && matches.Visible==6200 && matches.Rows.IndexOf(entry)>=0 &&
            !matches.Rows[0].Equals(matches.Rows[1]) && csv.Length==3 &&
            csv.Any(line=>line.Contains(@"""C:\Games\test.DAT"",File,3100,0,")) &&
            csv.Any(line=>line.Contains(@"""C:\link.dat"",File,3100,4096,")) &&
            root.Files==3 && root.Folders==1 && root.LinkCount==2 &&
            root.Size==6207 && root.Allocated==4096 && links.Duplicates==1 && links.Sizes[seq+17]==4096 && entry.FileId==seq+17 &&
            entry.FullPath==@"C:\Games\test.DAT" && entry.Modified==123456 && entry.Extension==".dat" &&
            root.Index!.Files(CancellationToken.None).Count(f=>f.FileId==entry.FileId)==2;
        root.Index!.RemoveFiles([new RowKey(entry)]);
        var remaining=ViewData.Build(request,default);
        return valid && entry.Removed && child.ChildCount==0 && remaining.Rows.Length==2 &&
            remaining.Types.Sum(k=>k.Files)==2 && remaining.Total==3107 &&
            remaining.Rows.All(f=>f.FullPath!=entry.FullPath);
    }

    public static Entry SmallFiles()
    {
        using var buffer=new MemoryStream();
        using var writer=new BinaryWriter(buffer);
        void Packet(long id,long parent,string name,long size=-1)
        {
            writer.Write(id);
            writer.Write((byte)name.Length);
            writer.Write(parent);
            writer.Write(Encoding.Unicode.GetBytes(name));
            writer.Write((byte)0);
            writer.Write((byte)(size<0 ? 1 : 0));
            writer.Write(0L);
            writer.Write(size);
            writer.Write(Math.Max(size,0));
        }
        Packet(16,5,"Large");
        Packet(17,16,"large.bin",200L<<30);
        Packet(18,5,"Small");
        for(int i=0;i<10000;i++) Packet(100+i,18,$"part{i}.bin",512*1024);
        Packet(19,5,"Tiny");
        Packet(20,19,"tiny.dat",200000);
        Packet(21,5,"small.dat",128000);
        writer.Write(0L);
        writer.Flush();
        buffer.Position=0;
        using var input=new BinaryReader(buffer);
        return MftScan.Decode(input,@"C:\",default,_=>{});
    }

    // Run the actual pipe exchange without elevation or access to a real disk.
    public static async Task<bool> CheckHelper()
    {
        string nonce=Guid.NewGuid().ToString("N");
        using var pipe=new NamedPipeServerStream("DiscScope-"+nonce,PipeDirection.In,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous);
        using var child=Process.Start(new ProcessStartInfo(MftScan.HelperPath){
            Arguments=$"! {nonce} {Environment.ProcessId}",UseShellExecute=false,CreateNoWindow=true
        })!;
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await pipe.WaitForConnectionAsync(timeout.Token);
        using var input=new BinaryReader(pipe);
        using var cancel=timeout.Token.Register(pipe.Dispose);
        bool valid=await Task.Run(()=>input.ReadInt64()==-1 && input.ReadString()=="Invalid drive");
        await child.WaitForExitAsync(timeout.Token);
        return valid && child.ExitCode==4;
    }
}
