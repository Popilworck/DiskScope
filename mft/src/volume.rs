use crate::record::*;
use std::{
    collections::{BTreeMap, HashSet},
    fs::{File, OpenOptions},
    io::{self, Error, Result, Write},
    os::windows::{
        fs::{FileExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    ptr,
    sync::{Mutex, mpsc::channel},
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::ERROR_IO_PENDING,
    Storage::FileSystem::{FILE_FLAG_NO_BUFFERING, FILE_FLAG_OVERLAPPED, GetDriveTypeW, ReadFile},
    System::IO::DeviceIoControl,
    System::IO::{GetOverlappedResult, OVERLAPPED},
};

const BLOCK: usize = 4 << 20;
struct Aligned(Vec<u8>);
impl Aligned {
    fn new() -> Self {
        Self::with_size(BLOCK)
    }
    fn with_size(size: usize) -> Self {
        Self(vec![0; size + 65535])
    }
    fn bytes(&mut self) -> &mut [u8] {
        let offset = self.0.as_ptr().align_offset(65536);
        &mut self.0[offset..]
    }
}
fn control(file: &File, code: u32, input: &[u8], len: usize) -> Result<Vec<u8>> {
    let mut out = vec![0; len];
    let mut count = 0;
    let p = if input.is_empty() {
        ptr::null()
    } else {
        input.as_ptr().cast()
    };
    // Synchronous handle. Both slices remain alive until the request returns.
    if unsafe {
        DeviceIoControl(
            file.as_raw_handle(),
            code,
            p,
            input.len() as u32,
            out.as_mut_ptr().cast(),
            len as u32,
            &mut count,
            ptr::null_mut(),
        )
    } == 0
    {
        return Err(Error::last_os_error());
    }
    out.truncate(count as usize);
    Ok(out)
}
struct Volume {
    file: File,
    async_io: bool,
    serial: u64,
    cluster: usize,
    record: usize,
    total: u64,
    valid: usize,
    start: u64,
}
impl Volume {
    fn open(letter: u8) -> Result<Self> {
        if !letter.is_ascii_uppercase() {
            return Err(Error::other("Invalid drive"));
        }
        let root = [letter as u16, 58, 92, 0];
        check(unsafe { GetDriveTypeW(root.as_ptr()) } == 3)?;
        let file = OpenOptions::new()
            .read(true)
            .share_mode(7)
            .custom_flags(FILE_FLAG_NO_BUFFERING)
            .open(format!(r"\\.\{}:", letter as char))?;
        let geo = control(&file, 0x90064, &[], 256)?; // FSCTL_GET_NTFS_VOLUME_DATA
        let serial = q(&geo, 0)?;
        let cluster = d(&geo, 44)? as usize;
        let record = d(&geo, 48)? as usize;
        let total = q(&geo, 16)?;
        let valid = q(&geo, 56)? as usize;
        let start = q(&geo, 64)?;
        check(
            [cluster, record]
                .iter()
                .all(|&x| x.is_power_of_two() && (512..=65536).contains(&x))
                && valid >= 16 * record
                && valid % record == 0
                && valid / record < i32::MAX as usize
                && start > 0
                && start < total,
        )?;
        Ok(Self {
            file,
            async_io: false,
            serial,
            cluster,
            record,
            total,
            valid,
            start,
        })
    }
    fn read(&self, lcn: u64, buf: &mut [u8]) -> Result<()> {
        let n = (buf.len() / self.cluster) as u64;
        check(buf.len() % self.cluster == 0 && n <= self.total && lcn <= self.total - n)?;
        let offset = lcn
            .checked_mul(self.cluster as u64)
            .ok_or_else(|| Error::other("Invalid disk offset"))?;
        if !self.async_io {
            return check(self.file.seek_read(buf, offset)? == buf.len());
        }
        // One outstanding operation per independent handle. The worker keeps
        // both the OVERLAPPED and aligned buffer alive through completion.
        let mut state = OVERLAPPED::default();
        state.Anonymous.Anonymous.Offset = offset as u32;
        state.Anonymous.Anonymous.OffsetHigh = (offset >> 32) as u32;
        let mut amount = 0;
        let h = self.file.as_raw_handle();
        unsafe {
            if ReadFile(
                h,
                buf.as_mut_ptr(),
                buf.len() as u32,
                ptr::null_mut(),
                &mut state,
            ) == 0
            {
                let err = Error::last_os_error();
                if err.raw_os_error() != Some(ERROR_IO_PENDING as i32) {
                    return Err(err);
                }
            }
            if GetOverlappedResult(h, &state, &mut amount, 1) == 0 {
                return Err(Error::last_os_error());
            }
        }
        check(amount as usize == buf.len())
    }
    // Read a virtual range in the MFT or its attribute list. No sector
    // addresses come from the pipe or command line.
    fn read_map(&self, map: &[Run], offset: usize, buf: &mut [u8]) -> Result<()> {
        let mut v = (offset / self.cluster) as u64;
        let first = map.partition_point(|r| r.v + r.n <= v);
        let mut pos = 0;
        for r in &map[first..] {
            check(v >= r.v && v - r.v < r.n && r.n <= self.total && r.l <= self.total - r.n)?;
            let skip = v - r.v;
            let count = (r.n - skip).min(((buf.len() - pos) / self.cluster) as u64);
            let end = pos + count as usize * self.cluster;
            self.read(r.l + skip, &mut buf[pos..end])?;
            if end == buf.len() {
                return Ok(());
            }
            pos = end;
            v += count;
        }
        Err(Error::other("Incomplete MFT extent map"))
    }
    fn continuation(&self, id: u64, visit: impl FnMut(u32, &[u8]) -> Result<()>) -> Result<()> {
        let bytes = control(
            &self.file,
            0x90068,
            &(id & MASK).to_le_bytes(),
            self.record + 32,
        )?;
        let row = part(&bytes, 12, self.record)?;
        check(
            q(&bytes, 0)? & MASK == id & MASK
                && d(&bytes, 8)? as usize == self.record
                && d(row, 0)? == 0x454c4946
                && w(row, 16)? == (id >> 48) as u16
                && q(row, 32)? != 0
                && q(row, 32)? & MASK == 0,
        )?;
        attrs(row, visit)
    }
    fn extensions(
        &self,
        list: &[u8],
        buf: &mut [u8],
        ty: u32,
        mut visit: impl FnMut(u32, &[u8]) -> Result<()>,
    ) -> Result<()> {
        let mut entries = if list[8] == 0 {
            resident(&list)?
        } else {
            let mut parts = vec![];
            runs(&list, &mut parts)?;
            let len = q(&list, 48)? as usize;
            check((1..=BLOCK).contains(&len))?;
            self.read_map(&parts, 0, &mut buf[..len.next_multiple_of(self.cluster)])?;
            &buf[..len]
        };
        let mut visited = HashSet::new();
        while entries.len() >= 26 && d(entries, 0)? != u32::MAX {
            let len = w(entries, 4)? as usize;
            check((26..=entries.len()).contains(&len))?;
            if d(entries, 0)? == ty && entries[6] == 0 {
                let id = q(entries, 16)?;
                if id & MASK != 0 && visited.insert(id) {
                    self.continuation(id, &mut visit)?
                }
            }
            entries = &entries[len..];
        }
        Ok(())
    }
    // $MFT's own unnamed $BITMAP describes record allocation. Ignore
    // incomplete or unsupported maps and read every record in that case.
    fn bitmap(&self) -> Result<Vec<u8>> {
        let mut scratch = Aligned::new();
        let buf = scratch.bytes();
        self.read(self.start, &mut buf[..self.cluster.max(self.record)])?;
        let row = &mut buf[..self.record];
        check(fix(row)? && q(row, 32)? == 0)?;
        let need = (self.valid / self.record).div_ceil(8);
        check(need <= BLOCK)?;
        let mut list = vec![];
        let mut inline = None;
        let mut parts = vec![];
        let mut initialized = 0;
        let mut collect = |ty: u32, a: &[u8]| -> Result<()> {
            if ty == 0xb0 && a[9] == 0 {
                if a[8] == 0 {
                    inline = Some(part(resident(a)?, 0, need)?.to_vec());
                } else {
                    if q(a, 16)? == 0 {
                        initialized = q(a, 48)?.min(q(a, 56)?);
                    }
                    runs(a, &mut parts)?;
                }
            }
            Ok(())
        };
        attrs(row, |ty, a| {
            if ty == 0x20 {
                list = a.to_vec();
            }
            collect(ty, a)
        })?;
        if !list.is_empty() {
            self.extensions(&list, buf, 0xb0, collect)?;
        }
        let bits = if let Some(data) = inline {
            data
        } else {
            check(initialized >= need as u64)?;
            parts.sort_unstable_by_key(|r| r.v);
            let mut next = 0;
            for r in &parts {
                check(r.v == next)?;
                next += r.n;
            }
            self.read_map(&parts, 0, &mut buf[..need.next_multiple_of(self.cluster)])?;
            buf[..need].to_vec()
        };
        check(bits[0] & 0x21 == 0x21)?;
        Ok(bits)
    }

    fn mapping(&self) -> Result<Vec<Run>> {
        let mut scratch = Aligned::new();
        let buf = scratch.bytes();
        self.read(self.start, &mut buf[..self.cluster.max(self.record)])?;
        let row = &mut buf[..self.record];
        check(fix(row)? && q(row, 32)? == 0)?;
        let mut map = vec![];
        let mut list = vec![];
        attrs(row, |ty, a| {
            if ty == 0x80 && a[9] == 0 {
                runs(a, &mut map)?
            }
            if ty == 0x20 {
                list = a.to_vec()
            }
            Ok(())
        })?;
        check(!map.is_empty() && map[0].v == 0 && map[0].l == self.start)?;
        let needed = self.valid.div_ceil(self.cluster) as u64;
        let last = map.last().unwrap();
        if last.v + last.n < needed && !list.is_empty() {
            self.extensions(&list, buf, 0x80, |ty, a| {
                if ty == 0x80 && a[9] == 0 {
                    runs(a, &mut map)?;
                }
                Ok(())
            })?;
        }
        map.sort_unstable_by_key(|r| r.v);
        let mut end = 0;
        for r in &map {
            check(r.v == end && r.n <= self.total && r.l <= self.total - r.n)?;
            end += r.n;
        }
        check(end >= needed)?;
        Ok(map)
    }
}

// Work on whole groups of records. A window may cross a physical extent
// boundary. Only omit intervals for which every allocation bit is clear.
type Ranges = Vec<(usize, usize)>;

// Split at long free runs, even when a run starts in the middle of a
// block. Keep short holes inside a read to avoid excessive I/O requests.
fn windows(
    valid: usize,
    record: usize,
    cluster: usize,
    block: usize,
    bits: &[u8],
    min_gap: usize,
) -> (Ranges, Ranges) {
    let stride = cluster.max(record * 8);
    let mut jobs = vec![];
    let mut skipped = vec![];
    let mut start = 0;
    let mut free_start = None;
    let mut enqueue = |start: usize, end: usize| {
        for pos in (start..end).step_by(block) {
            jobs.push((pos, block.min(end - pos)));
        }
    };
    if !bits.is_empty() {
        for offset in (0..valid).step_by(stride) {
            let end = (offset + stride).min(valid);
            let free = bits
                .get(offset / record / 8..(end / record).div_ceil(8))
                .is_some_and(|b| b.iter().all(|x| *x == 0));
            if free {
                free_start.get_or_insert(offset);
                if end < valid {
                    continue;
                }
            }
            if let Some(first) = free_start.take() {
                let last = if free { end } else { offset };
                if last - first >= min_gap {
                    enqueue(start, first);
                    // Each recheck range fits the scratch buffer.
                    for pos in (first..last).step_by(BLOCK) {
                        skipped.push((pos, BLOCK.min(last - pos)));
                    }
                    start = last;
                }
            }
        }
    }
    enqueue(start, valid);
    (jobs, skipped)
}

// Smaller holes cost more in extra I/O requests on the benchmark drive.
const GAP: usize = 512 << 10;

pub fn scan(letter: u8, out: &mut impl Write, profile: Option<&str>) -> Result<()> {
    if profile == Some("--profile") {
        profile_reads(letter, out)?;
    } else if profile == Some("--tune") {
        let vol = Volume::open(letter)?;
        let bits = vol.bitmap().unwrap_or_default();
        for v in [
            vol.mapping()?.len(),
            vol.valid,
            vol.record,
            bits.len(),
            bits.iter().map(|x| x.count_ones() as usize).sum(),
        ] {
            out.write_all(&(v as u64).to_le_bytes())?;
        }
        out.flush()?;
        for (workers, block, gap) in [
            (3, 16, 8),
            (6, 8, 16),
            (4, 16, 32),
            (3, 16, 64),
            (6, 8, 64),
            (3, 16, 128),
            (3, 16, 256),
            (3, 16, 512),
        ] {
            let (jobs, _) = windows(
                vol.valid,
                vol.record,
                vol.cluster,
                block << 20,
                &bits,
                gap << 10,
            );
            let size = jobs.iter().map(|r| r.1).sum::<usize>();
            let clock = Instant::now();
            stream(
                letter,
                &mut io::sink(),
                workers,
                block << 20,
                false,
                true,
                gap << 10,
            )?;
            for v in [
                workers,
                block,
                gap,
                size,
                jobs.len(),
                clock.elapsed().as_millis() as usize,
            ] {
                out.write_all(&(v as u64).to_le_bytes())?;
            }
            out.flush()?;
        }
    }
    stream(letter, out, 3, 16 << 20, true, true, GAP)
}

fn stream(
    letter: u8,
    out: &mut impl Write,
    workers: usize,
    block: usize,
    decode: bool,
    overlapped: bool,
    min_gap: usize,
) -> Result<()> {
    let base = Volume::open(letter)?;
    let map = base.mapping()?;
    let bits = if min_gap != 0 {
        base.bitmap().unwrap_or_default()
    } else {
        vec![]
    };
    let (ranges, skipped) = windows(base.valid, base.record, base.cluster, block, &bits, min_gap);
    let ranges = &ranges;
    let count = ranges.len();
    check(count > 0)?;
    let mut bytes_read = ranges.iter().map(|x| x.1).sum::<usize>();
    let depth = workers.min(count);
    // Hand the next window to whichever reader finishes first. A fixed pool
    // of packets bounds memory even when the UI or the first read stalls.
    let (work, jobs) = channel::<(usize, Vec<u8>)>();
    let jobs = Mutex::new(jobs);
    let (done, ready) = channel::<Result<(usize, Vec<u8>)>>();
    // Sparse reads can be much shorter than a neighboring 16 MiB read.
    // Queue additional work for those regions without growing large packets
    // unboundedly when the first reader lags.
    let ahead = count.min(depth * if !skipped.is_empty() { 12 } else { 4 });
    for i in 0..ahead {
        work.send((i, Vec::with_capacity(512 * 1024))).unwrap();
    }
    let jobs = &jobs;
    let map = &map;
    let base = &base;
    let pipe = &mut *out;
    let (reads, parsing, sending) = thread::scope(move |scope| -> Result<_> {
        let mut handles = vec![];
        for _ in 0..depth {
            let mut vol = Volume::open(letter)?;
            check(
                vol.serial == base.serial
                    && vol.start == base.start
                    && vol.valid >= base.valid
                    && vol.cluster == base.cluster
                    && vol.record == base.record,
            )?;
            if overlapped {
                vol.file = OpenOptions::new()
                    .read(true)
                    .share_mode(7)
                    .custom_flags(FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED)
                    .open(format!(r"\\.\{}:", letter as char))?;
                vol.async_io = true;
            }
            // Two aligned buffers per reader. Parsing the previous buffer
            // cannot hold up the next disk request. A spare must be returned
            // before a third read, bounding memory even if the pipe stalls.
            let (give, spare) = channel::<Aligned>();
            let (submit, filled) = channel::<(usize, Vec<u8>, Aligned)>();
            let errors = done.clone();
            handles.push(scope.spawn(move || {
                let mut reads = Duration::ZERO;
                while let Ok(mut scratch) = spare.recv() {
                    let Ok((i, packet)) = jobs.lock().unwrap().recv() else {
                        break;
                    };
                    let (offset, len) = ranges[i];
                    let begin = Instant::now();
                    let result = vol.read_map(
                        map,
                        offset,
                        &mut scratch.bytes()[..len.next_multiple_of(vol.cluster)],
                    );
                    reads += begin.elapsed();
                    if let Err(e) = result {
                        let _ = errors.send(Err(e));
                        break;
                    }
                    if submit.send((i, packet, scratch)).is_err() {
                        break;
                    }
                }
                (reads, Duration::ZERO)
            }));
            let done = done.clone();
            handles.push(scope.spawn(move || {
                let mut parsing = Duration::ZERO;
                for _ in 0..if decode { 2 } else { 1 } {
                    if give.send(Aligned::with_size(block)).is_err() {
                        break;
                    }
                }
                for (i, mut packet, mut scratch) in filled {
                    let (offset, len) = ranges[i];
                    let begin = Instant::now();
                    let result = if decode {
                        parse(
                            &mut scratch.bytes()[..len],
                            base.record,
                            (offset / base.record) as u64,
                            &mut packet,
                        )
                    } else {
                        Ok(())
                    };
                    parsing += begin.elapsed();
                    let _ = give.send(scratch);
                    let failed = result.is_err();
                    if done.send(result.map(|_| (i, packet))).is_err() || failed {
                        break;
                    }
                }
                (Duration::ZERO, parsing)
            }));
        }
        drop(done);
        let mut sending = Duration::ZERO;
        let mut next = 0;
        let mut pending = BTreeMap::new();
        // Emit in ordinal order. On any early return, drop the work sender
        // before joining so all workers can finish without a pipe reader.
        while next < count {
            let (i, packet) = ready
                .recv_timeout(Duration::from_secs(30))
                .map_err(|_| Error::other("MFT read stalled"))??;
            pending.insert(i, packet);
            while let Some(mut packet) = pending.remove(&next) {
                let begin = Instant::now();
                pipe.write_all(&packet)?;
                sending += begin.elapsed();
                if next + ahead < count {
                    packet.clear();
                    work.send((next + ahead, packet))
                        .map_err(|_| Error::other("MFT queue stopped"))?;
                }
                next += 1;
            }
        }
        drop(work);
        let (mut reads, mut parsing) = (Duration::ZERO, Duration::ZERO);
        for h in handles {
            let (r, p) = h
                .join()
                .map_err(|_| io::Error::other("MFT worker failed"))?;
            reads += r;
            parsing += p;
        }
        Ok((reads, parsing, sending))
    })?;
    if !skipped.is_empty() {
        // A record may have become live since the initial bitmap read.
        let current = base.bitmap().unwrap_or_default();
        let mut scratch = Aligned::new();
        let mut packet = vec![];
        for (offset, len) in skipped {
            let range = offset / base.record / 8..((offset + len) / base.record).div_ceil(8);
            if current
                .get(range)
                .is_some_and(|b| b.iter().all(|x| *x == 0))
            {
                continue;
            }
            let b = scratch.bytes();
            base.read_map(map, offset, &mut b[..len.next_multiple_of(base.cluster)])?;
            bytes_read += len;
            if decode {
                packet.clear();
                parse(
                    &mut b[..len],
                    base.record,
                    (offset / base.record) as u64,
                    &mut packet,
                )?;
                out.write_all(&packet)?;
            }
        }
    }
    let end = control(&base.file, 0x90064, &[], 256)?;
    check(q(&end, 64)? == base.start && q(&end, 0)? == base.serial)?;
    out.write_all(&0u64.to_le_bytes())?;
    out.write_all(&(bytes_read as u64).to_le_bytes())?;
    out.write_all(&((base.valid / base.record) as u32).to_le_bytes())?;
    out.write_all(&(depth as u32).to_le_bytes())?;
    for t in [reads, parsing, sending] {
        out.write_all(&(t.as_millis() as u64).to_le_bytes())?;
    }
    out.flush()
}

// Only requested by the diagnostic UI. Run the same ranges without ever
// exporting raw sectors. A pipe drain isolates transfer from tree construction.
struct Drain<'a, W: Write>(&'a mut W);
impl<W: Write> Write for Drain<'_, W> {
    fn write(&mut self, b: &[u8]) -> Result<usize> {
        if !b.is_empty() {
            self.0.write_all(&(b.len() as u32).to_le_bytes())?;
            self.0.write_all(b)?;
        }
        Ok(b.len())
    }
    fn flush(&mut self) -> Result<()> {
        self.0.flush()
    }
}
fn profile_reads(letter: u8, out: &mut impl Write) -> Result<()> {
    let mut best = (u64::MAX, 8, BLOCK);
    for i in 0..14 {
        let (workers, block) = match i {
            0..=4 => (2 << i, BLOCK),
            5..=7 => (best.1, [1 << 20, 8 << 20, 16 << 20][i - 5]),
            10..=13 => [(2, 8 << 20), (4, 8 << 20), (3, 16 << 20), (3, 8 << 20)][i - 10],
            _ => (best.1, best.2),
        };
        let now = Instant::now();
        if i >= 10 {
            stream(letter, &mut io::sink(), workers, block, false, i != 13, GAP)?;
        } else if i == 9 {
            stream(letter, &mut Drain(out), workers, block, true, false, 0)?;
            out.write_all(&0u32.to_le_bytes())?;
        } else {
            stream(letter, &mut io::sink(), workers, block, i == 8, false, 0)?;
        }
        let elapsed = now.elapsed().as_millis() as u64;
        if i < 8 && elapsed < best.0 {
            best = (elapsed, workers, block);
        }
        for v in [workers as u64, block as u64, elapsed] {
            out.write_all(&v.to_le_bytes())?
        }
        out.flush()?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn skip_only_empty_aligned_regions() {
        let mut b = vec![255; 64];
        b[16..40].fill(0);
        b[39] = 1;
        let (jobs, skip) = windows(512 * 1024, 1024, 4096, 256 * 1024, &b, 65536);
        assert_eq!(skip, vec![(131072, 23 * 8192)]);
        assert_eq!(jobs, vec![(0, 131072), (39 * 8192, 25 * 8192)]);
        let (jobs, skip) = windows(512 * 1024 + 1024, 1024, 4096, 256 * 1024, &[], 65536);
        assert!(skip.is_empty());
        assert_eq!(jobs.last().unwrap().1, 1024);
    }

    #[test]
    fn allocation_coverage() {
        let mut bits = vec![0u8; 1301];
        for index in [0, 15, 18, 1029, 1055, 1056, 1200] {
            bits[index] = 0x80;
        }
        for cluster in [4096, 65536] {
            for gap in [8192, 65536, 524288] {
                let valid = bits.len() * 8192 - 1024;
                let (jobs, skipped) = windows(valid, 1024, cluster, 1 << 20, &bits, gap);
                let mut covered = vec![0u8; bits.len()];
                for (mark, ranges, limit) in [(1, jobs, 1 << 20), (2, skipped, BLOCK)] {
                    for (pos, len) in ranges {
                        assert!(
                            len > 0 && len <= limit && pos % cluster == 0 && pos + len <= valid
                        );
                        for b in &mut covered[pos / 8192..(pos + len).div_ceil(8192)] {
                            assert_eq!(*b, 0);
                            *b = mark;
                        }
                    }
                }
                for (i, &v) in covered.iter().enumerate() {
                    assert!(v == 1 || (v == 2 && bits[i] == 0));
                }
            }
        }
    }
}
