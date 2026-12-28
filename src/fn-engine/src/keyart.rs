use std::collections::HashMap;
use std::fs::{self, File};
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;
use std::time::{Duration, UNIX_EPOCH};

use aes::cipher::{BlockDecrypt, KeyInit};
use aes::Aes256;
use image::{imageops::FilterType, Rgb, RgbImage};
use oozextract::Extractor;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::constants::{AES_URL, IAS_HOSTS};
use crate::download::fetch_chunk;
use crate::manifest::{fetch_latest_manifest_info, ChunkPart, FileManifest, Manifest};
use crate::util::{
    atomic_write_bytes, atomic_write_json, cache_dir, http_client, read_i32_le_at, read_json,
    read_u24_le_at, read_u32_le_at, read_u40_be_at, read_u40_le_at,
};

const UTOC_MAGIC: &[u8; 16] = b"-==--==--==--==-";
const IAS_MAGIC: &[u8; 16] = b"UE ON-DEMAND TOC";
const KEYART_FRAME_VER: u32 = 3;

const CITY_K0: u64 = 0xc3a5_c85c_97cb_3127;
const CITY_K1: u64 = 0xb492_b66f_be98_f273;
const CITY_K2: u64 = 0x9ae1_6a3b_2f90_404f;

fn u64_le(b: &[u8], o: usize) -> u64 {
    u64::from_le_bytes([
        b[o],
        b[o + 1],
        b[o + 2],
        b[o + 3],
        b[o + 4],
        b[o + 5],
        b[o + 6],
        b[o + 7],
    ])
}

fn shift_mix(v: u64) -> u64 {
    v ^ (v >> 47)
}

fn hash16(u: u64, v: u64, mul: u64) -> u64 {
    let mut a = (u ^ v).wrapping_mul(mul);
    a ^= a >> 47;
    let mut b = (v ^ a).wrapping_mul(mul);
    b ^= b >> 47;
    b.wrapping_mul(mul)
}

fn weak32(s: &[u8], o: usize, mut a: u64, mut b: u64) -> (u64, u64) {
    let w = u64_le(s, o);
    let x = u64_le(s, o + 8);
    let y = u64_le(s, o + 16);
    let z = u64_le(s, o + 24);
    a = a.wrapping_add(w);
    b = b.wrapping_add(a).wrapping_add(z).rotate_right(21);
    let c = a;
    a = a.wrapping_add(x);
    a = a.wrapping_add(y);
    b = b.wrapping_add(a.rotate_right(44));
    (a.wrapping_add(z), b.wrapping_add(c))
}

fn cityhash64(s: &[u8]) -> u64 {
    let n = s.len();
    if n <= 16 {
        if n >= 8 {
            let mul = CITY_K2.wrapping_add((n as u64) * 2);
            let a = u64_le(s, 0).wrapping_add(CITY_K2);
            let b = u64_le(s, n - 8);
            let c = b.rotate_right(37).wrapping_mul(mul).wrapping_add(a);
            let d = a.rotate_right(25).wrapping_add(b).wrapping_mul(mul);
            return hash16(c, d, mul);
        }
        if n >= 4 {
            let mul = CITY_K2.wrapping_add((n as u64) * 2);
            let a = read_u32_le_at(s, 0) as u64;
            let b = read_u32_le_at(s, n - 4) as u64;
            return hash16((n as u64).wrapping_add(a << 3), b, mul);
        }
        if n > 0 {
            let a = s[0] as u32;
            let b = s[n >> 1] as u32;
            let c = s[n - 1] as u32;
            let y = a.wrapping_add(b << 8) as u64;
            let z = (n as u32).wrapping_add(c << 2) as u64;
            return shift_mix(y.wrapping_mul(CITY_K2) ^ z.wrapping_mul(CITY_K0))
                .wrapping_mul(CITY_K2);
        }
        return CITY_K2;
    }
    if n <= 32 {
        let mul = CITY_K2.wrapping_add((n as u64) * 2);
        let a = u64_le(s, 0).wrapping_mul(CITY_K1);
        let b = u64_le(s, 8);
        let c = u64_le(s, n - 8).wrapping_mul(mul);
        let d = u64_le(s, n - 16).wrapping_mul(CITY_K2);
        return hash16(
            a.wrapping_add(b)
                .rotate_right(43)
                .wrapping_add(c.rotate_right(30))
                .wrapping_add(d),
            a.wrapping_add(b.wrapping_add(CITY_K2).rotate_right(18))
                .wrapping_add(c),
            mul,
        );
    }
    if n <= 64 {
        let mul = CITY_K2.wrapping_add((n as u64) * 2);
        let a = u64_le(s, 0).wrapping_mul(CITY_K2);
        let b = u64_le(s, 8);
        let c = u64_le(s, n - 24);
        let d = u64_le(s, n - 32);
        let e = u64_le(s, 16).wrapping_mul(CITY_K2);
        let f = u64_le(s, 24).wrapping_mul(9);
        let g = u64_le(s, n - 8);
        let h = u64_le(s, n - 16).wrapping_mul(mul);
        let u = a
            .wrapping_add(g)
            .rotate_right(43)
            .wrapping_add(b.rotate_right(30).wrapping_add(c).wrapping_mul(9));
        let v = (a.wrapping_add(g) ^ d).wrapping_add(f).wrapping_add(1);
        let w = u
            .wrapping_add(v)
            .wrapping_mul(mul)
            .swap_bytes()
            .wrapping_add(h);
        let x = e.wrapping_add(f).rotate_right(42).wrapping_add(c);
        let y = v
            .wrapping_add(w)
            .wrapping_mul(mul)
            .swap_bytes()
            .wrapping_add(g)
            .wrapping_mul(mul);
        let z = e.wrapping_add(f).wrapping_add(c);
        let a = x
            .wrapping_add(z)
            .wrapping_mul(mul)
            .wrapping_add(y)
            .swap_bytes()
            .wrapping_add(b);
        let b = shift_mix(
            z.wrapping_add(a)
                .wrapping_mul(mul)
                .wrapping_add(d)
                .wrapping_add(h),
        )
        .wrapping_mul(mul);
        return b.wrapping_add(x);
    }
    const MUL: u64 = 0x9ddf_ea08_eb38_2d69;
    let mut x = u64_le(s, n - 40);
    let mut y = u64_le(s, n - 16).wrapping_add(u64_le(s, n - 56));
    let mut z = hash16(
        u64_le(s, n - 48).wrapping_add(n as u64),
        u64_le(s, n - 24),
        MUL,
    );
    let mut v = weak32(s, n - 64, n as u64, z);
    let mut w = weak32(s, n - 32, y.wrapping_add(CITY_K1), x);
    x = x.wrapping_mul(CITY_K1).wrapping_add(u64_le(s, 0));
    let mut rem = (n - 1) & !63;
    let mut o = 0usize;
    while rem > 0 {
        x = x
            .wrapping_add(y)
            .wrapping_add(v.0)
            .wrapping_add(u64_le(s, o + 8))
            .rotate_right(37)
            .wrapping_mul(CITY_K1);
        y = y
            .wrapping_add(v.1)
            .wrapping_add(u64_le(s, o + 48))
            .rotate_right(42)
            .wrapping_mul(CITY_K1);
        x ^= w.1;
        y = y.wrapping_add(v.0).wrapping_add(u64_le(s, o + 40));
        z = z.wrapping_add(w.0).rotate_right(33).wrapping_mul(CITY_K1);
        v = weak32(s, o, v.1.wrapping_mul(CITY_K1), x.wrapping_add(w.0));
        w = weak32(
            s,
            o + 32,
            z.wrapping_add(w.1),
            y.wrapping_add(u64_le(s, o + 16)),
        );
        std::mem::swap(&mut z, &mut x);
        o += 64;
        rem -= 64;
    }
    hash16(
        hash16(v.0, w.0, MUL)
            .wrapping_add(shift_mix(y).wrapping_mul(CITY_K1))
            .wrapping_add(z),
        hash16(v.1, w.1, MUL).wrapping_add(x),
        MUL,
    )
}

