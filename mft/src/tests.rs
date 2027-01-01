use crate::record::*;
fn record() -> Vec<u8> {
    let mut b = vec![0; 1024];
    b[..4].copy_from_slice(b"FILE");
    for (i, x) in [
        (4, 48),
        (6, 3),
        (16, 1),
        (20, 56),
        (22, 1),
        (48, 77),
        (50, 123),
        (510, 77),
        (1022, 77),
    ] {
        b[i] = x;
    }
    b
}
fn attr(r: &mut [u8], p: usize, t: u8, data: &[u8]) -> usize {
    let size = (24 + data.len()).next_multiple_of(8);
    r[p] = t;
    r[p + 4] = size as u8;
    r[p + 16] = data.len() as u8;
    r[p + 20] = 24;
    r[p + 24..p + 24 + data.len()].copy_from_slice(data);
    p + size
}
#[test]
fn resident_only_metadata_and_live_names() {
    let mut b = record();
    let mut name = [0; 68];
    name[0] = 5;
    name[64] = 1;
    name[65] = 1;
    name[66] = b'A';
    let mut p = attr(&mut b, 56, 0x30, &name);
    name[65] = 2;
    name[66] = b'B';
    p = attr(&mut b, p, 0x30, &name);
    p = attr(&mut b, p, 0x80, b"secret");
    b[p..p + 4].fill(255);
    let mut out = vec![];
    parse(&mut b, 1024, 17, &mut out).unwrap();
    assert_eq!(b[510], 123);
    assert_eq!(out.len(), 45);
    assert_eq!(q(&out, 0).unwrap(), (1 << 48) + 17);
    assert_eq!(out[8], 1);
    assert_eq!(q(&out, 9).unwrap(), 5);
    assert_eq!(&out[17..21], &[65, 0, 0, 0]);
    assert_eq!(q(&out, 29).unwrap(), 6);
    assert_eq!(q(&out, 37).unwrap(), 0);
    assert!(!out.windows(6).any(|p| p == b"secret"));
    b[22] = 0;
    out.clear();
    parse(&mut b, 1024, 17, &mut out).unwrap();
    assert!(out.is_empty());
}
#[test]
fn invalid_fixup_or_malformed_record_fails() {
    let mut b = record();
    b[510] = 0;
    assert!(fix(&mut b).is_err());
    let mut b = record();
    b[60] = 8;
    assert!(parse(&mut b, 1024, 19, &mut vec![]).is_err());
    assert!(parse(&mut b[..1000], 1024, 19, &mut vec![]).is_err());
}
#[test]
fn nonresident_sparse_and_extension_record() {
    let mut b = record();
    b[32..40].copy_from_slice(&((2u64 << 48) + 18).to_le_bytes());
    let end = attr(&mut b, 56, 0x80, &[0; 48]);
    let a = &mut b[56..end];
    a[8] = 1;
    a[13] = 128;
    a[16..24].fill(0);
    a[48..56].copy_from_slice(&10000u64.to_le_bytes());
    a[64..72].copy_from_slice(&4096u64.to_le_bytes());
    b[end..end + 4].fill(255);
    let mut out = vec![];
    parse(&mut b, 1024, 90, &mut out).unwrap();
    assert_eq!(q(&out, 0).unwrap(), (2 << 48) + 18);
    assert_eq!(out[9], 2);
    assert_eq!(q(&out, 18).unwrap(), 10000);
    assert_eq!(q(&out, 26).unwrap(), 4096);
}
#[test]
fn fragmented_extents_allow_backward_deltas() {
    let mut b = [0; 72];
    b[8] = 1;
    b[24] = 4;
    b[32] = 64;
    b[64..71].copy_from_slice(&[0x11, 3, 10, 0x11, 2, 0xfd, 0]);
    let mut map = vec![];
    runs(&b, &mut map).unwrap();
    assert_eq!(
        map,
        vec![Run { v: 0, l: 10, n: 3 }, Run { v: 3, l: 7, n: 2 }]
    );
    b[69] = 0x80;
    assert!(runs(&b, &mut vec![]).is_err());
}
