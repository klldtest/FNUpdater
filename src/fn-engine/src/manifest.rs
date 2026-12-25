use std::collections::{HashMap, HashSet};
use std::fs;
use std::io::{Cursor, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::thread;
use std::time::Duration;

use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use base64::Engine;
use flate2::read::ZlibDecoder;
use once_cell::sync::Lazy;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::auth::get_access_token;
use crate::constants::{
    tag_description, ALT_CDNS, BASE_TAGS, COMPONENT_DEFS, IGNORED_DIRS, MANIFEST_CATALOG_URL,
};
use crate::util::{
    atomic_write_bytes, atomic_write_json, cache_dir, file_mtime_ns, http_client, norm_tags,
    read_json, safe_join, settings_file, sha1_hex, state_dir,
};

const MANIFEST_MAGIC: u32 = 0x44BE_C00C;

#[derive(Debug, Clone)]
pub struct ManifestMeta {
    pub data_version: u8,
    pub feature_level: u32,
    pub is_file_data: bool,
    pub app_id: u32,
    pub app_name: String,
    pub build_version: String,
    pub launch_exe: String,
    pub launch_command: String,
}

#[derive(Debug, Clone)]
pub struct ChunkInfo {
    pub guid: [u32; 4],
    pub guid_num: u128,
    pub hash: u64,
    pub sha_hash: [u8; 20],
    pub group_num: u8,
    pub window_size: u32,
    pub file_size: i64,
    pub secret_guid: [u32; 4],
    pub manifest_version: u32,
}

impl ChunkInfo {
    pub fn guid_str(&self) -> String {
        format!(
            "{:08x}-{:08x}-{:08x}-{:08x}",
            self.guid[0], self.guid[1], self.guid[2], self.guid[3]
        )
    }

    pub fn path(&self) -> String {
        let dir = get_chunk_dir(self.manifest_version);
        if self.manifest_version >= 22 {
            let guid_invalid = self.secret_guid == [0, 0, 0, 0];
            let secret_part = if guid_invalid {
                "plain".to_string()
            } else {
                URL_SAFE_NO_PAD.encode(u32x4_le_bytes(self.secret_guid))
            };
            let hash_b64 = URL_SAFE_NO_PAD.encode(self.hash.to_le_bytes());
            let guid_b64 = URL_SAFE_NO_PAD.encode(u32x4_le_bytes(self.guid));
            format!(
                "{dir}/{secret_part}/{:02}/{hash_b64}_{guid_b64}.chunk",
                self.group_num
            )
        } else {
            format!(
                "{dir}/{:02}/{:016X}_{:08X}{:08X}{:08X}{:08X}.chunk",
                self.group_num, self.hash, self.guid[0], self.guid[1], self.guid[2], self.guid[3]
            )
        }
    }
}

#[derive(Debug, Clone)]
pub struct ChunkPart {
    pub guid_num: u128,
    pub offset: u32,
    pub size: u32,
    pub file_offset: u64,
}

#[derive(Debug, Clone)]
pub struct FileManifest {
    pub filename: String,
    pub symlink_target: String,
    pub hash: [u8; 20],
    pub hash_hex: String,
    pub flags: u8,
    pub install_tags: Vec<String>,
    pub chunk_parts: Vec<ChunkPart>,
    pub file_size: u64,
}

#[derive(Debug, Clone)]
pub struct Manifest {
    pub version: u32,
    pub stored_as: u8,
    pub meta: ManifestMeta,
    pub chunks: Vec<ChunkInfo>,
    pub chunk_by_guid: HashMap<u128, usize>,
    pub files: Vec<FileManifest>,
    pub custom_fields: HashMap<String, String>,
}

impl Manifest {
    pub fn get_chunk(&self, guid_num: u128) -> Option<&ChunkInfo> {
        self.chunk_by_guid.get(&guid_num).map(|&i| &self.chunks[i])
    }

    pub fn read_all(raw: &[u8]) -> Result<Self, String> {
        let mut cur = Cursor::new(raw);
        let magic = read_u32_le(&mut cur)?;
        if magic != MANIFEST_MAGIC {
            return Err(format!("Invalid manifest magic: 0x{magic:08X}"));
        }
        let header_size = read_u32_le(&mut cur)? as u64;
        let _size_uncompressed = read_u32_le(&mut cur)?;
        let _size_compressed = read_u32_le(&mut cur)?;
        let mut sha_hash = [0u8; 20];
        cur.read_exact(&mut sha_hash)
            .map_err(|e| format!("Manifest header SHA read error: {e}"))?;
        let stored_as = read_u8(&mut cur)?;
        let version = read_u32_le(&mut cur)?;
        if version >= 22 {
            let mut skip = [0u8; 32];
            cur.read_exact(&mut skip)
                .map_err(|e| format!("Manifest v22 header read error: {e}"))?;
        }
        if cur.position() != header_size {
            cur.seek(SeekFrom::Start(header_size))
                .map_err(|e| format!("Manifest header seek error: {e}"))?;
        }

        let mut body_raw = Vec::new();
        cur.read_to_end(&mut body_raw)
            .map_err(|e| format!("Manifest body read error: {e}"))?;

        let body = if (stored_as & 0x1) != 0 {
            let mut dec = ZlibDecoder::new(body_raw.as_slice());
            let mut out = Vec::new();
            dec.read_to_end(&mut out)
                .map_err(|e| format!("Manifest zlib decompress error: {e}"))?;
            let actual_hex = sha1_hex(&out);
            let expected_hex = hex::encode(sha_hash);
            if actual_hex != expected_hex {
                return Err("Manifest decompressed SHA1 mismatch".to_string());
            }
            out
        } else {
            body_raw
        };

        let mut bcur = Cursor::new(body.as_slice());
        let meta = read_meta(&mut bcur)?;
        let feature_level = meta.feature_level;
        let (chunks, chunk_by_guid) = read_cdl(&mut bcur, feature_level)?;
        let files = read_fml(&mut bcur)?;
        let custom_fields = read_custom_fields(&mut bcur).unwrap_or_default();

        Ok(Self {
            version,
            stored_as,
            meta,
            chunks,
            chunk_by_guid,
            files,
            custom_fields,
        })
    }
}

#[derive(Clone)]
pub struct ManifestInfo {
    pub build_version: String,
    pub manifest_id: String,
    pub manifest: Manifest,
    pub base_urls: Vec<String>,
    pub account: String,
    pub manifest_file: PathBuf,
}

static INFO_CACHE: Lazy<Mutex<Option<ManifestInfo>>> = Lazy::new(|| Mutex::new(None));

pub fn clear_manifest_cache() {
    if let Ok(mut guard) = INFO_CACHE.lock() {
        *guard = None;
    }
}

pub fn get_chunk_dir(version: u32) -> &'static str {
    if version >= 22 {
        "ChunksV5"
    } else if version >= 15 {
        "ChunksV4"
    } else if version >= 6 {
        "ChunksV3"
    } else if version >= 3 {
        "ChunksV2"
    } else {
        "Chunks"
    }
}