fn pkg_id(path: &str) -> u64 {
    let lower = path.to_lowercase();
    let mut utf16 = Vec::with_capacity(lower.len() * 2);
    for u in lower.encode_utf16() {
        utf16.extend_from_slice(&u.to_le_bytes());
    }
    cityhash64(&utf16)
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
struct KeyArtMeta {
    #[serde(default)]
    frame_ver: u32,
    #[serde(default)]
    asset: String,
    #[serde(default)]
    container: String,
    #[serde(default)]
    virtual_path: String,
    #[serde(default)]
    source: String,
    #[serde(default)]
    utoc_size: u64,
    #[serde(default)]
    utoc_mtime: u64,
    #[serde(default)]
    size: String,
}

fn is_oodle_header(b: &[u8]) -> bool {
    b.len() >= 2
        && (b[0] == 0x8C || b[0] == 0xCC)
        && matches!(b[1] & 0x7F, 0x04 | 0x05 | 0x06 | 0x0A | 0x0B | 0x0C)
}

fn fetch_aes_keys() -> Vec<[u8; 32]> {
    let mut keys = Vec::new();
    let client = http_client(15);
    let resp = match client.get(AES_URL).timeout(Duration::from_secs(15)).send() {
        Ok(r) if r.status().is_success() => r,
        _ => return keys,
    };
    let j: Value = match resp.json() {
        Ok(v) => v,
        Err(_) => return keys,
    };
    let push_hex = |s: &str, out: &mut Vec<[u8; 32]>| {
        let trimmed = s.trim().strip_prefix("0x").unwrap_or(s.trim());
        if trimmed.len() == 64 {
            if let Ok(bytes) = hex::decode(trimmed) {
                if bytes.len() == 32 {
                    let mut arr = [0u8; 32];
                    arr.copy_from_slice(&bytes);
                    out.push(arr);
                }
            }
        }
    };
    if let Some(m) = j.get("mainKey").and_then(|v| v.as_str()) {
        push_hex(m, &mut keys);
    }
    if let Some(arr) = j.get("dynamicKeys").and_then(|v| v.as_array()) {
        for item in arr {
            if let Some(k) = item.get("key").and_then(|v| v.as_str()) {
                push_hex(k, &mut keys);
            }
        }
    }
    keys
}

fn decrypt_ecb(key: &[u8; 32], data: &[u8]) -> Vec<u8> {
    let cipher = Aes256::new_from_slice(key).expect("32-byte AES key");
    let mut buf = data.to_vec();
    for chunk in buf.as_chunks_mut::<16>().0 {
        let block = aes::cipher::generic_array::GenericArray::from_mut_slice(chunk);
        cipher.decrypt_block(block);
    }
    buf
}

struct UtocHeader {
    blk_size: u64,
    blk_count: usize,
    dir_size: usize,
    flags: u8,
    offsets_base: usize,
    blocks_base: usize,
    after_methods: usize,
}

fn parse_utoc_header(data: &[u8]) -> Result<UtocHeader, String> {
    if data.len() < 144 || &data[0..16] != UTOC_MAGIC {
        return Err("Invalid .utoc header".to_string());
    }
    let hdr_sz = read_u32_le_at(data, 20) as usize;
    let entries = read_u32_le_at(data, 24) as usize;
    let blk_count = read_u32_le_at(data, 28) as usize;
    let blk_entry_sz = read_u32_le_at(data, 32) as usize;
    let method_cnt = read_u32_le_at(data, 36) as usize;
    let method_len = read_u32_le_at(data, 40) as usize;
    let blk_size = read_u32_le_at(data, 44) as u64;
    let dir_size = read_u32_le_at(data, 48) as usize;
    let flags = data[80];
    let seeds = read_u32_le_at(data, 84) as usize;
    let no_hash = read_u32_le_at(data, 96) as usize;
    let offsets_base = hdr_sz + entries * 12;
    let blocks_base = offsets_base + entries * 10 + seeds * 4 + no_hash * 4;
    let after_methods = blocks_base + blk_count * blk_entry_sz + method_cnt * method_len;
    Ok(UtocHeader {
        blk_size,
        blk_count,
        dir_size,
        flags,
        offsets_base,
        blocks_base,
        after_methods,
    })
}

fn local_dir_off(data: &[u8], hdr: &UtocHeader) -> Option<usize> {
    let mut off = hdr.after_methods;
    if (hdr.flags & 0x04) != 0 {
        if off + 4 > data.len() {
            return None;
        }
        let hash_sz = read_u32_le_at(data, off) as usize;
        off += 4 + hash_sz * 2 + hdr.blk_count * 20;
    }
    if off + hdr.dir_size <= data.len() {
        return Some(off);
    }
    if let Some(pos) = data.windows(9).position(|w| w == b"../../../") {
        if pos >= 4 && pos - 4 + hdr.dir_size <= data.len() {
            return Some(pos - 4);
        }
    }
    None
}

fn remote_dir_off(utoc: &mut RemoteManifestFile<'_>, hdr: &UtocHeader) -> Result<u64, String> {
    let mut off = hdr.after_methods as u64;
    if (hdr.flags & 0x04) != 0 {
        let raw4 = utoc.read(off, 4)?;
        if raw4.len() < 4 {
            return Err("Truncated signature hash size".to_string());
        }
        let hash_sz = read_u32_le_at(&raw4, 0) as u64;
        off += 4 + hash_sz * 2 + (hdr.blk_count as u64) * 20;
    }
    if off + (hdr.dir_size as u64) > utoc.size {
        return Err("Directory index offset out of bounds".to_string());
    }
    Ok(off)
}

fn read_fstring_at(buf: &[u8], pos: &mut usize) -> String {
    if *pos + 4 > buf.len() {
        return String::new();
    }
    let n = read_i32_le_at(buf, *pos);
    *pos += 4;
    if n == 0 {
        return String::new();
    }
    if n > 0 {
        let len = n as usize;
        if *pos + len > buf.len() {
            *pos = buf.len();
            return String::new();
        }
        let s = String::from_utf8_lossy(&buf[*pos..*pos + len - 1]).into_owned();
        *pos += len;
        s
    } else {
        let chars = (-n) as usize;
        let bytes = chars * 2;
        if *pos + bytes > buf.len() {
            *pos = buf.len();
            return String::new();
        }
        let u16s: Vec<u16> = (0..chars.saturating_sub(1))
            .map(|i| u16::from_le_bytes([buf[*pos + i * 2], buf[*pos + i * 2 + 1]]))
            .collect();
        *pos += bytes;
        String::from_utf16_lossy(&u16s)
    }
}

fn parse_dir_index(buf: &[u8]) -> HashMap<String, usize> {
    let mut pos = 0usize;
    let mount = read_fstring_at(buf, &mut pos);
    if pos + 4 > buf.len() {
        return HashMap::new();
    }
    let dc = read_i32_le_at(buf, pos).max(0) as usize;
    pos += 4;
    let mut dirs = Vec::with_capacity(dc);
    for _ in 0..dc {
        if pos + 16 > buf.len() {
            break;
        }
        dirs.push((
            read_i32_le_at(buf, pos),
            read_i32_le_at(buf, pos + 4),
            read_i32_le_at(buf, pos + 8),
            read_i32_le_at(buf, pos + 12),
        ));
        pos += 16;
    }
    if pos + 4 > buf.len() {
        return HashMap::new();
    }
    let fc = read_i32_le_at(buf, pos).max(0) as usize;
    pos += 4;
    let mut f_entries = Vec::with_capacity(fc);
    for _ in 0..fc {
        if pos + 12 > buf.len() {
            break;
        }
        f_entries.push((
            read_i32_le_at(buf, pos),
            read_i32_le_at(buf, pos + 4),
            read_i32_le_at(buf, pos + 8),
        ));
        pos += 12;
    }
    if pos + 4 > buf.len() {
        return HashMap::new();
    }
    let sc = read_i32_le_at(buf, pos).max(0) as usize;
    pos += 4;
    let mut strs = Vec::with_capacity(sc);
    for _ in 0..sc {
        strs.push(read_fstring_at(buf, &mut pos));
    }

    let mut files = HashMap::new();
    if dirs.is_empty() {
        return files;
    }
    let mut stack = vec![(0usize, mount)];
    while let Some((di, prefix)) = stack.pop() {
        if di >= dirs.len() {
            continue;
        }
        let (ni, fci, _nsi, ffi) = dirs[di];
        let mut cur = prefix;
        if ni >= 0 && (ni as usize) < strs.len() {
            cur.push_str(&strs[ni as usize]);
            cur.push('/');
        }
        let mut fi = ffi;
        while fi >= 0 && (fi as usize) < f_entries.len() {
            let (fn_i, nf, ud) = f_entries[fi as usize];
            if fn_i >= 0 && (fn_i as usize) < strs.len() && ud >= 0 {
                let mut full = cur.clone();
                full.push_str(&strs[fn_i as usize]);
                files.insert(full, ud as usize);
            }
            if nf == fi {
                break;
            }
            fi = nf;
        }
        let mut ci = fci;
        while ci >= 0 && (ci as usize) < dirs.len() {
            stack.push((ci as usize, cur.clone()));
            let next_ci = dirs[ci as usize].2;
            if next_ci == ci {
                break;
            }
            ci = next_ci;
        }
    }
    files
}

fn decompress_block(
    raw_blk: &[u8],
    b_comp: usize,
    b_raw: usize,
    b_method: u8,
    aes_keys: &[[u8; 32]],
) -> Result<Vec<u8>, String> {
    if b_method == 0 {
        return Ok(raw_blk[..b_raw.min(raw_blk.len())].to_vec());
    }
    let mut blk = &raw_blk[..b_comp.min(raw_blk.len())];
    let decrypted_owned: Vec<u8>;
    if !is_oodle_header(blk) {
        let mut found = None;
        for key in aes_keys {
            let dec = decrypt_ecb(key, raw_blk);
            if is_oodle_header(&dec) {
                found = Some(dec);
                break;
            }
        }
        if let Some(d) = found {
            decrypted_owned = d;
            blk = &decrypted_owned[..b_comp.min(decrypted_owned.len())];
        }
    }
    let mut out = vec![0u8; b_raw];
    let mut ext = Extractor::new();
    let written = ext
        .read_from_slice(blk, &mut out)
        .map_err(|e| format!("Oodle decompress failed: {e:?}"))?;
    out.truncate(written);
    Ok(out)
}

fn read_local_entry(
    utoc_data: &[u8],
    hdr: &UtocHeader,
    ucas: &mut File,
    ud: usize,
    aes_keys: &[[u8; 32]],
) -> Result<Vec<u8>, String> {
    let ol_off = hdr.offsets_base + ud * 10;
    if ol_off + 10 > utoc_data.len() {
        return Err("Entry offset out of bounds".to_string());
    }
    let offset = read_u40_be_at(utoc_data, ol_off);
    let length = read_u40_be_at(utoc_data, ol_off + 5);
    if length == 0 {
        return Ok(Vec::new());
    }
    let first_blk = offset / hdr.blk_size;
    let last_blk = (offset + length - 1) / hdr.blk_size;
    let in_blk_off = (offset % hdr.blk_size) as usize;
    let mut out = Vec::with_capacity((length as usize) + hdr.blk_size as usize);
    for bi in first_blk..=last_blk {
        let bo = hdr.blocks_base + (bi as usize) * 12;
        if bo + 12 > utoc_data.len() {
            return Err("Compression block entry out of bounds".to_string());
        }
        let braw = &utoc_data[bo..bo + 12];
        let b_off = read_u40_le_at(braw, 0);
        let b_comp = read_u24_le_at(braw, 5);
        let b_raw = read_u24_le_at(braw, 8);
        let b_method = braw[11];
        ucas.seek(SeekFrom::Start(b_off))
            .map_err(|e| e.to_string())?;
        let read_len = if b_method == 0 {
            b_raw
        } else {
            (b_comp + 15) & !15
        };
        let mut raw_blk = vec![0u8; read_len];
        ucas.read_exact(&mut raw_blk).map_err(|e| e.to_string())?;
        let dec = decompress_block(&raw_blk, b_comp, b_raw, b_method, aes_keys)?;
        out.extend_from_slice(&dec);
    }
    let end = (in_blk_off + length as usize).min(out.len());
    Ok(out[in_blk_off..end].to_vec())
}

struct RemoteManifestFile<'a> {
    size: u64,
    parts: Vec<ChunkPart>,
    manifest: &'a Manifest,
    bases: &'a [String],
    cache: HashMap<u128, Vec<u8>>,
}

