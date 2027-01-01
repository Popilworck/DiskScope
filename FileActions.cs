using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiscScope;

static class FileActions
{
    // Read the effective folder open command without changing any associations.
    public static string FolderHandler()
    {
        try
        {
            foreach(string kind in new[]{"Directory","Folder"})
            {
                using var shell=Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(kind+@"\shell");
                string? verb=shell?.GetValue("") as string;
                if(string.IsNullOrWhiteSpace(verb) || verb.Equals("none",StringComparison.OrdinalIgnoreCase)) verb="open";
                using var command=shell?.OpenSubKey(verb+@"\command");
                if(command?.GetValue("") is not string value || string.IsNullOrWhiteSpace(value)) continue;
                string executable=value.TrimStart().TrimStart('"');
                int end=executable.IndexOf(".exe",StringComparison.OrdinalIgnoreCase);
                if(end>=0) executable=executable[..(end+4)];
                return Path.GetFileName(executable).Equals("explorer.exe",StringComparison.OrdinalIgnoreCase)?
                    $"File Explorer ({executable})":executable;
            }
        }
        catch(Exception ex) when(ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        return "Unknown";
    }

    public static ProcessStartInfo OneCommander(Entry item)
    {
        string folder=(item.IsFolder ? item : item.Parent!).FullPath;
        string[] roots=[
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Programs")
        ];
        var exe=roots.Select(dir=>Path.Join(dir,"OneCommander","OneCommander.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("OneCommander was not found. You can still use Show in File Explorer.");
        if(!Directory.Exists(folder)) throw new DirectoryNotFoundException("This folder is no longer available. Refresh the scan with F5.");
        if(!item.IsFolder)
        {
            string path=item.FullPath;
            if(!IsFile(item) || path.Contains('"') || !File.Exists(path))
                throw new FileNotFoundException("This file is no longer available. Refresh the scan with F5.");
            // OneCommander expects Explorer's /select,"path" syntax, including the comma.
            return new ProcessStartInfo(exe){UseShellExecute=false,Arguments=$"/select,\"{path}\""};
        }
        return new ProcessStartInfo(exe){UseShellExecute=false,ArgumentList={"-o",folder,"-newtab"}};
    }

    public static bool IsFile(Entry item) =>
        item is {IsFolder:false,IsGroup:false,Parent:not null} && !item.Removed;

    // Shell operations require an STA. Leave the UI dispatcher available
    // while Windows moves the item or reports an error.
    internal sealed class DeleteResult
    {
        public readonly List<RowKey> Deleted=[];
        public readonly HashSet<long> Linked=[];
        public int Failed;
        public string? FirstFailure;
        public void Success(RowKey key,bool linked)
        {
            if(linked && key.FileId!=0) Linked.Add(key.FileId);
            Deleted.Add(key);
        }
        public void Fail(RowKey key,Exception error)
        {
            Failed++;
            FirstFailure??=$"{key}\n{error.Message}";
        }
    }
    public static Task<DeleteResult> DeleteAsync(RowKey[] files,bool permanent,IntPtr owner,
        CancellationToken token,IProgress<int> progress)
    {
        var completion=new TaskCompletionSource<DeleteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>{
            try
            {
                var result=new DeleteResult();
                const int batchSize=64;
                for(int start=0;start<files.Length && !token.IsCancellationRequested;start+=batchSize)
                {
                    var batch=files.AsSpan(start,Math.Min(batchSize,files.Length-start));
                    if(permanent)
                    {
                        foreach(var key in batch)
                        {
                            if(token.IsCancellationRequested) break;
                            try
                            {
                                var file=key.Resolve();
                                result.Success(key,Validate(file,file.FullPath,true));
                            }
                            catch(Exception ex) { result.Fail(key,ex); }
                        }
                    }
                    else if(!RecycleBatch(batch,owner,token,result)) break;
                    progress.Report(result.Deleted.Count+result.Failed);
                }
                completion.SetResult(result);
            }
            catch(Exception ex) { completion.SetException(ex); }
        }){IsBackground=true,Name="DiscScope file operations"};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoByHandle
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written;
        public uint Volume,SizeHigh,SizeLow,Links,IdHigh,IdLow;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint mode,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfoByHandle info);

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle file,int infoClass,ref byte info,uint size);

    static bool Validate(Entry file,string path,bool permanent=false)
    {
        if(!IsFile(file) || !Path.IsPathFullyQualified(path) ||
            !Path.GetFullPath(path).Equals(path,StringComparison.Ordinal) ||
            path.Split('\\').Any(part=>part.EndsWith('.') || part.EndsWith(' ') ||
                part.Equals("$Recycle.Bin",StringComparison.OrdinalIgnoreCase)))
            throw new IOException("This item cannot be deleted.");
        using var h=CreateFileW(path,permanent?0x10000u:0u,7,0,3,0x00200000,0); // OPEN_EXISTING, OPEN_REPARSE_POINT
        if(h.IsInvalid || !GetFileInformationByHandle(h,out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long id=((long)info.IdHigh<<32)|info.IdLow;
        if(((FileAttributes)info.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint))!=0 ||
            (file.FileId!=0 && file.FileId!=id) || file.Size!=(((long)info.SizeHigh<<32)|info.SizeLow) ||
            file.Modified!=(((long)info.Written.dwHighDateTime<<32)|(uint)info.Written.dwLowDateTime))
            throw new IOException("The file has changed since the scan. Press F5 and check it again.");
        if(permanent)
        {
            // FileDispositionInfo on the exact handle checked above. Never reopen by path.
            byte delete=1;
            if(!SetFileInformationByHandle(h,4,ref delete,1))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        return info.Links>1;
    }

    // Bound each shell operation so cancellation can stop subsequent batches.
    // Only queue validated, individual paths. Never retry as a permanent delete.
    static bool RecycleBatch(ReadOnlySpan<RowKey> files,IntPtr owner,CancellationToken token,DeleteResult result)
    {
        var queued=new List<(RowKey Key,string Path,bool Linked)>(files.Length);
        IFileOperation? op=null;
        try
        {
            try
            {
                op=(IFileOperation)new FileOperation();
                const uint silent=4, noConfirm=0x10, noErrorUI=0x400, warnPermanent=0x4000,
                    recycleOnDelete=0x80000, addUndoRecord=0x20000000;
                op.SetOwnerWindow(owner);
                op.SetOperationFlags(silent|noConfirm|noErrorUI|warnPermanent|recycleOnDelete|addUndoRecord);
            }
            catch(Exception ex)
            {
                foreach(var key in files) result.Fail(key,ex);
                return false;
            }
            var iid=new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            foreach(var key in files)
            {
                if(token.IsCancellationRequested) return false;
                IntPtr item=0;
                try
                {
                    var file=key.Resolve();
                    string path=file.FullPath;
                    bool linked=Validate(file,path);
                    SHCreateItemFromParsingName(path,0,ref iid,out item);
                    op.DeleteItem(item,0);
                    queued.Add((key,path,linked));
                }
                catch(Exception ex) { result.Fail(key,ex); }
                finally { if(item!=0) Marshal.Release(item); }
            }
            if(token.IsCancellationRequested) return false;
            if(queued.Count==0) return true;

            bool aborted=false;
            Exception? error=null;
            try { op.PerformOperations(); }
            catch(Exception ex) { error=ex; }
            try { op.GetAnyOperationsAborted(out aborted); }
            catch(Exception ex) { error??=ex; aborted=true; }

            // Even a failed or cancelled batch can have moved some files.
            foreach(var (key,path,linked) in queued)
            {
                try { File.GetAttributes(path); }
                catch(FileNotFoundException) { result.Success(key,linked); continue; }
                catch(Exception ex) { result.Fail(key,ex); continue; }
                result.Fail(key,error??new IOException("Windows left the file in place. It may be in use."));
            }
            return !aborted;
        }
        finally { if(op!=null) Marshal.FinalReleaseComObject(op); }
    }

    [DllImport("shell32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,PreserveSig=false)]
    static extern void SHCreateItemFromParsingName(string path,IntPtr ctx,ref Guid iid,out IntPtr item);
    [ComImport,Guid("3AD05575-8857-4850-9277-11B85BDB8E09")]
    class FileOperation {}
    // Maintain the native IFileOperation vtable order, including unused slots.
    [ComImport,Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFileOperation
    {
        void Advise(); void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage(); void SetProgressDialog(); void SetProperties();
        void SetOwnerWindow(IntPtr hwnd);
        void ApplyPropertiesToItem(); void ApplyPropertiesToItems();
        void RenameItem(); void RenameItems(); void MoveItem(); void MoveItems();
        void CopyItem(); void CopyItems();
        void DeleteItem(IntPtr item,IntPtr sink);
        void DeleteItems(); void NewItem();
        void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