fn u32x4_le_bytes(g: [u32; 4]) -> [u8; 16] {
    let mut b = [0u8; 16];
    b[0..4].copy_from_slice(&g[0].to_le_bytes());
    b[4..8].copy_from_slice(&g[1].to_le_bytes());
    b[8..12].copy_from_slice(&g[2].to_le_bytes());
    b[12..16].copy_from_slice(&g[3].to_le_bytes());
    b
}

fn guid_to_num(g: [u32; 4]) -> u128 {
    (g[3] as u128) | ((g[2] as u128) << 32) | ((g[1] as u128) << 64) | ((g[0] as u128) << 96)
}

fn read_u8(cur: &mut Cursor<&[u8]>) -> Result<u8, String> {
    let mut b = [0u8; 1];
    cur.read_exact(&mut b).map_err(|e| format!("EOF u8: {e}"))?;
    Ok(b[0])
}

fn read_u32_le(cur: &mut Cursor<&[u8]>) -> Result<u32, String> {
    let mut b = [0u8; 4];
    cur.read_exact(&mut b)
        .map_err(|e| format!("EOF u32: {e}"))?;
    Ok(u32::from_le_bytes(b))
}

fn read_i32_le(cur: &mut Cursor<&[u8]>) -> Result<i32, String> {
    let mut b = [0u8; 4];
    cur.read_exact(&mut b)
        .map_err(|e| format!("EOF i32: {e}"))?;
    Ok(i32::from_le_bytes(b))
}

fn read_u64_le(cur: &mut Cursor<&[u8]>) -> Result<u64, String> {
    let mut b = [0u8; 8];
    cur.read_exact(&mut b)
        .map_err(|e| format!("EOF u64: {e}"))?;
    Ok(u64::from_le_bytes(b))
}

fn read_i64_le(cur: &mut Cursor<&[u8]>) -> Result<i64, String> {
    let mut b = [0u8; 8];
    cur.read_exact(&mut b)
        .map_err(|e| format!("EOF i64: {e}"))?;
    Ok(i64::from_le_bytes(b))
}

fn read_guid(cur: &mut Cursor<&[u8]>) -> Result<[u32; 4], String> {
    Ok([
        read_u32_le(cur)?,
        read_u32_le(cur)?,
        read_u32_le(cur)?,
        read_u32_le(cur)?,
    ])
}