impl<'a> RemoteManifestFile<'a> {
    fn new(fm: &FileManifest, manifest: &'a Manifest, bases: &'a [String]) -> Self {
        let mut parts = fm.chunk_parts.clone();
        parts.sort_by_key(|p| p.file_offset);
        Self {
            size: fm.file_size,
            parts,
            manifest,
            bases,
            cache: HashMap::new(),
        }
    }

    fn get_chunk(&mut self, guid_num: u128) -> Result<&[u8], String> {
        if !self.cache.contains_key(&guid_num) {
            let meta = self
                .manifest
                .get_chunk(guid_num)
                .ok_or_else(|| "Remote chunk metadata missing".to_string())?;
            let data = fetch_chunk(meta, self.bases)?;
            self.cache.insert(guid_num, data);
        }
        self.cache
            .get(&guid_num)
            .map(Vec::as_slice)
            .ok_or_else(|| "Chunk cache lookup failed".to_string())
    }

    fn read(&mut self, offset: u64, length: usize) -> Result<Vec<u8>, String> {
        if length == 0 || offset >= self.size {
            return Ok(Vec::new());
        }
        let end = (offset + length as u64).min(self.size);
        let mut out = Vec::with_capacity((end - offset) as usize);
        let mut idx = self
            .parts
            .partition_point(|cp| cp.file_offset <= offset)
            .saturating_sub(1);
        let mut pos = offset;
        while idx < self.parts.len() && pos < end {
            let cp = self.parts[idx].clone();
            let cp_end = cp.file_offset + cp.size as u64;
            if cp_end <= pos {
                idx += 1;
                continue;
            }
            if cp.file_offset >= end {
                break;
            }
            let chunk_data = self.get_chunk(cp.guid_num)?;
            let take_start = (pos - cp.file_offset) as usize;
            let take_end = (cp.size as u64).min(end - cp.file_offset) as usize;
            let c_start = cp.offset as usize + take_start;
            let c_end = cp.offset as usize + take_end;
            if c_end > chunk_data.len() {
                return Err("Remote chunk slice out of bounds".to_string());
            }
            out.extend_from_slice(&chunk_data[c_start..c_end]);
            pos += (take_end - take_start) as u64;
            idx += 1;
        }
        Ok(out)
    }
}

fn read_remote_entry(
    utoc_r: &mut RemoteManifestFile<'_>,
    ucas_r: &mut RemoteManifestFile<'_>,
    hdr: &UtocHeader,
    ud: usize,
    aes_keys: &[[u8; 32]],
) -> Result<Vec<u8>, String> {
    let raw10 = utoc_r.read((hdr.offsets_base + ud * 10) as u64, 10)?;
    if raw10.len() < 10 {
        return Err("Remote offset entry truncated".to_string());
    }
    let offset = read_u40_be_at(&raw10, 0);
    let length = read_u40_be_at(&raw10, 5);
    if length == 0 {
        return Ok(Vec::new());
    }
    let first_blk = offset / hdr.blk_size;
    let last_blk = (offset + length - 1) / hdr.blk_size;
    let in_blk_off = (offset % hdr.blk_size) as usize;
    let mut out = Vec::with_capacity((length as usize) + hdr.blk_size as usize);
    for bi in first_blk..=last_blk {
        let braw = utoc_r.read((hdr.blocks_base + (bi as usize) * 12) as u64, 12)?;
        if braw.len() < 12 {
            return Err("Remote block entry truncated".to_string());
        }
        let b_off = read_u40_le_at(&braw, 0);
        let b_comp = read_u24_le_at(&braw, 5);
        let b_raw = read_u24_le_at(&braw, 8);
        let b_method = braw[11];
        let read_len = if b_method == 0 {
            b_raw
        } else {
            (b_comp + 15) & !15
        };
        let raw_blk = ucas_r.read(b_off, read_len)?;
        let dec = decompress_block(&raw_blk, b_comp, b_raw, b_method, aes_keys)?;
        out.extend_from_slice(&dec);
    }
    let end = (in_blk_off + length as usize).min(out.len());
    Ok(out[in_blk_off..end].to_vec())
}

fn find_bytes(hay: &[u8], needle: &[u8]) -> bool {
    hay.windows(needle.len()).any(|w| w == needle)
}

fn parse_texture_info(uasset: &[u8]) -> Option<(&'static str, u32, u32, usize)> {
    let fmt = if find_bytes(uasset, b"PF_BC7") {
        "PF_BC7"
    } else if find_bytes(uasset, b"PF_DXT5") {
        "PF_DXT5"
    } else if find_bytes(uasset, b"PF_DXT1") {
        "PF_DXT1"
    } else if find_bytes(uasset, b"PF_B8G8R8A8") {
        "PF_B8G8R8A8"
    } else if find_bytes(uasset, b"PF_R8G8B8A8") {
        "PF_R8G8B8A8"
    } else {
        return None;
    };

    let bpp_half = match fmt {
        "PF_DXT1" => 1usize,
        "PF_DXT5" | "PF_BC7" => 2usize,
        _ => 8usize,
    };

    let limit = uasset.len().min(1600);
    let mut best = None;
    if limit >= 12 {
        for off in 0..=(limit - 12) {
            let w = read_u32_le_at(uasset, off);
            let h = read_u32_le_at(uasset, off + 4);
            let z = read_u32_le_at(uasset, off + 8);
            if z == 1 && (64..=8192).contains(&w) && (64..=8192).contains(&h) {
                let w_ok = w.is_power_of_two() || matches!(w, 1920 | 1280 | 1600 | 2560 | 3840);
                let h_ok = h.is_power_of_two() || matches!(h, 1080 | 720 | 900 | 1440 | 2160);
                if w_ok && h_ok {
                    let expected = ((w as usize) * (h as usize) * bpp_half) / 2;
                    best = Some((fmt, w, h, expected));
                }
            }
        }
    }
    best
}

fn decode_texture(fmt: &str, w: u32, h: u32, raw: &[u8]) -> Result<RgbImage, String> {
    let px_count = (w as usize) * (h as usize);
    let mut img = RgbImage::new(w, h);
    match fmt {
        "PF_DXT1" => {
            let mut out = vec![0u32; px_count];
            texture2ddecoder::decode_bc1(raw, w as usize, h as usize, &mut out)
                .map_err(|e| format!("BC1 decode error: {e}"))?;
            for (i, &argb) in out.iter().enumerate() {
                let x = (i as u32) % w;
                let y = (i as u32) / w;
                let r = ((argb >> 16) & 0xFF) as u8;
                let g = ((argb >> 8) & 0xFF) as u8;
                let b = (argb & 0xFF) as u8;
                img.put_pixel(x, y, Rgb([r, g, b]));
            }
        }
        "PF_DXT5" => {
            let mut out = vec![0u32; px_count];
            texture2ddecoder::decode_bc3(raw, w as usize, h as usize, &mut out)
                .map_err(|e| format!("BC3 decode error: {e}"))?;
            for (i, &argb) in out.iter().enumerate() {
                let x = (i as u32) % w;
                let y = (i as u32) / w;
                let r = ((argb >> 16) & 0xFF) as u8;
                let g = ((argb >> 8) & 0xFF) as u8;
                let b = (argb & 0xFF) as u8;
                img.put_pixel(x, y, Rgb([r, g, b]));
            }
        }
        "PF_BC7" => {
            let mut out = vec![0u32; px_count];
            texture2ddecoder::decode_bc7(raw, w as usize, h as usize, &mut out)
                .map_err(|e| format!("BC7 decode error: {e}"))?;
            for (i, &argb) in out.iter().enumerate() {
                let x = (i as u32) % w;
                let y = (i as u32) / w;
                let r = ((argb >> 16) & 0xFF) as u8;
                let g = ((argb >> 8) & 0xFF) as u8;
                let b = (argb & 0xFF) as u8;
                img.put_pixel(x, y, Rgb([r, g, b]));
            }
        }
        "PF_B8G8R8A8" => {
            for y in 0..h {
                for x in 0..w {
                    let i = ((y * w + x) * 4) as usize;
                    if i + 3 < raw.len() {
                        img.put_pixel(x, y, Rgb([raw[i + 2], raw[i + 1], raw[i]]));
                    }
                }
            }
        }
        "PF_R8G8B8A8" => {
            for y in 0..h {
                for x in 0..w {
                    let i = ((y * w + x) * 4) as usize;
                    if i + 3 < raw.len() {
                        img.put_pixel(x, y, Rgb([raw[i], raw[i + 1], raw[i + 2]]));
                    }
                }
            }
        }
        _ => return Err(format!("Unsupported texture format: {fmt}")),
    }
    Ok(img)
}

