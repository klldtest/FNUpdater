use std::ffi::CString;
use std::fs::{self, File};
use std::io::{self, Read};
use std::os::raw::c_char;
#[cfg(unix)]
use std::os::unix::fs::PermissionsExt;
use std::path::{Component, Path, PathBuf};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Mutex, RwLock};
use std::time::{SystemTime, UNIX_EPOCH};

use once_cell::sync::Lazy;
use serde::de::DeserializeOwned;
use serde::Serialize;
use serde_json::{json, Value};
use sha1::{Digest, Sha1};

pub type EventCallback = extern "C" fn(*const c_char);

static STOP_FLAG: AtomicBool = AtomicBool::new(false);
static CALLBACK: Lazy<RwLock<Option<EventCallback>>> = Lazy::new(|| RwLock::new(None));
static EMIT_LOCK: Lazy<Mutex<()>> = Lazy::new(|| Mutex::new(()));

pub fn set_callback(cb: Option<EventCallback>) {
    if let Ok(mut guard) = CALLBACK.write() {
        *guard = cb;
    }
}

pub fn reset_cancel() {
    STOP_FLAG.store(false, Ordering::SeqCst);
}

pub fn request_cancel() {
    STOP_FLAG.store(true, Ordering::SeqCst);
}

pub fn is_cancelled() -> bool {
    STOP_FLAG.load(Ordering::SeqCst)
}

pub fn emit(val: Value) {
    let cb_opt = CALLBACK.read().ok().and_then(|g| *g);
    let _guard = EMIT_LOCK.lock().ok();
    if let Some(cb) = cb_opt {
        if let Ok(s) = serde_json::to_string(&val) {
            if let Ok(cs) = CString::new(s) {
                cb(cs.as_ptr());
            }
        }
    }
}

pub fn log(message: &str) {
    log_level(message, "info");
}

pub fn log_level(message: &str, level: &str) {
    emit(json!({
        "type": "log",
        "level": level,
        "message": message,
    }));
}

pub fn phase(name: &str, message: &str) {
    emit(json!({
        "type": "phase",
        "phase": name,
        "message": message,
    }));
}

pub fn local_dir() -> PathBuf {
    #[cfg(windows)]
    {
        if let Ok(la) = std::env::var("LOCALAPPDATA") {
            if !la.trim().is_empty() {
                return PathBuf::from(la).join("FNUpdater");
            }
        }
        if let Ok(home) = std::env::var("USERPROFILE") {
            if !home.trim().is_empty() {
                return PathBuf::from(home).join("FNUpdater");
            }
        }
        PathBuf::from("FNUpdater")
    }
    #[cfg(not(windows))]
    {
        if let Ok(xdg) = std::env::var("XDG_DATA_HOME") {
            if !xdg.trim().is_empty() {
                return PathBuf::from(xdg).join("FNUpdater");
            }
        }
        if let Ok(home) = std::env::var("HOME") {
            if !home.trim().is_empty() {
                return PathBuf::from(home)
                    .join(".local")
                    .join("share")
                    .join("FNUpdater");
            }
        }
        PathBuf::from("FNUpdater")
    }
}

pub fn cache_dir() -> PathBuf {
    local_dir().join("cache")
}

pub fn auth_file() -> PathBuf {
    local_dir().join("auth.json")
}

pub fn accounts_file() -> PathBuf {
    local_dir().join("accounts.dat")
}

pub fn settings_file() -> PathBuf {
    local_dir().join("settings.json")
}

pub fn state_dir(install_dir: &Path) -> PathBuf {
    install_dir.join(".fnupdater")
}

pub fn now_epoch() -> f64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| d.as_secs_f64())
        .unwrap_or(0.0)
}

pub fn now_timestamp() -> String {
    let secs = now_epoch() as i64;
    let days = secs.div_euclid(86_400);
    let rem = secs.rem_euclid(86_400);
    let hour = rem / 3600;
    let minute = (rem % 3600) / 60;
    let second = rem % 60;
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = if m <= 2 { y + 1 } else { y };
    format!("{y:04}-{m:02}-{d:02} {hour:02}:{minute:02}:{second:02}")
}