fn read_fstring(cur: &mut Cursor<&[u8]>) -> Result<String, String> {
    let len = read_i32_le(cur)?;
    if len == 0 {
        return Ok(String::new());
    }
    if len > 0 {
        let n = len as usize;
        let mut buf = vec![0u8; n];
        cur.read_exact(&mut buf)
            .map_err(|e| format!("EOF fstring({n}): {e}"))?;
        let slice = if n > 0 { &buf[..n - 1] } else { &buf[..] };
        Ok(String::from_utf8_lossy(slice).into_owned())
    } else {
        let chars = (-len) as usize;
        let bytes = chars * 2;
        let mut buf = vec![0u8; bytes];
        cur.read_exact(&mut buf)
            .map_err(|e| format!("EOF fstring16({bytes}): {e}"))?;
        let u16_count = chars.saturating_sub(1);
        let u16s: Vec<u16> = (0..u16_count)
            .map(|i| u16::from_le_bytes([buf[i * 2], buf[i * 2 + 1]]))
            .collect();
        Ok(String::from_utf16_lossy(&u16s))
    }
}

fn read_meta(cur: &mut Cursor<&[u8]>) -> Result<ManifestMeta, String> {
    let start = cur.position();
    let meta_size = read_u32_le(cur)? as u64;
    let data_version = read_u8(cur)?;
    let feature_level = read_u32_le(cur)?;
    let is_file_data = read_u8(cur)? == 1;
    let app_id = read_u32_le(cur)?;
    let app_name = read_fstring(cur)?;
    let build_version = read_fstring(cur)?;
    let launch_exe = read_fstring(cur)?;
    let launch_command = read_fstring(cur)?;
    let prereq_count = read_u32_le(cur)? as usize;
    for _ in 0..prereq_count {
        let _ = read_fstring(cur)?;
    }
    let _prereq_name = read_fstring(cur)?;
    let _prereq_path = read_fstring(cur)?;
    let _prereq_args = read_fstring(cur)?;
    if data_version >= 1 {
        let _build_id = read_fstring(cur)?;
    }
    if data_version >= 2 {
        let _uninstall_path = read_fstring(cur)?;
        let _uninstall_args = read_fstring(cur)?;
    }
    let end = start + meta_size;
    if cur.position() != end {
        cur.seek(SeekFrom::Start(end))
            .map_err(|e| format!("Meta seek error: {e}"))?;
    }
    Ok(ManifestMeta {
        data_version,
        feature_level,
        is_file_data,
        app_id,
        app_name,
        build_version,
        launch_exe,
        launch_command,
    })
}

fn read_cdl(
    cur: &mut Cursor<&[u8]>,
    manifest_version: u32,
) -> Result<(Vec<ChunkInfo>, HashMap<u128, usize>), String> {
    let start = cur.position();
    let size = read_u32_le(cur)? as u64;
    let _version = read_u8(cur)?;
    let count = read_u32_le(cur)? as usize;

    let mut chunks = Vec::with_capacity(count);
    for _ in 0..count {
        chunks.push(ChunkInfo {
            guid: [0; 4],
            guid_num: 0,
            hash: 0,
            sha_hash: [0; 20],
            group_num: 0,
            window_size: 0,
            file_size: 0,
            secret_guid: [0; 4],
            manifest_version,
        });
    }

    let mut by_guid = HashMap::with_capacity(count);
    for (i, ch) in chunks.iter_mut().enumerate() {
        let g = read_guid(cur)?;
        ch.guid = g;
        ch.guid_num = guid_to_num(g);
        by_guid.insert(ch.guid_num, i);
    }
    for ch in &mut chunks {
        ch.hash = read_u64_le(cur)?;
    }
    for ch in &mut chunks {
        cur.read_exact(&mut ch.sha_hash)
            .map_err(|e| format!("CDL sha_hash EOF: {e}"))?;
    }
    for ch in &mut chunks {
        ch.group_num = read_u8(cur)?;
    }
    for ch in &mut chunks {
        ch.window_size = read_u32_le(cur)?;
    }
    for ch in &mut chunks {
        ch.file_size = read_i64_le(cur)?;
    }
    if manifest_version >= 22 {
        for ch in &mut chunks {
            ch.secret_guid = read_guid(cur)?;
        }
        for _ in 0..count {
            let _window_size_compressed = read_u32_le(cur)?;
        }
        for _ in 0..count {
            let mut tag = [0u8; 16];
            cur.read_exact(&mut tag)
                .map_err(|e| format!("CDL encryption_tag EOF: {e}"))?;
        }
    }

    let end = start + size;
    if cur.position() != end {
        cur.seek(SeekFrom::Start(end))
            .map_err(|e| format!("CDL seek error: {e}"))?;
    }
    Ok((chunks, by_guid))
}