fn frame_keyart(img: RgbImage, asset_name: &str) -> RgbImage {
    let (w, h) = img.dimensions();
    if asset_name.to_lowercase().contains("fort_load_seasonkeyart") && w >= 1800 && h >= 900 {
        let sx = w as f32 / 2048.0;
        let sy = h as f32 / 1024.0;
        let cx = (148.0 * sx) as u32;
        let cy = (74.0 * sy) as u32;
        let cw = ((1896.0 - 148.0) * sx) as u32;
        let ch = ((916.0 - 74.0) * sy) as u32;
        let core = image::imageops::crop_imm(&img, cx, cy, cw, ch).to_image();

        let out_w = 1920u32;
        let out_h = 1080u32;

        let small = image::imageops::resize(&core, 240, 135, FilterType::Triangle);
        let blurred = image::imageops::blur(&small, 14.0);
        let mut canvas = image::imageops::resize(&blurred, out_w, out_h, FilterType::Triangle);

        let fg_w = 1864u32;
        let fg_h = ((ch as f32) * (fg_w as f32) / (cw.max(1) as f32)).round() as u32;
        let fg = image::imageops::resize(&core, fg_w, fg_h.max(1), FilterType::Lanczos3);

        let x0 = (out_w.saturating_sub(fg_w)) / 2;
        let y0 = (out_h.saturating_sub(fg_h)) / 2;

        let fade_y = 68.0f32;
        let fade_x = 42.0f32;
        let half_pi = std::f32::consts::FRAC_PI_2;
        for y in 0..fg_h {
            if y0 + y >= out_h {
                break;
            }
            let mut my = 1.0f32;
            if (y as f32) < fade_y {
                my = my.min((y as f32 / fade_y * half_pi).sin().powf(1.3));
            }
            let by = (fg_h - 1 - y) as f32;
            if by < fade_y {
                my = my.min((by / fade_y * half_pi).sin().powf(1.3));
            }
            for x in 0..fg_w {
                if x0 + x >= out_w {
                    break;
                }
                let mut m = my;
                if (x as f32) < fade_x {
                    m = m.min((x as f32 / fade_x * half_pi).sin().powf(1.2));
                }
                let rx = (fg_w - 1 - x) as f32;
                if rx < fade_x {
                    m = m.min((rx / fade_x * half_pi).sin().powf(1.2));
                }
                let dst = canvas.get_pixel(x0 + x, y0 + y);
                let src = fg.get_pixel(x, y);
                let r = (src[0] as f32 * m + dst[0] as f32 * (1.0 - m)).clamp(0.0, 255.0) as u8;
                let g = (src[1] as f32 * m + dst[1] as f32 * (1.0 - m)).clamp(0.0, 255.0) as u8;
                let b = (src[2] as f32 * m + dst[2] as f32 * (1.0 - m)).clamp(0.0, 255.0) as u8;
                canvas.put_pixel(x0 + x, y0 + y, Rgb([r, g, b]));
            }
        }
        return canvas;
    }
    img
}

fn save_atomic_jpg(img: &RgbImage, out_path: &Path) -> Result<(), String> {
    let mut buf = Vec::new();
    let mut encoder = image::codecs::jpeg::JpegEncoder::new_with_quality(&mut buf, 94);
    encoder
        .encode(
            img.as_raw(),
            img.width(),
            img.height(),
            image::ExtendedColorType::Rgb8,
        )
        .map_err(|e| format!("JPEG encode error: {e}"))?;
    atomic_write_bytes(out_path, &buf).map_err(|e| e.to_string())
}

pub fn sync_keyart(
    install_dir: &str,
    asset_query: &str,
    container_name: &str,
    force: bool,
    manifest_only: bool,
) -> Value {
    let asset = if asset_query.trim().is_empty() {
        "Fort_Load_SeasonKeyArt"
    } else {
        asset_query.trim()
    };
    let container = if container_name.trim().is_empty() {
        "pakchunk0-WindowsClient"
    } else {
        container_name.trim()
    };

    let cdir = cache_dir();
    if asset.starts_with("CID_") || asset.starts_with("Character_") {
        let out_png = cdir.join("login.png");
        if !force && out_png.is_file() {
            return json!({
                "ok": true,
                "updated": false,
                "path": out_png.to_string_lossy(),
                "source": "cache",
                "asset": asset,
            });
        }
        return match skin_portrait(install_dir, asset, &out_png) {
            Ok(source) => json!({
                "ok": true,
                "updated": true,
                "path": out_png.to_string_lossy(),
                "source": source,
                "asset": asset,
            }),
            Err(e) => json!({
                "ok": false,
                "updated": false,
                "error": e,
            }),
        };
    }

    let out_jpg = cdir.join("manifest_keyart.jpg");
    let meta_json = cdir.join("manifest_keyart.json");

    if !manifest_only && !install_dir.trim().is_empty() {
        match try_local(
            Path::new(install_dir.trim()),
            asset,
            container,
            force,
            &out_jpg,
            &meta_json,
        ) {
            Ok(Some(v)) => return v,
            Ok(None) => {}
            Err(_) => {}
        }
    }

    match try_manifest_cdn(asset, container, &out_jpg, &meta_json) {
        Ok(v) => v,
        Err(e) => json!({
            "ok": false,
            "updated": false,
            "error": e,
        }),
    }
}

fn try_local(
    install_dir: &Path,
    asset_query: &str,
    container_name: &str,
    force: bool,
    out_jpg: &Path,
    meta_json: &Path,
) -> Result<Option<Value>, String> {
    let paks = install_dir
        .join("FortniteGame")
        .join("Content")
        .join("Paks");
    let utoc = paks.join(format!("{container_name}.utoc"));
    let ucas = paks.join(format!("{container_name}.ucas"));
    if !utoc.is_file() || !ucas.is_file() {
        return Ok(None);
    }
    let meta_fs = fs::metadata(&utoc).map_err(|e| e.to_string())?;
    let utoc_size = meta_fs.len();
    let utoc_mtime = meta_fs
        .modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_secs())
        .unwrap_or(0);

    let saved = read_json::<KeyArtMeta>(meta_json).unwrap_or_default();
    if !force
        && out_jpg.is_file()
        && saved.frame_ver == KEYART_FRAME_VER
        && saved.asset == asset_query
        && saved.container == container_name
        && saved.source == "local_game"
        && saved.utoc_size == utoc_size
        && saved.utoc_mtime == utoc_mtime
    {
        return Ok(Some(json!({
            "ok": true,
            "updated": false,
            "source": "cache",
            "path": out_jpg.to_string_lossy(),
            "asset": asset_query,
        })));
    }

    let utoc_data = fs::read(&utoc).map_err(|e| e.to_string())?;
    let hdr = parse_utoc_header(&utoc_data)?;
    if hdr.dir_size == 0 {
        return Ok(None);
    }
    let Some(dir_off) = local_dir_off(&utoc_data, &hdr) else {
        return Ok(None);
    };
    let mut aes_cache: Option<Vec<[u8; 32]>> = None;
    let files = read_dir_index(&utoc_data[dir_off..dir_off + hdr.dir_size], &mut aes_cache);
    let q = asset_query.to_lowercase();
    let mut matches: Vec<&String> = files
        .keys()
        .filter(|p| p.to_lowercase().contains(&q) && p.to_lowercase().ends_with(".uasset"))
        .collect();
    matches.sort();
    let target = match matches.first() {
        Some(t) => (*t).clone(),
        None => return Ok(None),
    };

    let aes_keys = Vec::new();
    let mut ucas_fh = File::open(&ucas).map_err(|e| e.to_string())?;
    let uasset = match read_local_entry(&utoc_data, &hdr, &mut ucas_fh, files[&target], &aes_keys) {
        Ok(b) => b,
        Err(_) => {
            let fetched = fetch_aes_keys();
            read_local_entry(&utoc_data, &hdr, &mut ucas_fh, files[&target], &fetched)?
        }
    };
    let (fmt, w, h, expected) = match parse_texture_info(&uasset) {
        Some(info) => info,
        None => return Ok(None),
    };
    let ubulk_path = format!("{}.ubulk", &target[..target.len() - 7]);
    let raw_pixels = if let Some(&ub_ud) = files.get(&ubulk_path) {
        let ub =
            read_local_entry(&utoc_data, &hdr, &mut ucas_fh, ub_ud, &aes_keys).unwrap_or_default();
        if ub.len() >= expected {
            ub[..expected].to_vec()
        } else if uasset.len() >= expected {
            uasset[uasset.len() - expected..].to_vec()
        } else {
            return Ok(None);
        }
    } else if uasset.len() >= expected {
        uasset[uasset.len() - expected..].to_vec()
    } else {
        return Ok(None);
    };

    let img = decode_texture(fmt, w, h, &raw_pixels)?;
    let stem = Path::new(&target)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or(asset_query);
    let framed = frame_keyart(img, stem);
    save_atomic_jpg(&framed, out_jpg)?;
    let _ = atomic_write_json(
        meta_json,
        &KeyArtMeta {
            frame_ver: KEYART_FRAME_VER,
            asset: asset_query.to_string(),
            container: container_name.to_string(),
            virtual_path: target.clone(),
            source: "local_game".to_string(),
            utoc_size,
            utoc_mtime,
            size: format!("{}x{}", framed.width(), framed.height()),
        },
    );
    Ok(Some(json!({
        "ok": true,
        "updated": true,
        "source": "local_game",
        "path": out_jpg.to_string_lossy(),
        "asset": stem,
    })))
}

