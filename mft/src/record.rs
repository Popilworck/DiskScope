//! NTFS records and mapping pairs. Never copy raw file contents to the pipe.
use std::io::{Error, Result};
pub const MASK: u64 = (1 << 48) - 1;
pub fn check(ok: bool) -> Result<()> {
    if ok {
        Ok(())
    } else {
        Err(Error::other("Inconsistent NTFS metadata"))
    }
}
pub fn part(b: &[u8], i: usize, n: usize) -> Result<&[u8]> {
    b.get(i..i.saturating_add(n))
        .ok_or_else(|| Error::other("Truncated NTFS field"))
}
pub fn w(b: &[u8], i: usize) -> Result<u16> {
    Ok(u16::from_le_bytes(part(b, i, 2)?.try_into().unwrap()))
}
pub fn d(b: &[u8], i: usize) -> Result<u32> {
    Ok(u32::from_le_bytes(part(b, i, 4)?.try_into().unwrap()))
}
pub fn q(b: &[u8], i: usize) -> Result<u64> {
    Ok(u64::from_le_bytes(part(b, i, 8)?.try_into().unwrap()))
}

pub fn fix(row: &mut [u8]) -> Result<bool> {
    if d(row, 0)? != 0x454c4946 || w(row, 22)? & 1 == 0 {
        return Ok(false);
    }
    let p = w(row, 4)? as usize;
    let n = w(row, 6)? as usize;
    check(n == row.len() / 512 + 1 && p >= 8 && p + 2 * n <= 510)?;
    let marker = w(row, p)?;
    for i in 1..n {
        let end = i * 512 - 2;
        check(w(row, end)? == marker)?;
        row.copy_within(p + i * 2..p + i * 2 + 2, end);
    }
    Ok(true)
}
pub fn attrs(row: &[u8], mut visit: impl FnMut(u32, &[u8]) -> Result<()>) -> Result<()> {
    let mut p = w(row, 20)? as usize;
    loop {
        let ty = d(row, p)?;
        if ty == u32::MAX {
            return Ok(());
        }
        let len = d(row, p + 4)? as usize;
        check(len >= 24 && len % 8 == 0)?;
        visit(ty, part(row, p, len)?)?;
        p += len;
    }
}
pub fn resident(a: &[u8]) -> Result<&[u8]> {
    let pos = w(a, 20)? as usize;
    check(a[8] == 0 && pos >= 24)?;
    part(a, pos, d(a, 16)? as usize)
}
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Run {
    pub v: u64,
    pub l: u64,
    pub n: u64,
}
fn num(a: &[u8], p: &mut usize, n: usize, signed: bool) -> Result<i64> {
    check((1..=8).contains(&n))?;
    let val = part(a, *p, n)?;
    *p += n;
    let mut buf = if signed && val[n - 1] >= 128 {
        [255; 8]
    } else {
        [0; 8]
    };
    buf[..n].copy_from_slice(val);
    Ok(i64::from_le_bytes(buf))
}
pub fn runs(a: &[u8], out: &mut Vec<Run>) -> Result<()> {
    let mut p = w(a, 32)? as usize;
    check(a[8] == 1 && a[9] == 0 && p >= 64)?;
    let mut v = q(a, 16)?;
    let mut l = 0u64;
    loop {
        let header = part(a, p, 1)?[0] as usize;
        if header == 0 {
            break;
        }
        p += 1;
        let count = num(a, &mut p, header & 15, false)?;
        let delta = num(a, &mut p, header >> 4, true)?;
        let n = count as u64;
        l = l
            .checked_add_signed(delta)
            .ok_or_else(|| Error::other("Invalid cluster offset"))?;
        check(count > 0 && l > 0 && v <= u64::MAX - n)?;
        out.push(Run { v, l, n });
        v += n;
    }
    check(v > 0 && v - 1 == q(a, 24)?)
}

// Keep all names attached to their base reference. The UI joins continuation
// records and counts storage only once for multiple links to a file.
fn emit(row: &[u8], ordinal: u64, out: &mut Vec<u8>) -> Result<()> {
    let owner = q(row, 32)?;
    let id = if owner != 0 {
        owner
    } else {
        ordinal | ((w(row, 16)? as u64) << 48)
    };
    if id & MASK < 16 {
        return Ok(());
    }
    let mut flags = ((w(row, 22)? >> 1) & 1) as u8 | if owner != 0 { 2 } else { 0 };
    let (mut time, mut size, mut disk) = (0u64, u64::MAX, 0u64);
    out.extend(id.to_le_bytes());
    attrs(row, |ty, a| {
        match ty {
            0x10 => {
                let standard = resident(a)?;
                time = q(standard, 8)?;
                if d(standard, 32)? & 0x400 != 0 {
                    flags |= 4
                }
            }
            0x20 => flags |= 8,
            0x30 => {
                let name = resident(a)?;
                check(name.len() >= 66)?;
                if name[65] != 2 {
                    let n = name[64];
                    check(n > 0)?;
                    out.push(n);
                    out.extend_from_slice(&name[..8]);
                    out.extend_from_slice(part(name, 66, 2 * n as usize)?);
                }
            }
            0x80 if a[9] == 0 => {
                if a[8] == 0 {
                    size = resident(a)?.len() as u64;
                    disk = 0
                } else if q(a, 16)? == 0 {
                    size = q(a, 48)?;
                    disk = q(a, if w(a, 12)? & 0x8001 != 0 { 64 } else { 40 })?;
                    check(size <= i64::MAX as u64 && disk <= i64::MAX as u64)?;
                }
            }
            0xc0 => flags |= 4,
            _ => {}
        }
        Ok(())
    })?;
    out.extend([0, flags]);
    out.extend(time.to_le_bytes());
    out.extend(size.to_le_bytes());
    out.extend(disk.to_le_bytes());
    Ok(())
}
pub fn parse(bytes: &mut [u8], record: usize, first: u64, out: &mut Vec<u8>) -> Result<()> {
    check(bytes.len() % record == 0)?;
    for (i, row) in bytes.chunks_exact_mut(record).enumerate() {
        let number = first + i as u64;
        let live = fix(row)?;
        if number == 5 {
            check(live && w(row, 22)? & 2 != 0)?
        }
        if live {
            emit(row, number, out)?
        }
    }
    Ok(())
}