fn read_fml(cur: &mut Cursor<&[u8]>) -> Result<Vec<FileManifest>, String> {
    let start = cur.position();
    let size = read_u32_le(cur)? as u64;
    let version = read_u8(cur)?;
    let count = read_u32_le(cur)? as usize;

    let mut files = Vec::with_capacity(count);
    for _ in 0..count {
        files.push(FileManifest {
            filename: String::new(),
            symlink_target: String::new(),
            hash: [0; 20],
            hash_hex: String::new(),
            flags: 0,
            install_tags: Vec::new(),
            chunk_parts: Vec::new(),
            file_size: 0,
        });
    }

    for fm in &mut files {
        fm.filename = read_fstring(cur)?;
    }
    for fm in &mut files {
        fm.symlink_target = read_fstring(cur)?;
    }
    for fm in &mut files {
        cur.read_exact(&mut fm.hash)
            .map_err(|e| format!("FML hash EOF: {e}"))?;
        fm.hash_hex = hex::encode(fm.hash);
    }
    for fm in &mut files {
        fm.flags = read_u8(cur)?;
    }
    for fm in &mut files {
        let tc = read_u32_le(cur)? as usize;
        let mut tags = Vec::with_capacity(tc);
        for _ in 0..tc {
            tags.push(read_fstring(cur)?);
        }
        fm.install_tags = tags;
    }
    for fm in &mut files {
        let pc = read_u32_le(cur)? as usize;
        let mut parts = Vec::with_capacity(pc);
        let mut file_offset: u64 = 0;
        for _ in 0..pc {
            let p_start = cur.position();
            let p_size = read_u32_le(cur)? as u64;
            let guid = read_guid(cur)?;
            let offset = read_u32_le(cur)?;
            let p_len = read_u32_le(cur)?;
            parts.push(ChunkPart {
                guid_num: guid_to_num(guid),
                offset,
                size: p_len,
                file_offset,
            });
            file_offset += p_len as u64;
            let expected_end = p_start + p_size;
            if cur.position() != expected_end && expected_end <= cur.get_ref().len() as u64 {
                let _ = cur.seek(SeekFrom::Start(expected_end));
            }
        }
        fm.file_size = file_offset;
        fm.chunk_parts = parts;
    }
    if version >= 1 {
        for _ in 0..count {
            let has_md5 = read_u32_le(cur)?;
            if has_md5 != 0 {
                let mut md5 = [0u8; 16];
                cur.read_exact(&mut md5)
                    .map_err(|e| format!("FML md5 EOF: {e}"))?;
            }
        }
        for _ in 0..count {
            let _mime = read_fstring(cur)?;
        }
    }
    if version >= 2 {
        for _ in 0..count {
            let mut sha256 = [0u8; 32];
            cur.read_exact(&mut sha256)
                .map_err(|e| format!("FML sha256 EOF: {e}"))?;
        }
    }

    let end = start + size;
    if cur.position() != end {
        cur.seek(SeekFrom::Start(end))
            .map_err(|e| format!("FML seek error: {e}"))?;
    }
    Ok(files)
}

fn read_custom_fields(cur: &mut Cursor<&[u8]>) -> Result<HashMap<String, String>, String> {
    let start = cur.position();
    let size = read_u32_le(cur)? as u64;
    let _version = read_u8(cur)?;
    let count = read_u32_le(cur)? as usize;
    let mut keys = Vec::with_capacity(count);
    for _ in 0..count {
        keys.push(read_fstring(cur)?);
    }
    let mut map = HashMap::with_capacity(count);
    for k in keys {
        let v = read_fstring(cur)?;
        map.insert(k, v);
    }
    let end = start + size;
    if cur.position() != end && end <= cur.get_ref().len() as u64 {
        let _ = cur.seek(SeekFrom::Start(end));
    }
    Ok(map)
}

pub fn load_cached_manifest_meta() -> Option<Manifest> {
    let dir = cache_dir();
    let entries = fs::read_dir(&dir).ok()?;
    let mut files: Vec<(std::time::SystemTime, PathBuf)> = entries
        .filter_map(|e| e.ok())
        .map(|e| e.path())
        .filter(|p| p.extension().and_then(|s| s.to_str()) == Some("manifest"))
        .filter_map(|p| {
            let mt = p.metadata().ok()?.modified().ok()?;
            Some((mt, p))
        })
        .collect();
    files.sort_by_key(|a| std::cmp::Reverse(a.0));
    for (_, p) in files {
        if let Ok(raw) = fs::read(&p) {
            if let Ok(m) = Manifest::read_all(&raw) {
                return Some(m);
            }
        }
    }
    None
}