fn try_manifest_cdn(
    asset_query: &str,
    container_name: &str,
    out_jpg: &Path,
    meta_json: &Path,
) -> Result<Value, String> {
    let info = fetch_latest_manifest_info()?;
    let utoc_name = format!("FortniteGame/Content/Paks/{container_name}.utoc");
    let ucas_name = format!("FortniteGame/Content/Paks/{container_name}.ucas");

    let mut utoc_fm = None;
    let mut ucas_fm = None;
    for fm in &info.manifest.files {
        let norm = fm.filename.replace('\\', "/");
        if norm == utoc_name {
            utoc_fm = Some(fm);
        } else if norm == ucas_name {
            ucas_fm = Some(fm);
        }
    }
    let utoc_fm = utoc_fm.ok_or_else(|| format!("Container not found in manifest: {utoc_name}"))?;
    let ucas_fm = ucas_fm.ok_or_else(|| format!("Container not found in manifest: {ucas_name}"))?;

    let mut utoc_r = RemoteManifestFile::new(utoc_fm, &info.manifest, &info.base_urls);
    let mut ucas_r = RemoteManifestFile::new(ucas_fm, &info.manifest, &info.base_urls);

    let hdr_bytes = utoc_r.read(0, 144)?;
    let hdr = parse_utoc_header(&hdr_bytes)?;
    let dir_off = remote_dir_off(&mut utoc_r, &hdr)?;
    let dir_buf = utoc_r.read(dir_off, hdr.dir_size)?;
    let mut aes_cache: Option<Vec<[u8; 32]>> = None;
    let files = read_dir_index(&dir_buf, &mut aes_cache);

    let q = asset_query.to_lowercase();
    let mut matches: Vec<&String> = files
        .keys()
        .filter(|p| p.to_lowercase().contains(&q) && p.to_lowercase().ends_with(".uasset"))
        .collect();
    matches.sort();
    let target = matches
        .first()
        .ok_or_else(|| format!("Asset '{asset_query}' not found in {container_name}"))?
        .to_string();

    let aes_keys = fetch_aes_keys();
    let uasset = read_remote_entry(&mut utoc_r, &mut ucas_r, &hdr, files[&target], &aes_keys)?;
    let (fmt, w, h, expected) = parse_texture_info(&uasset)
        .ok_or_else(|| format!("Could not parse texture info from {target}"))?;

    let ubulk_path = format!("{}.ubulk", &target[..target.len() - 7]);
    let raw_pixels = if let Some(&ub_ud) = files.get(&ubulk_path) {
        let ub = read_remote_entry(&mut utoc_r, &mut ucas_r, &hdr, ub_ud, &aes_keys)?;
        if ub.len() >= expected {
            ub[..expected].to_vec()
        } else if uasset.len() >= expected {
            uasset[uasset.len() - expected..].to_vec()
        } else {
            return Err("Insufficient pixel bytes for remote texture".to_string());
        }
    } else if uasset.len() >= expected {
        uasset[uasset.len() - expected..].to_vec()
    } else {
        return Err("Insufficient pixel bytes for remote texture".to_string());
    };

    let img = decode_texture(fmt, w, h, &raw_pixels)?;
    let stem = Path::new(&target)
        .file_stem()
        .and_then(|s| s.to_str())
        .unwrap_or(asset_query);
    let framed = frame_keyart(img, stem);
    save_atomic_jpg(&framed, out_jpg)?;
    let _ = atomic_write_json(
        meta_json,
        &KeyArtMeta {
            frame_ver: KEYART_FRAME_VER,
            asset: asset_query.to_string(),
            container: container_name.to_string(),
            virtual_path: target.clone(),
            source: "manifest_cdn".to_string(),
            utoc_size: 0,
            utoc_mtime: 0,
            size: format!("{}x{}", framed.width(), framed.height()),
        },
    );
    Ok(json!({
        "ok": true,
        "updated": true,
        "source": "manifest_cdn",
        "path": out_jpg.to_string_lossy(),
        "asset": stem,
    }))
}

fn read_dir_index(raw_dir: &[u8], aes_keys: &mut Option<Vec<[u8; 32]>>) -> HashMap<String, usize> {
    if raw_dir.len() >= 7 && &raw_dir[4..7] == b"../" {
        return parse_dir_index(raw_dir);
    }
    if raw_dir.len() >= 16 {
        let keys = aes_keys.get_or_insert_with(fetch_aes_keys);
        for key in keys.iter() {
            let dec = decrypt_ecb(key, raw_dir);
            if dec.len() >= 7 && &dec[4..7] == b"../" {
                return parse_dir_index(&dec);
            }
        }
    }
    parse_dir_index(raw_dir)
}

#[derive(Default)]
struct IconRef {
    stems: Vec<String>,
    paths: Vec<String>,
}

fn read_icon_ref(uasset: &[u8]) -> IconRef {
    let mut stems: Vec<String> = Vec::new();
    let mut paths: Vec<String> = Vec::new();
    let ascii: Vec<u8> = uasset
        .iter()
        .map(|&b| {
            if b.is_ascii_graphic() {
                b.to_ascii_lowercase()
            } else {
                b' '
            }
        })
        .collect();
    let low = std::str::from_utf8(&ascii).unwrap_or("");
    let marker = "/icons/heroes/athena/soldier/";
    let mut pos = 0usize;
    while let Some(rel) = low[pos..].find(marker) {
        let m = pos + rel;
        pos = m + marker.len();
        let pre = &low[..m];
        let start = pre
            .rfind("/brcosmetics/")
            .or_else(|| pre.rfind("/game/"))
            .or_else(|| pre.rfind("/offercatalog/"));
        let Some(s0) = start else {
            continue;
        };
        let rest = &uasset[m + marker.len()..];
        let mut end = 0usize;
        let mut saw_season = false;
        for (idx, &b) in rest.iter().enumerate() {
            if b == b'/' {
                if !saw_season
                    && idx > 1
                    && idx <= 6
                    && (rest[0] == b's' || rest[0] == b'S')
                    && rest[1..idx].iter().all(|c| c.is_ascii_digit())
                {
                    saw_season = true;
                    end = idx + 1;
                    continue;
                }
                break;
            }
            if b.is_ascii_alphanumeric() || b == b'_' || b == b'-' {
                end = idx + 1;
            } else {
                break;
            }
        }
        if end == 0 {
            continue;
        }
        let Ok(full) = std::str::from_utf8(&uasset[s0..m + marker.len() + end]) else {
            continue;
        };
        let stem = full.rsplit('/').next().unwrap_or("");
        let norm = stem.to_lowercase().replace('-', "_");
        if !norm.starts_with("t_soldier_") || norm.contains("variant") || norm.contains("style") {
            continue;
        }
        let compact = norm.replace('_', "");
        if stems.is_empty() {
            stems.push(compact);
            paths.push(full.to_string());
        } else if stems.len() == 1 && compact == format!("{}l", stems[0]) {
            stems.push(compact);
            paths.insert(0, full.to_string());
            break;
        } else {
            break;
        }
    }
    IconRef { stems, paths }
}

fn find_base_icon(
    install_dir: &Path,
    skin_id: &str,
    aes_keys: &mut Option<Vec<[u8; 32]>>,
) -> IconRef {
    let paks = install_dir
        .join("FortniteGame")
        .join("Content")
        .join("Paks");
    let utoc = paks.join("pakchunk30-WindowsClient.utoc");
    let ucas = paks.join("pakchunk30-WindowsClient.ucas");
    if !utoc.is_file() || !ucas.is_file() {
        return IconRef::default();
    }
    let utoc_data = match fs::read(&utoc) {
        Ok(d) => d,
        Err(_) => return IconRef::default(),
    };
    let hdr = match parse_utoc_header(&utoc_data) {
        Ok(h) => h,
        Err(_) => return IconRef::default(),
    };
    if hdr.dir_size == 0 {
        return IconRef::default();
    }
    let Some(dir_off) = local_dir_off(&utoc_data, &hdr) else {
        return IconRef::default();
    };
    let files = read_dir_index(&utoc_data[dir_off..dir_off + hdr.dir_size], aes_keys);
    let low = skin_id.to_lowercase().replace('-', "_");
    let target = format!("{low}.uasset");
    let mut ucas_fh = match File::open(&ucas) {
        Ok(f) => f,
        Err(_) => return IconRef::default(),
    };
    let empty_keys: Vec<[u8; 32]> = Vec::new();
    for (path, &idx) in &files {
        let fname = Path::new(path)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or("")
            .to_lowercase()
            .replace('-', "_");
        if fname == target {
            let keys = aes_keys.as_deref().unwrap_or(&empty_keys);
            if let Ok(uasset) = read_local_entry(&utoc_data, &hdr, &mut ucas_fh, idx, keys) {
                let icon = read_icon_ref(&uasset);
                if !icon.stems.is_empty() {
                    return icon;
                }
            }
        }
    }
    IconRef::default()
}

struct IasToc<'a> {
    data: &'a [u8],
    dir: &'a str,
    parts: usize,
    entries: usize,
    blocks: usize,
    blk_sz: usize,
}

