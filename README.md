# DiscScope

**[Download DiscScope for Windows x64](https://github.com/Popilworck/DiskScope/releases/latest/download/DiscScope-win-x64.zip)** · [Release notes and SHA-256](https://github.com/Popilworck/DiskScope/releases/latest)

Extract the entire ZIP and run **DiscScope.exe**. Keep **DiscScope.Mft.exe** beside it. The portable build includes .NET and requires no installation. The executables are unsigned, so Windows may display an unknown publisher warning.

DiscScope starts a read-only scan of the system drive. Approve the administrator prompt for a fast NTFS scan or decline to scan normally. To start in a specific folder, drag it onto **DiscScope.exe** or pass the folder path as the first argument.

## Using the viewer

- DiscScope starts in dark mode. Use the sun or moon in the toolbar to switch themes.
- When a subfolder holds at least 75% of its parent’s size, the treemap joins their names on one line. Long paths end in an ellipsis. Double-click a visible path segment to explore it. Hover or select a tile to see its full path below the map.
- Size and Allocated values under 0.1% of the current total are dimmed. Tiny tiles use one muted dark gray with subtle single-pixel separators where space permits. Hover to highlight a tile or zoom into a folder to see its contents relative to that folder.
- Pick a drive from the dropdown or use **Ctrl+O** to choose a folder. **Stop** keeps partial results for directory scans and discards an incomplete MFT scan. **F5** rescans.
- In **Tree View**, click a plus sign to expand a folder or double-click its name to focus on it. Use the mouse side buttons or **Alt+Left** and **Alt+Right** to go back and forward. **Alt+Up** opens the parent.
- **File View** lists files recursively under the current location. **Ctrl+F** searches filenames by substring. Click a file type to filter, click it again to remove the filter, or press **Esc** to clear filters.
- Click a column header to sort. In the tree, share is relative to each parent folder. In the flat list, share is relative to the filtered total.
- The treemap uses logical sizes. Folder mode subdivides folders recursively, allocating more detail to larger branches. Each folder groups entries smaller than 1/204,800 of the largest visible top-level folder (1 MiB for 200 GiB), plus any entries beyond its tile budget. If there are only files, the current folder sets the scale. Double-click **Smaller items** to open the containing folder. Within the current folder, double-click again to lower the cutoff tenfold and increase the tile budget where possible. **Alt+Left** restores the previous level of detail. Groups retain their full size, and all paths remain available in File View, search and export. File mode shows up to 65,536 largest files colored by extension. The header reports coverage when smaller top-level entries are omitted. Hover for the path and size, select a tile to reveal its row, or double-click to explore.
- Drag a rectangle on the treemap to magnify that area, even across folders. The file list stays in the same folder. Press **Esc** or click **Fit** to see the whole map. Mouse Back and Forward revisit zoom levels. Double-click **Smaller items** to see individual files in a group.
- Double-click a file in the list or treemap to highlight it in OneCommander. You can also right-click and choose **Select in OneCommander**. Right-click for **Show in File Explorer** or to copy paths. **Options → File manager defaults** shows the registered Windows folder handler. DiscScope leaves Windows associations unchanged.
- **Ctrl+click** toggles files in the list or treemap. **Shift+click** selects a range in the list. **Ctrl+A** selects all files in the current list, excluding folders and collapsed contents. **Ctrl+C** copies selected paths.
- After the scan, press **Delete** to move selected files to the Recycle Bin. **Shift+Delete** permanently deletes them. Both show a confirmation with paths, file count and total size. **Esc** stops further work after the current file or Recycle Bin batch (up to 64 files) finishes. DiscScope checks for changes and uses your normal Windows account. Folders and grouped tiles cannot be deleted. Results update without a rescan. Recycled files still occupy disk space until removed from the Recycle Bin. Press **F5** after restoring a file.
- **Ctrl+E** exports the rows in the current listing to CSV after a scan stops or finishes. Expand folders first or use **File View** for a recursive file export. An existing CSV is replaced only after the new file has been written successfully.

## Scan behavior

On a fixed NTFS drive without a usable index, DiscScope requests Windows approval for a short-lived administrator helper. The Rust helper opens the volume read-only, reads and parses the Master File Table (MFT) in parallel, and sends live file and folder metadata to the C# app in record order. The reader checks the MFT allocation bitmap before skipping empty runs, rechecks skipped ranges for new records, and falls back to reading the whole table when allocation information is unavailable. Disk reads overlap parsing. The viewer builds folder links as records arrive, keeps filenames in shared buffers and creates individual file objects on demand. The main window continues under your normal account. Approving this scan can show names and sizes in protected folders, which can also appear in the index and exports. The helper exits after the read. The scan timer excludes the wait for Windows approval.

**Ctrl+F5** or **File → Full scan (MFT, administrator)** bypasses the index. You can also start with `DiscScope.exe --mft C:\`. If approval is declined or the MFT reader fails, DiscScope discards any partial MFT results and scans directories normally. Hover over the scan time to see the fallback reason. Choose **File → Full scan without elevation** to use the directory scanner directly. Folder scans and non-NTFS drives always use the directory scanner.

When Windows makes the change journal available, a full scan builds an incremental index. Leave the app open until “Saving index” clears. F5 and later launches reuse unchanged directories without requesting administrator access. Hover over the scan time to see how many were reused. Changed directories are read with your current permissions, so protected folders can have different totals after a rescan.

The per-drive index lives in `%LOCALAPPDATA%\DiscScope` (existing indexes in `%LOCALAPPDATA%\DiskScope` are reused in place) and contains compressed filesystem metadata, including names, sizes, file IDs, and timestamps. Its directory records are protected for the current Windows user with DPAPI. No file contents are indexed. To discard a saved index, close DiscScope and delete the corresponding .dsi file. It will be rebuilt on the next full drive scan.

The scanner checks the NTFS journal from the start of the saved scan and enumerates changed directories again. This includes directories containing another link to a modified file. If the journal is missing, has rolled over, or no longer matches the index, the scanner falls back to a full scan. Like a live directory walk, the result can miss edits that happen while scanning. Scan again after open writers have closed to see the latest sizes.

Both scanners skip reparse points. The directory scanner uses current permissions and reports unreadable directories. The MFT reader excludes NTFS system records, DOS aliases and named data streams. Hover the status details for counts. Cloud placeholders, protected folders, metadata, and concurrent changes can make totals differ from drive usage.

**Size** counts logical bytes for each path. **Allocated** uses directory records and counts shared file IDs once after enumeration, attributing the allocation to the first encountered path. If native enumeration is unsupported, the managed fallback estimates allocation from file sizes. Display units use powers of 1024.

Dedicated workers enumerate folders at below-normal priority. The UI draws visible rows only. Searches, sorting, file-type summaries and CSV writes run off the UI thread. Index memory grows with the number of entries.

## Build and verify

Build on Windows x64 with the .NET 9 SDK and stable Rust with Cargo. The .NET project builds and publishes the Rust helper alongside the WPF application.

Run `./Publish-Portable.ps1 -Version 0.1.0` in PowerShell to build and test `bin/DiscScope-win-x64.zip`. The release workflow uses the version from the Git tag.

For a smaller local build that requires the .NET 9 Desktop Runtime, use the following commands.

```powershell
cargo test --locked --manifest-path mft\Cargo.toml
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:EnableSingleFileAnalyzer=false -p:DebugType=None -o dist
Start-Process .\dist\DiscScope.exe -ArgumentList '--test check.log' -WindowStyle Hidden -Wait
Get-Content check.log
```

The check uses a temporary NTFS fixture and writes window previews and a dense treemap example next to the log. An optional third argument supplies a real directory for the scan, sort, scroll, search, and stop benchmark. Timer intervals measure dispatcher scheduling gaps, not frame rates or direct input latency.

To benchmark the Rust reader, append `C:\ --mft` to the test arguments. The full drive scan requires Windows approval and refreshes the index. The log separates the scan timer from time through final rendering, which includes the approval wait. Read and parse timings are summed across workers and overlap.

## Full-scan timing

From the project folder, run `.\Measure-FullScan.ps1` for five independent launches on C:. It saves the build hashes, individual logs, first result, median and mean in a new subfolder of `bin`. The fifth launch runs additional checks after timing stops. The script stops on an unsuccessful scan or index save.

For one measurement use the command below. Each measurement opens a maximized window, asks for normal Windows approval, bypasses index reuse and waits for the background index save before closing.

```powershell
Start-Process .\dist\DiscScope.exe -ArgumentList '--measure result.log C:\' -WindowStyle Maximized -Wait
Get-Content result.log
```

The interactive time starts when the application requests a scan. It includes the final tree, extension statistics and treemap rendering plus a programmatic tile hit test and the corresponding table selection repaint. The log reports wall time separately. It subtracts the Windows elevation and process launch call from interactive time, including any wait for approval. It includes helper initialization after that call. A fallback or nonzero directory reuse invalidates the measurement. The regular status bar reports the scanner time only.

Append `--verify` after the drive to check counts and time folder zoom, File View sorting, a filename search and CSV formatting after the scan. This diagnostic discards CSV output. The separate `--profile` and `--tune` modes repeat disk access for diagnostic comparisons. Exclude these modes from a five-run benchmark.