pub fn fetch_latest_manifest_info() -> Result<ManifestInfo, String> {
    if let Ok(guard) = INFO_CACHE.lock() {
        if let Some(ref info) = *guard {
            return Ok(info.clone());
        }
    }

    let client = http_client(120);
    let (mut token, mut tj) = get_access_token(false)?;
    let mut resp = client
        .get(MANIFEST_CATALOG_URL)
        .header("Authorization", format!("Bearer {token}"))
        .timeout(Duration::from_secs(40))
        .send()
        .map_err(|e| format!("Unable to reach Epic servers: {e}"))?;

    if resp.status().as_u16() == 401 {
        let pair = get_access_token(true)?;
        token = pair.0;
        tj = pair.1;
        resp = client
            .get(MANIFEST_CATALOG_URL)
            .header("Authorization", format!("Bearer {token}"))
            .timeout(Duration::from_secs(40))
            .send()
            .map_err(|e| format!("Unable to reach Epic servers: {e}"))?;
    }

    if !resp.status().is_success() {
        return Err(format!(
            "Failed to fetch manifest metadata from Epic (HTTP {}).",
            resp.status().as_u16()
        ));
    }

    let j: Value = resp
        .json()
        .map_err(|e| format!("Invalid manifest metadata JSON: {e}"))?;
    let el = j
        .get("elements")
        .and_then(|v| v.as_array())
        .and_then(|a| a.first())
        .ok_or_else(|| {
            "No Fortnite entitlement found in the Epic response for this account.".to_string()
        })?;

    let build_version = el
        .get("buildVersion")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let man = el
        .get("manifests")
        .and_then(|v| v.as_array())
        .and_then(|a| a.first())
        .ok_or_else(|| "No manifest URL was returned by Epic.".to_string())?;

    let base_uri = man
        .get("uri")
        .and_then(|v| v.as_str())
        .ok_or_else(|| "Manifest URI missing.".to_string())?;
    let mut uri = base_uri.to_string();
    if let Some(qs) = man.get("queryParams").and_then(|v| v.as_array()) {
        if !qs.is_empty() {
            let mut pairs = Vec::with_capacity(qs.len());
            for q in qs {
                let name = q.get("name").and_then(|v| v.as_str()).unwrap_or("");
                let value = q.get("value").and_then(|v| v.as_str()).unwrap_or("");
                pairs.push(format!("{name}={value}"));
            }
            uri.push(if uri.contains('?') { '&' } else { '?' });
            uri.push_str(&pairs.join("&"));
        }
    }

    let mut fname = base_uri
        .trim_end_matches('/')
        .rsplit('/')
        .next()
        .unwrap_or("fortnite.manifest")
        .to_string();
    if fname.is_empty() || fname.contains('/') || fname.contains('\\') {
        fname = "fortnite.manifest".to_string();
    }
    let cache_file = cache_dir().join(&fname);

    let mut data = match fs::metadata(&cache_file) {
        Ok(meta) if meta.len() > 1024 => fs::read(&cache_file).ok(),
        _ => None,
    };

    if data.is_none() {
        data = Some(download_manifest_bytes(&client, &uri, &cache_file)?);
    }

    let mut raw = data.ok_or_else(|| "Manifest download returned no data".to_string())?;
    let manifest = match Manifest::read_all(&raw) {
        Ok(m) => m,
        Err(_) => {
            let _ = fs::remove_file(&cache_file);
            raw = download_manifest_bytes(&client, &uri, &cache_file)?;
            Manifest::read_all(&raw)?
        }
    };

    let manifest_id = sha1_hex(&raw);
    let base_dir = base_dir_from_uri(&uri);
    let mut bases = vec![base_dir.clone()];
    for b in ALT_CDNS {
        if *b != base_dir {
            bases.push((*b).to_string());
        }
    }
    let account = tj
        .get("displayName")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();

    let info = ManifestInfo {
        build_version,
        manifest_id,
        manifest,
        base_urls: bases,
        account,
        manifest_file: cache_file,
    };
    if let Ok(mut guard) = INFO_CACHE.lock() {
        *guard = Some(info.clone());
    }
    Ok(info)
}

fn download_manifest_bytes(
    client: &reqwest::blocking::Client,
    uri: &str,
    cache_file: &Path,
) -> Result<Vec<u8>, String> {
    let mut last = String::new();
    for i in 0..3 {
        match client.get(uri).timeout(Duration::from_secs(120)).send() {
            Ok(r) if r.status().is_success() => {
                if let Ok(bytes) = r.bytes() {
                    let v = bytes.to_vec();
                    let _ = atomic_write_bytes(cache_file, &v);
                    return Ok(v);
                }
                last = "Failed reading manifest body".to_string();
            }
            Ok(r) => last = format!("HTTP {}", r.status().as_u16()),
            Err(e) => last = e.to_string(),
        }
        if i < 2 {
            thread::sleep(Duration::from_secs((i + 1) as u64));
        }
    }
    Err(format!("Failed to download manifest: {last}"))
}