impl<'a> IasToc<'a> {
    fn read_chunk(&self, idx: usize, aes: &mut Option<Vec<[u8; 32]>>) -> Result<Vec<u8>, String> {
        let e = self.entries + idx * 36;
        if e + 36 > self.data.len() {
            return Err("IAS entry out of bounds".to_string());
        }
        let part_idx = read_u32_le_at(self.data, e + 12) as usize;
        let part_off = read_u32_le_at(self.data, e + 16);
        let raw_sz = read_u32_le_at(self.data, e + 20) as usize;
        let enc_sz = read_u32_le_at(self.data, e + 24);
        let b0 = read_u32_le_at(self.data, e + 28);
        let b1 = read_u32_le_at(self.data, e + 32);

        let p = self.parts + part_idx * 24;
        if p + 24 > self.data.len() {
            return Err("IAS partition out of bounds".to_string());
        }
        let hash = hex::encode(&self.data[p..p + 20]);
        let buf = get_ias_part(self.dir, &hash, part_off, enc_sz)?;

        let mut out = Vec::with_capacity(raw_sz);
        if (b0 >> 31) == 0 {
            let comp = (b0 & 0x7FFF_FFFF) as usize;
            if comp == raw_sz {
                out.extend_from_slice(&buf[..raw_sz.min(buf.len())]);
            } else {
                let keys = aes.as_deref().unwrap_or(&[]);
                let dec = match decompress_block(&buf, comp, raw_sz, 1, keys) {
                    Ok(d) => d,
                    Err(_) => {
                        let fetched = aes.get_or_insert_with(fetch_aes_keys);
                        decompress_block(&buf, comp, raw_sz, 1, fetched)?
                    }
                };
                out.extend_from_slice(&dec);
            }
        } else {
            let first = (b0 & 0x7FFF_FFFF) as usize;
            let count = b1 as usize;
            let mut cur = 0usize;
            let mut rem = raw_sz;
            for k in 0..count {
                let bs = self.blocks + (first + k) * 4;
                if bs + 4 > self.data.len() {
                    return Err("IAS block out of bounds".to_string());
                }
                let comp = read_u32_le_at(self.data, bs) as usize;
                let aligned = (comp + 15) & !15;
                if cur + aligned > buf.len() {
                    return Err("IAS block truncated".to_string());
                }
                let raw_blk = rem.min(self.blk_sz);
                let slice = &buf[cur..cur + aligned];
                if comp == raw_blk {
                    out.extend_from_slice(&slice[..raw_blk]);
                } else {
                    let keys = aes.as_deref().unwrap_or(&[]);
                    let dec = match decompress_block(slice, comp, raw_blk, 1, keys) {
                        Ok(d) => d,
                        Err(_) => {
                            let fetched = aes.get_or_insert_with(fetch_aes_keys);
                            decompress_block(slice, comp, raw_blk, 1, fetched)?
                        }
                    };
                    out.extend_from_slice(&dec);
                }
                cur += aligned;
                rem = rem.saturating_sub(raw_blk);
            }
        }
        Ok(out)
    }
}

fn get_ias_part(dir: &str, hash: &str, off: u32, len: u32) -> Result<Vec<u8>, String> {
    if len == 0 {
        return Err("Empty IAS chunk".to_string());
    }
    let client = http_client(15);
    let range = format!("bytes={}-{}", off, (off as u64) + (len as u64) - 1);
    let suffix = format!("/{dir}/chunks/{}/{hash}.iopart", &hash[..2]);
    let mut last_err = "IAS request failed".to_string();
    for host in IAS_HOSTS {
        let url = format!("{host}{suffix}");
        match client
            .get(&url)
            .header("Range", &range)
            .timeout(Duration::from_secs(15))
            .send()
        {
            Ok(resp) if resp.status().is_success() => {
                if let Ok(bytes) = resp.bytes() {
                    if bytes.len() >= len as usize {
                        return Ok(bytes[..len as usize].to_vec());
                    }
                }
            }
            Ok(resp) => last_err = format!("HTTP {}", resp.status()),
            Err(e) => last_err = e.to_string(),
        }
    }
    Err(last_err)
}

const IAS_TOCS: [&str; 3] = [
    "pakchunk100iad-WindowsClient.uondemandtoc",
    "pakchunk100fatiad-WindowsClient.uondemandtoc",
    "pakchunk30ondemand-WindowsClient.uondemandtoc",
];

fn ias_skin_from_toc(
    name: &str,
    data: &[u8],
    ids: &[u64],
    out_path: &Path,
    aes: &mut Option<Vec<[u8; 32]>>,
) -> Result<Option<String>, String> {
    if data.len() < 256 || &data[..16] != IAS_MAGIC {
        return Ok(None);
    }
    let major = u16::from_le_bytes([data[16], data[17]]);
    let minor = u16::from_le_bytes([data[18], data[19]]);
    if major != 1 || minor < 2 {
        return Ok(None);
    }
    let dir_off = read_u32_le_at(data, 48) as usize;
    let dir_len = read_u32_le_at(data, 52) as usize;
    let str_len = read_u32_le_at(data, 72) as usize;
    let cont_cnt = read_u32_le_at(data, 76) as usize;
    if 128 + dir_off + dir_len > data.len() || 128 + str_len + cont_cnt * 128 > data.len() {
        return Ok(None);
    }
    let dir = String::from_utf8_lossy(&data[128 + dir_off..128 + dir_off + dir_len]);
    let saved = 128 + str_len + cont_cnt * 128;

    for ci in 0..cont_cnt {
        let c = 128 + str_len + ci * 128;
        let data_off = read_u32_le_at(data, c + 36) as usize;
        let chunk_cnt = read_u32_le_at(data, c + 44) as usize;
        let blk_sz = read_u32_le_at(data, c + 52) as usize;
        let part_cnt = read_u32_le_at(data, c + 92) as usize;
        let parts = saved + data_off;
        let cids = parts + part_cnt * 24;
        let entries = cids + chunk_cnt * 12;
        let blocks = entries + chunk_cnt * 36;
        if blocks > data.len() {
            continue;
        }
        let toc = IasToc {
            data,
            dir: &dir,
            parts,
            entries,
            blocks,
            blk_sz,
        };
        for &id in ids {
            let id_b = id.to_le_bytes();
            let mut ua = None;
            let mut ub = None;
            for i in 0..chunk_cnt {
                let o = cids + i * 12;
                if data[o..o + 8] == id_b {
                    match data[o + 11] {
                        1 => ua = Some(i),
                        2 => ub = Some(i),
                        _ => {}
                    }
                }
            }
            let Some(ua_i) = ua else {
                continue;
            };
            let uasset = match toc.read_chunk(ua_i, aes) {
                Ok(b) => b,
                Err(_) => continue,
            };
            let (fmt, w, h, expected) = match parse_texture_info(&uasset) {
                Some(info) => info,
                None => continue,
            };
            let pixels = if let Some(ub_i) = ub {
                let bulk = toc.read_chunk(ub_i, aes).unwrap_or_default();
                if bulk.len() >= expected {
                    bulk[..expected].to_vec()
                } else if let Some(inline) = inline_mip(&uasset, w, h, expected) {
                    inline
                } else {
                    continue;
                }
            } else if let Some(inline) = inline_mip(&uasset, w, h, expected) {
                inline
            } else {
                continue;
            };
            let img = decode_texture_rgba(fmt, w, h, &pixels)?;
            save_avatar_png(img, out_path, false)?;
            return Ok(Some(format!("ondemand:{name}")));
        }
    }
    Ok(None)
}

fn ias_skin(
    install_dir: &Path,
    paths: &[String],
    out_path: &Path,
    aes: &mut Option<Vec<[u8; 32]>>,
) -> Result<Option<String>, String> {
    if paths.is_empty() {
        return Ok(None);
    }
    let paks = install_dir
        .join("FortniteGame")
        .join("Content")
        .join("Paks");
    let ids: Vec<u64> = paths.iter().map(|p| pkg_id(p)).collect();

    for name in &IAS_TOCS {
        let path = paks.join(name);
        if !path.is_file() {
            continue;
        }
        let data = match fs::read(&path) {
            Ok(d) => d,
            Err(_) => continue,
        };
        if let Some(src) = ias_skin_from_toc(name, &data, &ids, out_path, aes)? {
            return Ok(Some(src));
        }
    }
    Ok(None)
}

fn ias_skin_paths(skin_id: &str, extra_paths: &[String]) -> Vec<String> {
    let mut paths: Vec<String> = extra_paths.to_vec();
    let trimmed = skin_id.trim();
    if trimmed.is_empty() {
        return paths;
    }
    let low = trimmed.to_lowercase();
    let stem = low
        .strip_prefix("character_")
        .or_else(|| low.strip_prefix("cid_"))
        .or_else(|| low.strip_prefix("hid_"))
        .unwrap_or(&low);
    let prefixes = [
        "/BRCosmetics/UI/Foundation/Textures/Icons/Heroes/Athena/Soldier",
        "/Game/UI/Foundation/Textures/Icons/Heroes/Athena/Soldier",
    ];
    let names = [
        format!("T_Soldier_{low}"),
        format!("T_Soldier_{low}_L"),
        format!("T-Soldier-{low}"),
        format!("T-Soldier-{low}-L"),
        format!("T_Soldier_{stem}"),
        format!("T_Soldier_{stem}_L"),
        format!("T-Soldier-{stem}"),
        format!("T-Soldier-{stem}-L"),
        format!("T_Soldier_HID_{stem}"),
        format!("T_Soldier_HID_{stem}_L"),
        format!("T-Soldier-HID-{stem}"),
        format!("T-Soldier-HID-{stem}-L"),
        format!("T_AthenaSoldiers_{low}"),
        format!("T-AthenaSoldiers-{low}"),
        format!("T_AthenaSoldiers_{stem}"),
        format!("T-AthenaSoldiers-{stem}"),
    ];
    for prefix in &prefixes {
        for n in &names {
            let full = format!("{prefix}/{n}");
            if !paths.contains(&full) {
                paths.push(full);
            }
        }
    }
    paths
}