pub fn atomic_write_bytes(path: &Path, data: &[u8]) -> io::Result<()> {
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent)?;
    }
    let tmp_name = format!(
        "{}.tmp",
        path.file_name().and_then(|n| n.to_str()).unwrap_or("file")
    );
    let tmp = path.with_file_name(tmp_name);
    fs::write(&tmp, data)?;
    if path.exists() {
        let _ = fs::remove_file(path);
    }
    fs::rename(&tmp, path)
}

pub fn atomic_write_json<T: Serialize>(path: &Path, obj: &T) -> Result<(), String> {
    let bytes = serde_json::to_vec_pretty(obj).map_err(|e| format!("JSON serialize error: {e}"))?;
    atomic_write_bytes(path, &bytes).map_err(|e| format!("Write error ({}): {e}", path.display()))
}

pub fn read_json<T: DeserializeOwned>(path: &Path) -> Option<T> {
    let bytes = fs::read(path).ok()?;
    serde_json::from_slice(&bytes).ok()
}

const DPAPI_MAGIC: &[u8] = b"FNU_DPAPI1:";

#[cfg(windows)]
mod dpapi {
    use std::ffi::c_void;
    use std::ptr;

    #[repr(C)]
    struct DataBlob {
        cb_data: u32,
        pb_data: *mut u8,
    }

    #[link(name = "crypt32")]
    extern "system" {
        fn CryptProtectData(
            p_data_in: *const DataBlob,
            sz_data_descr: *const u16,
            p_optional_entropy: *const DataBlob,
            pv_reserved: *mut c_void,
            p_prompt_struct: *mut c_void,
            dw_flags: u32,
            p_data_out: *mut DataBlob,
        ) -> i32;
        fn CryptUnprotectData(
            p_data_in: *const DataBlob,
            ppsz_data_descr: *mut *mut u16,
            p_optional_entropy: *const DataBlob,
            pv_reserved: *mut c_void,
            p_prompt_struct: *mut c_void,
            dw_flags: u32,
            p_data_out: *mut DataBlob,
        ) -> i32;
    }

    #[link(name = "kernel32")]
    extern "system" {
        fn LocalFree(h_mem: *mut c_void) -> *mut c_void;
    }

    const CRYPTPROTECT_UI_FORBIDDEN: u32 = 0x1;

