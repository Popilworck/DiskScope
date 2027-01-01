#![cfg_attr(not(test), windows_subsystem = "windows")]
mod record;
mod volume;
use record::check;
use std::{
    env,
    fs::{File, OpenOptions},
    io::{self, BufWriter, Write},
    os::windows::{
        fs::OpenOptionsExt,
        io::{AsRawHandle, FromRawHandle, OwnedHandle},
    },
    process, ptr,
};
use windows_sys::Win32::{
    Foundation::HANDLE,
    Security::{EqualSid, GetTokenInformation, TOKEN_QUERY, TOKEN_USER, TokenUser},
    Storage::FileSystem::SECURITY_IDENTIFICATION,
    System::{
        Pipes::GetNamedPipeServerProcessId,
        RemoteDesktop::ProcessIdToSessionId,
        Threading::{
            GetCurrentProcess, OpenProcess, OpenProcessToken, PROCESS_QUERY_LIMITED_INFORMATION,
            QueryFullProcessImageNameW,
        },
    },
};

fn user(process: HANDLE) -> io::Result<Box<[usize; 128]>> {
    let mut token = ptr::null_mut();
    let mut n = 0;
    let mut b = Box::new([0usize; 128]);
    // TOKEN_USER contains an interior pointer to the SID. Keep the allocation
    // aligned and stable until both identities have been compared.
    unsafe {
        check(OpenProcessToken(process, TOKEN_QUERY, &mut token) != 0)?;
        let token = OwnedHandle::from_raw_handle(token);
        check(
            GetTokenInformation(
                token.as_raw_handle(),
                TokenUser,
                b.as_mut_ptr().cast(),
                std::mem::size_of_val(&*b) as u32,
                &mut n,
            ) != 0,
        )?;
    }
    Ok(b)
}
fn authenticate(pipe: &File, pid: u32) -> io::Result<()> {
    let (mut peer, mut a, mut b) = (0, 0, 0);
    let mut path = vec![0u16; 32768];
    let mut n = path.len() as u32;
    unsafe {
        check(GetNamedPipeServerProcessId(pipe.as_raw_handle(), &mut peer) != 0 && peer == pid)?;
        check(
            ProcessIdToSessionId(pid, &mut a) != 0
                && ProcessIdToSessionId(process::id(), &mut b) != 0
                && a == b,
        )?;
        let raw = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        check(!raw.is_null())?;
        let parent = OwnedHandle::from_raw_handle(raw);
        let them = user(parent.as_raw_handle())?;
        let us = user(GetCurrentProcess())?;
        check(
            EqualSid(
                (*them.as_ptr().cast::<TOKEN_USER>()).User.Sid,
                (*us.as_ptr().cast::<TOKEN_USER>()).User.Sid,
            ) != 0,
        )?;
        check(
            QueryFullProcessImageNameW(parent.as_raw_handle(), 0, path.as_mut_ptr(), &mut n) != 0,
        )?;
    }
    let name =
        String::from_utf16(&path[..n as usize]).map_err(|_| io::Error::other("Invalid caller"))?;
    let expected = env::current_exe()?.with_file_name("DiscScope.exe");
    check(
        expected
            .to_str()
            .is_some_and(|p| p.eq_ignore_ascii_case(&name)),
    )
}
fn run() -> io::Result<()> {
    let args: Vec<_> = env::args().collect();
    check(
        (args.len() == 4 || args.len() == 5 && matches!(args[4].as_str(), "--profile" | "--tune"))
            && args[1].len() == 1
            && args[2].len() == 32
            && args[2].bytes().all(|c| c.is_ascii_hexdigit()),
    )?;
    let pid = args[3]
        .parse()
        .map_err(|_| io::Error::other("Invalid parent"))?;
    let pipe = OpenOptions::new()
        .write(true)
        .security_qos_flags(SECURITY_IDENTIFICATION)
        .open(format!(r"\\.\pipe\DiscScope-{}", args[2]))?;
    authenticate(&pipe, pid)?;
    let mut out = BufWriter::with_capacity(1 << 20, pipe);
    if let Err(e) = volume::scan(
        args[1].as_bytes()[0],
        &mut out,
        args.get(4).map(String::as_str),
    ) {
        // Error packet compatible with BinaryReader.ReadString (one-byte length).
        let msg = e.to_string();
        let bytes = msg.as_bytes();
        let len = bytes.len().min(127);
        out.write_all(&(-1i64).to_le_bytes())?;
        out.write_all(&[len as u8])?;
        out.write_all(&bytes[..len])?;
        out.flush()?;
        process::exit(4)
    }
    Ok(())
}
fn main() {
    if run().is_err() {
        process::exit(3)
    }
}
#[cfg(test)]
mod tests;