fn ias_skin_manifest(
    skin_id: &str,
    extra_paths: &[String],
    out_path: &Path,
    aes: &mut Option<Vec<[u8; 32]>>,
) -> Result<Option<String>, String> {
    let paths = ias_skin_paths(skin_id, extra_paths);
    if paths.is_empty() {
        return Ok(None);
    }
    let ids: Vec<u64> = paths.iter().map(|p| pkg_id(p)).collect();
    let info = fetch_latest_manifest_info()?;
    let cache_dir = out_path
        .parent()
        .unwrap_or_else(|| Path::new("."))
        .join("tocs");
    let _ = fs::create_dir_all(&cache_dir);
    let ver_file = cache_dir.join("version.txt");
    let cached_ver = fs::read_to_string(&ver_file).unwrap_or_default();
    let ver_matches = cached_ver.trim() == info.manifest.meta.build_version.trim();

    for name in &IAS_TOCS {
        let cached_path = cache_dir.join(name);
        let data = if ver_matches && cached_path.is_file() {
            match fs::read(&cached_path) {
                Ok(d) if !d.is_empty() => d,
                _ => continue,
            }
        } else {
            let target = format!("FortniteGame/Content/Paks/{name}");
            let Some(fm) = info
                .manifest
                .files
                .iter()
                .find(|f| f.filename.replace('\\', "/") == target)
            else {
                continue;
            };
            if fm.file_size == 0 || fm.file_size > 128 * 1024 * 1024 {
                continue;
            }
            let mut reader = RemoteManifestFile::new(fm, &info.manifest, &info.base_urls);
            let Ok(d) = reader.read(0, fm.file_size as usize) else {
                continue;
            };
            let _ = fs::write(&cached_path, &d);
            let _ = fs::write(&ver_file, &info.manifest.meta.build_version);
            d
        };

        if let Some(src) = ias_skin_from_toc(name, &data, &ids, out_path, aes)? {
            return Ok(Some(format!("manifest-{src}")));
        }
    }
    Ok(None)
}

fn best_hero_icon(
    files: &HashMap<String, usize>,
    skin_id: &str,
    resolved_stems: &[String],
    portrait: bool,
    exact_only: bool,
) -> Option<String> {
    let low = skin_id.to_lowercase().replace('-', "_");
    let stem = low
        .strip_prefix("character_")
        .or_else(|| low.strip_prefix("cid_"))
        .or_else(|| low.strip_prefix("hid_"))
        .unwrap_or(&low);
    let stem_compact = stem.replace('_', "");
    let mut exact_names = vec![
        format!("tsoldier{stem_compact}"),
        format!("tsoldier{stem_compact}l"),
        format!("tsoldiercharacter{stem_compact}"),
        format!("tsoldiercharacter{stem_compact}l"),
        format!("tsoldierhid{stem_compact}"),
        format!("tsoldierhid{stem_compact}l"),
        format!("tathenasoldierscid{stem_compact}"),
        format!("tathenasoldiers{stem_compact}"),
        format!("tathenasoldierscid{stem_compact}npclibrary"),
        format!("tathenasoldiers{stem_compact}npclibrary"),
    ];
    for rs in resolved_stems {
        if !exact_names.contains(rs) {
            exact_names.push(rs.clone());
        }
        let with_l = format!("{rs}l");
        if !exact_names.contains(&with_l) {
            exact_names.push(with_l);
        }
    }
    let mut matches: Vec<(i32, &String)> = Vec::new();
    for path in files.keys() {
        let pl = path.to_lowercase().replace('-', "_");
        if !pl.ends_with(".uasset") {
            continue;
        }
        let is_avatar_icon = pl.contains("icons/heroes/athena/soldier");
        let is_full_portrait = pl.contains("athenasoldiers");
        if !is_avatar_icon && !is_full_portrait {
            continue;
        }
        let file_stem = Path::new(&pl)
            .file_stem()
            .and_then(|s| s.to_str())
            .unwrap_or("");
        let file_stem_compact = file_stem.replace('_', "");
        let is_resolved = resolved_stems
            .iter()
            .any(|rs| file_stem_compact == *rs || file_stem_compact == format!("{rs}l"));
        let is_exact = is_resolved || exact_names.contains(&file_stem_compact);
        let is_prefix = !exact_only
            && (file_stem_compact.starts_with(&format!("tsoldier{stem_compact}"))
                || file_stem_compact.starts_with(&format!("tsoldiercharacter{stem_compact}"))
                || file_stem_compact.starts_with(&format!("tsoldierhid{stem_compact}")));
        if is_exact || is_prefix {
            let mut score = if is_avatar_icon && !portrait { 200 } else { 0 };
            if is_resolved {
                score += 250;
            } else if is_exact {
                score += 120;
            } else {
                score += 40;
            }
            if file_stem.ends_with("_l") {
                score += 15;
            }
            if file_stem.contains("gold")
                || file_stem.contains("galaxy")
                || file_stem.contains("ice")
                || file_stem.contains("holo")
                || file_stem.contains("moth")
            {
                score -= 25;
            }
            matches.push((score, path));
        }
    }
    matches.sort_by(|a, b| b.0.cmp(&a.0).then_with(|| a.1.len().cmp(&b.1.len())));
    matches.first().map(|(_, p)| (*p).clone())
}

fn inline_mip(uasset: &[u8], w: u32, h: u32, expected: usize) -> Option<Vec<u8>> {
    if uasset.len() >= expected + 24 {
        let t = uasset.len() - 24;
        if read_u32_le_at(uasset, t) == w
            && read_u32_le_at(uasset, t + 4) == h
            && read_u32_le_at(uasset, t + 8) == 1
        {
            return Some(uasset[t - expected..t].to_vec());
        }
    }
    if uasset.len() >= expected {
        return Some(uasset[uasset.len() - expected..].to_vec());
    }
    None
}

fn decode_texture_rgba(fmt: &str, w: u32, h: u32, raw: &[u8]) -> Result<image::RgbaImage, String> {
    let px_count = (w as usize) * (h as usize);
    let mut img = image::RgbaImage::new(w, h);
    let write_argb = |out: &[u32], dst: &mut image::RgbaImage| {
        for (i, &argb) in out.iter().enumerate() {
            let x = (i as u32) % w;
            let y = (i as u32) / w;
            let a = ((argb >> 24) & 0xFF) as u8;
            let r = ((argb >> 16) & 0xFF) as u8;
            let g = ((argb >> 8) & 0xFF) as u8;
            let b = (argb & 0xFF) as u8;
            dst.put_pixel(x, y, image::Rgba([r, g, b, a]));
        }
    };
    match fmt {
        "PF_DXT1" => {
            let mut out = vec![0u32; px_count];
            texture2ddecoder::decode_bc1(raw, w as usize, h as usize, &mut out)
                .map_err(|e| format!("BC1 decode error: {e}"))?;
            write_argb(&out, &mut img);
        }
        "PF_DXT5" => {
            let mut out = vec![0u32; px_count];
            texture2ddecoder::decode_bc3(raw, w as usize, h as usize, &mut out)
                .map_err(|e| format!("BC3 decode error: {e}"))?;
            write_argb(&out, &mut img);
        }
        "PF_BC7" => {
            let mut out = vec![0u32; px_count];
            texture2ddecoder::decode_bc7(raw, w as usize, h as usize, &mut out)
                .map_err(|e| format!("BC7 decode error: {e}"))?;
            write_argb(&out, &mut img);
        }
        "PF_B8G8R8A8" => {
            for y in 0..h {
                for x in 0..w {
                    let i = ((y * w + x) * 4) as usize;
                    if i + 3 < raw.len() {
                        img.put_pixel(
                            x,
                            y,
                            image::Rgba([raw[i + 2], raw[i + 1], raw[i], raw[i + 3]]),
                        );
                    }
                }
            }
        }
        "PF_R8G8B8A8" => {
            for y in 0..h {
                for x in 0..w {
                    let i = ((y * w + x) * 4) as usize;
                    if i + 3 < raw.len() {
                        img.put_pixel(
                            x,
                            y,
                            image::Rgba([raw[i], raw[i + 1], raw[i + 2], raw[i + 3]]),
                        );
                    }
                }
            }
        }
        _ => return Err(format!("Unsupported texture format: {fmt}")),
    }
    Ok(img)
}

fn write_rgba_png(img: &image::RgbaImage, out_path: &Path) -> Result<(), String> {
    if let Some(parent) = out_path.parent() {
        fs::create_dir_all(parent).map_err(|e| e.to_string())?;
    }
    let mut buf = Vec::new();
    let encoder = image::codecs::png::PngEncoder::new(&mut buf);
    image::ImageEncoder::write_image(
        encoder,
        img.as_raw(),
        img.width(),
        img.height(),
        image::ExtendedColorType::Rgba8,
    )
    .map_err(|e| format!("PNG encode error: {e}"))?;
    atomic_write_bytes(out_path, &buf).map_err(|e| e.to_string())
}

fn save_avatar_png(img: image::RgbaImage, out_path: &Path, crop_upper: bool) -> Result<(), String> {
    let cropped = if crop_upper && img.width() >= 128 && img.height() >= 128 {
        let side = img.width().min(img.height()) / 2;
        let x0 = (img.width().saturating_sub(side)) / 2;
        image::imageops::crop_imm(&img, x0, 0, side, side).to_image()
    } else {
        img
    };
    let resized = if cropped.width() > 128 || cropped.height() > 128 {
        image::imageops::resize(&cropped, 128, 128, FilterType::Lanczos3)
    } else {
        cropped
    };
    write_rgba_png(&resized, out_path)
}

fn save_portrait_png(img: image::RgbaImage, out_path: &Path) -> Result<(), String> {
    const BG_TOP: [f32; 3] = [82.0, 100.0, 122.0];
    const BG_BOTTOM: [f32; 3] = [44.0, 54.0, 68.0];

    let src = if img.width() > 512 || img.height() > 512 {
        image::imageops::resize(&img, 512, 512, FilterType::Lanczos3)
    } else {
        img
    };
    let (w, h) = src.dimensions();
    let mut out = image::RgbaImage::new(w, h);
    let denom = h.saturating_sub(1).max(1) as f32;

    for y in 0..h {
        let t = y as f32 / denom;
        let bg = [
            BG_TOP[0] + (BG_BOTTOM[0] - BG_TOP[0]) * t,
            BG_TOP[1] + (BG_BOTTOM[1] - BG_TOP[1]) * t,
            BG_TOP[2] + (BG_BOTTOM[2] - BG_TOP[2]) * t,
        ];
        for x in 0..w {
            let p = src.get_pixel(x, y);
            let a = p[3] as f32 / 255.0;
            let blend =
                |fg: u8, b: f32| (fg as f32 * a + b * (1.0 - a)).round().clamp(0.0, 255.0) as u8;
            out.put_pixel(
                x,
                y,
                image::Rgba([
                    blend(p[0], bg[0]),
                    blend(p[1], bg[1]),
                    blend(p[2], bg[2]),
                    255,
                ]),
            );
        }
    }
    write_rgba_png(&out, out_path)
}