fn base_dir_from_uri(uri: &str) -> String {
    let no_qs = uri.split('?').next().unwrap_or(uri);
    match no_qs.rsplit_once('/') {
        Some((dir, _)) => dir.to_string(),
        None => no_qs.to_string(),
    }
}

pub fn parse_tags() -> Vec<String> {
    if let Some(settings) = read_json::<Value>(&settings_file()) {
        if let Some(arr) = settings.get("tags").and_then(|v| v.as_array()) {
            let list: Vec<String> = arr
                .iter()
                .filter_map(|v| v.as_str().map(|s| s.to_string()))
                .collect();
            let norm = norm_tags(&list);
            if !norm.is_empty() {
                return norm;
            }
        }
    }
    BASE_TAGS.iter().map(|s| (*s).to_string()).collect()
}

pub fn save_tags(tags: &[String]) -> Result<Vec<String>, String> {
    let norm = norm_tags(tags);
    if norm.is_empty() {
        return Err("At least one install tag must be selected.".to_string());
    }
    let mut settings = read_json::<Value>(&settings_file()).unwrap_or_else(|| json!({}));
    if !settings.is_object() {
        settings = json!({});
    }
    if let Some(obj) = settings.as_object_mut() {
        obj.insert("tags".to_string(), json!(norm));
    }
    atomic_write_json(&settings_file(), &settings)?;
    Ok(norm)
}

pub fn select_files<'a>(manifest: &'a Manifest, allowed_tags: &[String]) -> Vec<&'a FileManifest> {
    let allowed: HashSet<&str> = allowed_tags
        .iter()
        .map(|s| s.as_str())
        .filter(|s| !s.is_empty())
        .collect();
    let mut out = Vec::new();
    for fm in &manifest.files {
        let ft = norm_tags(&fm.install_tags);
        if ft.is_empty() || ft.iter().all(|t| allowed.contains(t.as_str())) {
            out.push(fm);
        }
    }
    out
}

pub fn tag_catalog(manifest: &Manifest, selected_tags: &[String]) -> Vec<Value> {
    let mut stats: HashMap<String, (usize, u64)> = HashMap::new();
    for fm in &manifest.files {
        for t in norm_tags(&fm.install_tags) {
            let entry = stats.entry(t).or_insert((0, 0));
            entry.0 += 1;
            entry.1 += fm.file_size;
        }
    }
    let sel: HashSet<&str> = selected_tags.iter().map(|s| s.as_str()).collect();
    let base: HashSet<&str> = BASE_TAGS.iter().copied().collect();
    let mut out: Vec<(String, usize, u64)> =
        stats.into_iter().map(|(t, (c, b))| (t, c, b)).collect();
    out.sort_by(|a, b| b.2.cmp(&a.2).then_with(|| a.0.cmp(&b.0)));
    out.into_iter()
        .map(|(t, files, bytes)| {
            json!({
                "tag": t,
                "files": files,
                "bytes": bytes,
                "default": base.contains(t.as_str()),
                "selected": sel.contains(t.as_str()),
                "description": tag_description(&t),
            })
        })
        .collect()
}