    pub fn protect(plain: &[u8]) -> Result<Vec<u8>, String> {
        let mut in_buf = plain.to_vec();
        let in_blob = DataBlob {
            cb_data: in_buf.len() as u32,
            pb_data: in_buf.as_mut_ptr(),
        };
        let mut out_blob = DataBlob {
            cb_data: 0,
            pb_data: ptr::null_mut(),
        };
        let ok = unsafe {
            CryptProtectData(
                &in_blob,
                ptr::null(),
                ptr::null(),
                ptr::null_mut(),
                ptr::null_mut(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out_blob,
            )
        };
        super::wipe_vec(&mut in_buf);
        if ok == 0 || out_blob.pb_data.is_null() {
            return Err("DPAPI CryptProtectData failed".to_string());
        }
        let slice =
            unsafe { std::slice::from_raw_parts(out_blob.pb_data, out_blob.cb_data as usize) };
        let res = slice.to_vec();
        unsafe {
            LocalFree(out_blob.pb_data as *mut c_void);
        }
        Ok(res)
    }

    pub fn unprotect(cipher: &[u8]) -> Result<Vec<u8>, String> {
        let mut in_buf = cipher.to_vec();
        let in_blob = DataBlob {
            cb_data: in_buf.len() as u32,
            pb_data: in_buf.as_mut_ptr(),
        };
        let mut out_blob = DataBlob {
            cb_data: 0,
            pb_data: ptr::null_mut(),
        };
        let ok = unsafe {
            CryptUnprotectData(
                &in_blob,
                ptr::null_mut(),
                ptr::null(),
                ptr::null_mut(),
                ptr::null_mut(),
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out_blob,
            )
        };
        if ok == 0 || out_blob.pb_data.is_null() {
            return Err("DPAPI CryptUnprotectData failed".to_string());
        }
        let slice =
            unsafe { std::slice::from_raw_parts_mut(out_blob.pb_data, out_blob.cb_data as usize) };
        let res = slice.to_vec();
        super::wipe_vec(slice);
        unsafe {
            LocalFree(out_blob.pb_data as *mut c_void);
        }
        Ok(res)
    }
}

fn wipe_vec(buf: &mut [u8]) {
    for b in buf.iter_mut() {
        unsafe { std::ptr::write_volatile(b, 0) };
    }
    std::sync::atomic::compiler_fence(std::sync::atomic::Ordering::SeqCst);
}

pub fn write_dpapi_json<T: Serialize>(path: &Path, obj: &T) -> Result<(), String> {
    let mut plain = serde_json::to_vec(obj).map_err(|e| format!("JSON serialize error: {e}"))?;
    #[cfg(windows)]
    {
        let protected = dpapi::protect(&plain);
        wipe_vec(&mut plain);
        let protected = protected?;
        let mut out = Vec::with_capacity(DPAPI_MAGIC.len() + protected.len());
        out.extend_from_slice(DPAPI_MAGIC);
        out.extend_from_slice(&protected);
        atomic_write_bytes(path, &out).map_err(|e| format!("Secure write error: {e}"))
    }
    #[cfg(not(windows))]
    {
        #[cfg(unix)]
        if let Some(parent) = path.parent() {
            let _ = fs::create_dir_all(parent);
            let _ = fs::set_permissions(parent, fs::Permissions::from_mode(0o700));
        }
        let res = atomic_write_bytes(path, &plain).map_err(|e| format!("Write error: {e}"));
        wipe_vec(&mut plain);
        #[cfg(unix)]
        if res.is_ok() {
            let _ = fs::set_permissions(path, fs::Permissions::from_mode(0o600));
        }
        res
    }
}

pub fn read_dpapi_json<T: DeserializeOwned>(path: &Path) -> Option<T> {
    let raw = fs::read(path).ok()?;
    if raw.starts_with(DPAPI_MAGIC) {
        #[cfg(windows)]
        {
            let mut plain = dpapi::unprotect(&raw[DPAPI_MAGIC.len()..]).ok()?;
            let parsed = serde_json::from_slice(&plain).ok();
            wipe_vec(&mut plain);
            return parsed;
        }
        #[cfg(not(windows))]
        {
            return None;
        }
    }
    serde_json::from_slice(&raw).ok()
}

pub fn read_auth_json<T: DeserializeOwned>() -> Option<T> {
    read_dpapi_json(&auth_file())
}

pub fn sanitize_id(raw: &str) -> String {
    raw.chars()
        .filter(|c| c.is_ascii_alphanumeric() || *c == '_' || *c == '-')
        .collect()
}

pub fn read_u32_le_at(buf: &[u8], off: usize) -> u32 {
    u32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]])
}

pub fn read_i32_le_at(buf: &[u8], off: usize) -> i32 {
    i32::from_le_bytes([buf[off], buf[off + 1], buf[off + 2], buf[off + 3]])
}

pub fn read_u40_be_at(buf: &[u8], off: usize) -> u64 {
    ((buf[off] as u64) << 32)
        | ((buf[off + 1] as u64) << 24)
        | ((buf[off + 2] as u64) << 16)
        | ((buf[off + 3] as u64) << 8)
        | (buf[off + 4] as u64)
}

pub fn read_u40_le_at(buf: &[u8], off: usize) -> u64 {
    (buf[off] as u64)
        | ((buf[off + 1] as u64) << 8)
        | ((buf[off + 2] as u64) << 16)
        | ((buf[off + 3] as u64) << 24)
        | ((buf[off + 4] as u64) << 32)
}

pub fn read_u24_le_at(buf: &[u8], off: usize) -> usize {
    (buf[off] as usize) | ((buf[off + 1] as usize) << 8) | ((buf[off + 2] as usize) << 16)
}

pub fn fmt_bytes(n: u64) -> String {
    let mut v = n as f64;
    let units = ["B", "KB", "MB", "GB", "TB"];
    for (i, u) in units.iter().enumerate() {
        if v.abs() < 1024.0 || i == units.len() - 1 {
            return if i == 0 {
                format!("{n} B")
            } else {
                format!("{v:.2} {u}")
            };
        }
        v /= 1024.0;
    }
    format!("{n} B")
}