fn local_skin(
    install_dir: &Path,
    skin_id: &str,
    resolved_stems: &[String],
    out_path: &Path,
    portrait: bool,
    exact_only: bool,
    aes_keys: &mut Option<Vec<[u8; 32]>>,
) -> Result<Option<String>, String> {
    let paks = install_dir
        .join("FortniteGame")
        .join("Content")
        .join("Paks");
    if !paks.is_dir() {
        return Ok(None);
    }
    let mut containers: Vec<String> = vec![
        "pakchunk30-WindowsClient".to_string(),
        "pakchunk100fatiad-WindowsClient".to_string(),
        "pakchunk100-WindowsClient".to_string(),
        "pakchunk32-WindowsClient".to_string(),
        "pakchunk35iadshared-WindowsClient".to_string(),
        "pakchunk0-WindowsClient".to_string(),
    ];
    if let Ok(entries) = fs::read_dir(&paks) {
        for e in entries.flatten() {
            let name = e.file_name().to_string_lossy().to_string();
            if let Some(stem) = name.strip_suffix(".utoc") {
                if stem.starts_with("pakchunk10") && !containers.iter().any(|c| c == stem) {
                    containers.push(stem.to_string());
                }
            }
        }
    }
    for cname in &containers {
        let utoc = paks.join(format!("{cname}.utoc"));
        let ucas = paks.join(format!("{cname}.ucas"));
        if !utoc.is_file() || !ucas.is_file() {
            continue;
        }
        let utoc_data = match fs::read(&utoc) {
            Ok(d) => d,
            Err(_) => continue,
        };
        let hdr = match parse_utoc_header(&utoc_data) {
            Ok(h) => h,
            Err(_) => continue,
        };
        if hdr.dir_size == 0 {
            continue;
        }
        let Some(dir_off) = local_dir_off(&utoc_data, &hdr) else {
            continue;
        };
        let files = read_dir_index(&utoc_data[dir_off..dir_off + hdr.dir_size], aes_keys);
        let target = match best_hero_icon(&files, skin_id, resolved_stems, portrait, exact_only) {
            Some(t) => t,
            None => continue,
        };
        let keys = aes_keys.get_or_insert_with(fetch_aes_keys);
        let mut ucas_fh = File::open(&ucas).map_err(|e| e.to_string())?;
        let uasset = read_local_entry(&utoc_data, &hdr, &mut ucas_fh, files[&target], keys)?;
        let (fmt, w, h, expected) = match parse_texture_info(&uasset) {
            Some(info) => info,
            None => continue,
        };
        let ubulk_path = format!("{}.ubulk", &target[..target.len() - 7]);
        let raw_pixels = if let Some(&ub_ud) = files.get(&ubulk_path) {
            let ub =
                read_local_entry(&utoc_data, &hdr, &mut ucas_fh, ub_ud, keys).unwrap_or_default();
            if ub.len() >= expected {
                ub[..expected].to_vec()
            } else if let Some(inline) = inline_mip(&uasset, w, h, expected) {
                inline
            } else {
                continue;
            }
        } else if let Some(inline) = inline_mip(&uasset, w, h, expected) {
            inline
        } else {
            continue;
        };
        let img = decode_texture_rgba(fmt, w, h, &raw_pixels)?;
        if portrait {
            save_portrait_png(img, out_path)?;
        } else {
            let crop_upper = target.to_lowercase().contains("athenasoldiers");
            save_avatar_png(img, out_path, crop_upper)?;
        }
        return Ok(Some(format!("local:{cname}")));
    }
    Ok(None)
}

fn manifest_skin(
    skin_id: &str,
    resolved_stems: &[String],
    out_path: &Path,
    portrait: bool,
    exact_only: bool,
    aes_keys: &mut Option<Vec<[u8; 32]>>,
) -> Result<Option<String>, String> {
    let info = fetch_latest_manifest_info()?;
    let containers = [
        "pakchunk100ondemand-WindowsClient",
        "pakchunk30ondemand-WindowsClient",
        "pakchunk100fatiad-WindowsClient",
        "pakchunk100-WindowsClient",
        "pakchunk30-WindowsClient",
        "pakchunk32-WindowsClient",
        "pakchunk35iadshared-WindowsClient",
    ];

    for cname in &containers {
        let utoc_name = format!("FortniteGame/Content/Paks/{cname}.utoc");
        let ucas_name = format!("FortniteGame/Content/Paks/{cname}.ucas");
        let mut utoc_fm = None;
        let mut ucas_fm = None;
        for fm in &info.manifest.files {
            let norm = fm.filename.replace('\\', "/");
            if norm == utoc_name {
                utoc_fm = Some(fm);
            } else if norm == ucas_name {
                ucas_fm = Some(fm);
            }
        }
        let (Some(utoc_fm), Some(ucas_fm)) = (utoc_fm, ucas_fm) else {
            continue;
        };

        let mut utoc_r = RemoteManifestFile::new(utoc_fm, &info.manifest, &info.base_urls);
        let mut ucas_r = RemoteManifestFile::new(ucas_fm, &info.manifest, &info.base_urls);
        let hdr_bytes = match utoc_r.read(0, 144) {
            Ok(b) => b,
            Err(_) => continue,
        };
        let hdr = match parse_utoc_header(&hdr_bytes) {
            Ok(h) => h,
            Err(_) => continue,
        };
        if hdr.dir_size == 0 {
            continue;
        }
        let dir_off = match remote_dir_off(&mut utoc_r, &hdr) {
            Ok(o) => o,
            Err(_) => continue,
        };
        let dir_buf = match utoc_r.read(dir_off, hdr.dir_size) {
            Ok(b) => b,
            Err(_) => continue,
        };
        let files = read_dir_index(&dir_buf, aes_keys);
        let target = match best_hero_icon(&files, skin_id, resolved_stems, portrait, exact_only) {
            Some(t) => t,
            None => continue,
        };

        let keys = aes_keys.get_or_insert_with(fetch_aes_keys);
        let uasset = read_remote_entry(&mut utoc_r, &mut ucas_r, &hdr, files[&target], keys)?;
        let (fmt, w, h, expected) = match parse_texture_info(&uasset) {
            Some(i) => i,
            None => continue,
        };
        let ubulk_path = format!("{}.ubulk", &target[..target.len() - 7]);
        let raw_pixels = if let Some(&ub_ud) = files.get(&ubulk_path) {
            let ub =
                read_remote_entry(&mut utoc_r, &mut ucas_r, &hdr, ub_ud, keys).unwrap_or_default();
            if ub.len() >= expected {
                ub[..expected].to_vec()
            } else if let Some(inline) = inline_mip(&uasset, w, h, expected) {
                inline
            } else {
                continue;
            }
        } else if let Some(inline) = inline_mip(&uasset, w, h, expected) {
            inline
        } else {
            continue;
        };
        let img = decode_texture_rgba(fmt, w, h, &raw_pixels)?;
        if portrait {
            save_portrait_png(img, out_path)?;
        } else {
            let crop_upper = target.to_lowercase().contains("athenasoldiers");
            save_avatar_png(img, out_path, crop_upper)?;
        }
        return Ok(Some(format!("manifest:{cname}")));
    }
    Ok(None)
}

pub fn skin_icon(install_dir: &str, skin_id: &str, out_path: &Path) -> Result<String, String> {
    load_skin(install_dir, skin_id, out_path, false)
}

pub fn skin_portrait(install_dir: &str, skin_id: &str, out_path: &Path) -> Result<String, String> {
    load_skin(install_dir, skin_id, out_path, true)
}

fn load_skin(
    install_dir: &str,
    skin_id: &str,
    out_path: &Path,
    portrait: bool,
) -> Result<String, String> {
    let mut aes: Option<Vec<[u8; 32]>> = None;
    let icon = if !install_dir.trim().is_empty() && !portrait {
        find_base_icon(Path::new(install_dir.trim()), skin_id, &mut aes)
    } else {
        IconRef::default()
    };

    if !install_dir.trim().is_empty() {
        if !portrait {
            if let Ok(Some(src)) = ias_skin(
                Path::new(install_dir.trim()),
                &icon.paths,
                out_path,
                &mut aes,
            ) {
                return Ok(src);
            }
        }
        if let Ok(Some(src)) = local_skin(
            Path::new(install_dir.trim()),
            skin_id,
            &icon.stems,
            out_path,
            portrait,
            true,
            &mut aes,
        ) {
            return Ok(src);
        }
    }
    if let Ok(Some(src)) = manifest_skin(skin_id, &icon.stems, out_path, portrait, true, &mut aes) {
        return Ok(src);
    }
    if !portrait {
        if let Ok(Some(src)) = ias_skin_manifest(skin_id, &icon.paths, out_path, &mut aes) {
            return Ok(src);
        }
    }
    if !install_dir.trim().is_empty() {
        if let Ok(Some(src)) = local_skin(
            Path::new(install_dir.trim()),
            skin_id,
            &icon.stems,
            out_path,
            portrait,
            false,
            &mut aes,
        ) {
            return Ok(src);
        }
    }
    if let Ok(Some(src)) = manifest_skin(skin_id, &icon.stems, out_path, portrait, false, &mut aes)
    {
        return Ok(src);
    }
    Err(format!(
        "Skin icon not found in Fortnite files for {skin_id}"
    ))
}