pub fn component_catalog(manifest: &Manifest, selected_tags: &[String]) -> Vec<Value> {
    let sel: HashSet<&str> = selected_tags.iter().map(|s| s.as_str()).collect();
    let mut present: HashSet<String> = HashSet::new();
    for fm in &manifest.files {
        for t in norm_tags(&fm.install_tags) {
            present.insert(t);
        }
    }
    let mut out = Vec::new();
    for comp in COMPONENT_DEFS {
        let c_tags: Vec<&str> = comp
            .tags
            .iter()
            .copied()
            .filter(|t| present.contains(*t))
            .collect();
        let c_set: HashSet<&str> = c_tags.iter().copied().collect();
        let mut count = 0usize;
        let mut total_bytes = 0u64;
        for fm in &manifest.files {
            let ft = norm_tags(&fm.install_tags);
            let matched = if comp.required {
                ft.is_empty() || ft.iter().all(|t| c_set.contains(t.as_str()))
            } else {
                ft.iter().any(|t| c_set.contains(t.as_str()))
            };
            if matched {
                count += 1;
                total_bytes += fm.file_size;
            }
        }
        let hit = c_tags.iter().filter(|t| sel.contains(**t)).count();
        let enabled = !c_tags.is_empty() && hit == c_tags.len();
        let partial = hit > 0 && hit < c_tags.len();
        out.push(json!({
            "id": comp.id,
            "name": comp.name,
            "description": comp.description,
            "category": comp.category,
            "required": comp.required,
            "default": comp.default,
            "enabled": enabled,
            "partial": partial,
            "files": count,
            "bytes": total_bytes,
            "tags": c_tags,
            "includes": comp.includes,
        }));
    }
    out
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FileStateEntry {
    pub sha1: String,
    pub size: u64,
    #[serde(default)]
    pub mtime_ns: Option<i128>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct StateFile {
    #[serde(default)]
    pub version: Option<String>,
    #[serde(default)]
    pub manifest_sha: Option<String>,
    #[serde(default)]
    pub files: HashMap<String, FileStateEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
pub struct JobFile {
    #[serde(default)]
    pub manifest_sha: String,
    #[serde(default)]
    pub version: String,
    #[serde(default)]
    pub done: HashMap<String, FileStateEntry>,
}

pub fn load_state(install_dir: &Path) -> Option<StateFile> {
    read_json(&state_dir(install_dir).join("state.json"))
}

pub fn load_job(install_dir: &Path, manifest_id: &str) -> Option<JobFile> {
    let job: JobFile = read_json(&state_dir(install_dir).join("job.json"))?;
    if job.manifest_sha == manifest_id {
        Some(job)
    } else {
        None
    }
}

pub fn load_egstore_index(install_dir: &Path) -> HashMap<String, (String, u64)> {
    let mut index = HashMap::new();
    let eg = install_dir.join(".egstore");
    if !eg.is_dir() {
        return index;
    }
    let mut paths: Vec<PathBuf> = match fs::read_dir(&eg) {
        Ok(rd) => rd
            .filter_map(|e| e.ok())
            .map(|e| e.path())
            .filter(|p| p.extension().and_then(|s| s.to_str()) == Some("manifest"))
            .collect(),
        Err(_) => return index,
    };
    paths.sort();
    for mp in paths {
        if let Ok(raw) = fs::read(&mp) {
            if raw.len() < 64 {
                continue;
            }
            if let Ok(m) = Manifest::read_all(&raw) {
                for fm in m.files {
                    index.insert(fm.filename, (fm.hash_hex, fm.file_size));
                }
            }
        }
    }
    index
}

#[derive(Debug, Clone, Serialize)]
pub struct ExtraFile {
    pub name: String,
    pub size: u64,
    pub tags: Vec<String>,
}

pub fn find_extras(
    manifest: &Manifest,
    selected_names: &HashSet<String>,
    install_dir: &Path,
) -> Vec<ExtraFile> {
    if !install_dir.exists() {
        return Vec::new();
    }
    let mut all_map: HashMap<&str, &FileManifest> = HashMap::with_capacity(manifest.files.len());
    for fm in &manifest.files {
        all_map.insert(fm.filename.as_str(), fm);
    }
    let mut extras = Vec::new();
    walk_extras(
        install_dir,
        install_dir,
        &all_map,
        selected_names,
        &mut extras,
        true,
    );
    extras.sort_by(|a, b| b.size.cmp(&a.size).then_with(|| a.name.cmp(&b.name)));
    extras
}

fn walk_extras(
    base: &Path,
    dir: &Path,
    all_map: &HashMap<&str, &FileManifest>,
    selected_names: &HashSet<String>,
    out: &mut Vec<ExtraFile>,
    is_root: bool,
) {
    let entries = match fs::read_dir(dir) {
        Ok(rd) => rd,
        Err(_) => return,
    };
    for entry in entries.flatten() {
        let path = entry.path();
        let name = entry.file_name();
        let name_str = name.to_string_lossy();
        if path.is_dir() {
            if is_root
                && IGNORED_DIRS
                    .iter()
                    .any(|d| name_str.eq_ignore_ascii_case(d))
            {
                continue;
            }
            walk_extras(base, &path, all_map, selected_names, out, false);
        } else if path.is_file() {
            if let Ok(rel_path) = path.strip_prefix(base) {
                let rel = rel_path.to_string_lossy().replace('\\', "/");
                if selected_names.contains(&rel) {
                    continue;
                }
                if let Some(fm) = all_map.get(rel.as_str()) {
                    out.push(ExtraFile {
                        name: rel,
                        size: fm.file_size,
                        tags: norm_tags(&fm.install_tags),
                    });
                }
            }
        }
    }
}

pub struct Plan {
    pub selected: HashMap<String, FileManifest>,
    pub carried: HashMap<String, FileStateEntry>,
    pub need: Vec<FileManifest>,
    pub candidates: Vec<FileManifest>,
    pub extras: Vec<ExtraFile>,
    pub need_bytes: u64,
    pub candidate_bytes: u64,
    pub selected_files: usize,
    pub selected_bytes: u64,
    pub carried_files: usize,
    pub egstore_trusted: usize,
    pub missing_files: usize,
    pub missing_bytes: u64,
    pub mismatch_files: usize,
    pub mismatch_bytes: u64,
    pub extras_files: usize,
    pub extras_bytes: u64,
}

pub fn build_plan(
    manifest: &Manifest,
    manifest_id: &str,
    _tags: &[String],
    selected_slice: &[&FileManifest],
    install_dir: &Path,
    force_verify: bool,
) -> Plan {
    let mut sel_map: HashMap<String, FileManifest> = HashMap::with_capacity(selected_slice.len());
    let mut sel_names: HashSet<String> = HashSet::with_capacity(selected_slice.len());
    let mut selected_bytes = 0u64;
    for &fm in selected_slice {
        selected_bytes += fm.file_size;
        sel_names.insert(fm.filename.clone());
        sel_map.insert(fm.filename.clone(), fm.clone());
    }

    let old_state = load_state(install_dir).unwrap_or_default();
    let job = load_job(install_dir, manifest_id);
    let empty_job = HashMap::new();
    let job_done = job.as_ref().map(|j| &j.done).unwrap_or(&empty_job);

    let egstore_index = if force_verify {
        HashMap::new()
    } else {
        load_egstore_index(install_dir)
    };
    let mut egstore_trusted = 0usize;
    let mut carried: HashMap<String, FileStateEntry> = HashMap::new();
    let mut need: Vec<FileManifest> = Vec::new();
    let mut candidates: Vec<FileManifest> = Vec::new();
    let mut missing_files = 0usize;
    let mut missing_bytes = 0u64;
    let mut mismatch_files = 0usize;
    let mut mismatch_bytes = 0u64;

    for (name, fm) in &sel_map {
        let target = match safe_join(install_dir, name) {
            Ok(p) => p,
            Err(_) => continue,
        };
        let (exists, exists_size, exists_mtime) = match fs::metadata(&target) {
            Ok(meta) if meta.is_file() => (true, meta.len(), file_mtime_ns(&meta)),
            _ => (false, 0, 0),
        };

        if !force_verify && exists && exists_size == fm.file_size {
            if let Some(jd) = job_done.get(name) {
                if jd.sha1 == fm.hash_hex && jd.size == fm.file_size {
                    carried.insert(
                        name.clone(),
                        FileStateEntry {
                            sha1: fm.hash_hex.clone(),
                            size: fm.file_size,
                            mtime_ns: Some(exists_mtime),
                        },
                    );
                    continue;
                }
            }
            if let Some(of) = old_state.files.get(name) {
                if of.sha1 == fm.hash_hex
                    && of.size == fm.file_size
                    && (of.mtime_ns.is_none() || of.mtime_ns == Some(exists_mtime))
                {
                    carried.insert(
                        name.clone(),
                        FileStateEntry {
                            sha1: fm.hash_hex.clone(),
                            size: fm.file_size,
                            mtime_ns: Some(exists_mtime),
                        },
                    );
                    continue;
                }
            }
            if let Some((eg_sha, eg_sz)) = egstore_index.get(name) {
                if eg_sha == &fm.hash_hex && *eg_sz == fm.file_size {
                    carried.insert(
                        name.clone(),
                        FileStateEntry {
                            sha1: fm.hash_hex.clone(),
                            size: fm.file_size,
                            mtime_ns: Some(exists_mtime),
                        },
                    );
                    egstore_trusted += 1;
                    continue;
                }
            }
        }

        if exists && exists_size == fm.file_size {
            candidates.push(fm.clone());
            continue;
        }

        if exists {
            mismatch_files += 1;
            mismatch_bytes += fm.file_size;
        } else {
            missing_files += 1;
            missing_bytes += fm.file_size;
        }
        need.push(fm.clone());
    }

    need.sort_by(|a, b| {
        a.file_size
            .cmp(&b.file_size)
            .then_with(|| a.filename.cmp(&b.filename))
    });
    let need_bytes = need.iter().map(|f| f.file_size).sum();
    let candidate_bytes = candidates.iter().map(|f| f.file_size).sum();
    let extras = find_extras(manifest, &sel_names, install_dir);
    let extras_bytes = extras.iter().map(|e| e.size).sum();

    Plan {
        selected: sel_map,
        carried_files: carried.len(),
        carried,
        need,
        candidates,
        extras_files: extras.len(),
        extras_bytes,
        extras,
        need_bytes,
        candidate_bytes,
        selected_files: selected_slice.len(),
        selected_bytes,
        egstore_trusted,
        missing_files,
        missing_bytes,
        mismatch_files,
        mismatch_bytes,
    }
}