pub fn safe_join(base: &Path, rel: &str) -> Result<PathBuf, String> {
    let rel_norm = rel.replace('\\', "/");
    let rel_path = Path::new(&rel_norm);
    if rel_path.is_absolute() {
        return Err(format!("Unsafe absolute path rejected: {rel}"));
    }
    let mut out = base.to_path_buf();
    for comp in rel_path.components() {
        match comp {
            Component::Normal(c) => out.push(c),
            Component::CurDir => {}
            Component::ParentDir | Component::RootDir | Component::Prefix(_) => {
                return Err(format!("Unsafe path rejected: {rel}"));
            }
        }
    }
    Ok(out)
}

pub fn norm_tags<S: AsRef<str>>(tags: &[S]) -> Vec<String> {
    let mut out = Vec::new();
    for t in tags {
        let s = t.as_ref().trim();
        if !s.is_empty() && !out.iter().any(|x: &String| x == s) {
            out.push(s.to_string());
        }
    }
    out
}

pub fn sha1_hex(bytes: &[u8]) -> String {
    let mut hasher = Sha1::new();
    hasher.update(bytes);
    hex::encode(hasher.finalize())
}

pub fn sha1_file(path: &Path) -> io::Result<String> {
    let mut fh = File::open(path)?;
    let mut hasher = Sha1::new();
    let mut buf = vec![0u8; 2 * 1024 * 1024];
    loop {
        if is_cancelled() {
            return Err(io::Error::new(io::ErrorKind::Interrupted, "Cancelled"));
        }
        let n = fh.read(&mut buf)?;
        if n == 0 {
            break;
        }
        hasher.update(&buf[..n]);
    }
    Ok(hex::encode(hasher.finalize()))
}

pub fn file_mtime_ns(meta: &fs::Metadata) -> i128 {
    meta.modified()
        .ok()
        .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
        .map(|d| d.as_nanos() as i128)
        .unwrap_or(0)
}

pub fn disk_free_for(install_dir: &Path) -> u64 {
    #[cfg(windows)]
    {
        let mut p = install_dir.to_path_buf();
        while !p.exists() {
            match p.parent() {
                Some(parent) if parent != p => p = parent.to_path_buf(),
                _ => break,
            }
        }
        use std::os::windows::ffi::OsStrExt;
        extern "system" {
            fn GetDiskFreeSpaceExW(
                lp_directory_name: *const u16,
                lp_free_bytes_available_to_caller: *mut u64,
                lp_total_number_of_bytes: *mut u64,
                lp_total_number_of_free_bytes: *mut u64,
            ) -> i32;
        }
        let wide: Vec<u16> = p.as_os_str().encode_wide().chain(Some(0)).collect();
        let mut avail: u64 = 0;
        let mut total: u64 = 0;
        let mut total_free: u64 = 0;
        let ok =
            unsafe { GetDiskFreeSpaceExW(wide.as_ptr(), &mut avail, &mut total, &mut total_free) };
        if ok != 0 {
            return avail;
        }
    }
    #[cfg(unix)]
    {
        let mut p = install_dir.to_path_buf();
        while !p.exists() {
            match p.parent() {
                Some(parent) if parent != p => p = parent.to_path_buf(),
                _ => break,
            }
        }
        if let Ok(out) = std::process::Command::new("df")
            .args(["-Pk", "--"])
            .arg(&p)
            .output()
        {
            if out.status.success() {
                let text = String::from_utf8_lossy(&out.stdout);
                if let Some(line) = text.lines().nth(1) {
                    let cols: Vec<&str> = line.split_whitespace().collect();
                    if cols.len() >= 4 {
                        if let Ok(kb) = cols[3].parse::<u64>() {
                            return kb.saturating_mul(1024);
                        }
                    }
                }
            }
        }
    }
    let _ = install_dir;
    0
}

pub fn http_client(timeout_secs: u64) -> reqwest::blocking::Client {
    reqwest::blocking::Client::builder()
        .no_proxy()
        .user_agent(crate::constants::USER_AGENT)
        .connect_timeout(std::time::Duration::from_secs(10))
        .timeout(std::time::Duration::from_secs(timeout_secs))
        .tcp_nodelay(true)
        .tcp_keepalive(Some(std::time::Duration::from_secs(30)))
        .pool_max_idle_per_host(32)
        .pool_idle_timeout(Some(std::time::Duration::from_secs(90)))
        .build()
        .unwrap_or_else(|_| reqwest::blocking::Client::new())
}
