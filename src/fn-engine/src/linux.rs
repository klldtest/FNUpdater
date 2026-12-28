#[cfg(target_os = "linux")]
use std::fs::{self, OpenOptions};
#[cfg(target_os = "linux")]
use std::io::Read;
#[cfg(target_os = "linux")]
use std::os::unix::fs::{FileExt, PermissionsExt};
#[cfg(target_os = "linux")]
use std::path::{Path, PathBuf};
#[cfg(target_os = "linux")]
use std::process::{Child, Command};
#[cfg(target_os = "linux")]
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
#[cfg(target_os = "linux")]
use std::sync::{Arc, Mutex};
#[cfg(target_os = "linux")]
use std::thread;
#[cfg(target_os = "linux")]
use std::time::{Duration, Instant, SystemTime};

use serde_json::{json, Value};

#[cfg(any(target_os = "linux", test))]
fn item(id: &str, label: &str, status: &str, detail: &str) -> Value {
    json!({
        "id": id,
        "label": label,
        "status": status,
        "detail": detail,
    })
}

#[cfg(any(target_os = "linux", test))]
fn checks_ready(checks: &[Value]) -> bool {
    if checks.is_empty() {
        return false;
    }
    checks.iter().all(|c| {
        let id = c.get("id").and_then(|v| v.as_str()).unwrap_or("");
        let status = c.get("status").and_then(|v| v.as_str()).unwrap_or("");
        match id {
            "signed_kernel" | "measured_boot" => status != "fail",
            _ => status == "ok",
        }
    })
}

#[cfg(any(target_os = "linux", test))]
pub fn parse_secure_boot(output: &str) -> (&'static str, &'static str) {
    let low = output.to_ascii_lowercase();
    if low.contains("secureboot enabled") {
        ("ok", "Secure Boot enabled")
    } else if low.contains("secureboot disabled") {
        ("fail", "Secure Boot disabled")
    } else {
        ("unknown", "Could not determine Secure Boot state")
    }
}

#[cfg(any(target_os = "linux", test))]
pub fn parse_tpm(raw: &str) -> (&'static str, &'static str) {
    let v = raw.trim();
    if v == "2" {
        ("ok", "TPM 2.0 detected")
    } else if v.is_empty() {
        ("unknown", "TPM version unavailable")
    } else {
        ("fail", "TPM 2.0 required")
    }
}

#[cfg(any(target_os = "linux", test))]
pub fn parse_lockdown(raw: &str) -> (&'static str, &'static str) {
    let low = raw.to_ascii_lowercase();
    if low.contains("[integrity]") {
        ("ok", "Kernel lockdown is integrity")
    } else if low.contains("[confidentiality]") {
        ("ok", "Kernel lockdown is confidentiality")
    } else if low.contains("[none]") {
        ("fail", "Kernel lockdown is none (needs integrity)")
    } else {
        ("unknown", "Could not read kernel lockdown mode")
    }
}

#[cfg(any(target_os = "linux", test))]
pub fn parse_bpf_lsm(raw: &str) -> (&'static str, &'static str) {
    if raw
        .split(',')
        .map(|s| s.trim().to_ascii_lowercase())
        .any(|s| s == "bpf")
    {
        ("ok", "BPF LSM is active")
    } else if raw.trim().is_empty() {
        ("unknown", "Could not read active LSM list")
    } else {
        ("fail", "bpf missing from /sys/kernel/security/lsm")
    }
}

#[cfg(any(target_os = "linux", test))]
pub fn parse_kexec(raw: &str) -> (&'static str, &'static str) {
    let v = raw.trim();
    if v == "1" {
        ("ok", "kexec_load_disabled = 1")
    } else if v == "0" {
        (
            "fail",
            "kexec is enabled (needs kernel.kexec_load_disabled=1)",
        )
    } else {
        ("unknown", "Could not read kexec_load_disabled")
    }
}

#[cfg(target_os = "linux")]
pub fn runner_path() -> PathBuf {
    crate::util::local_dir().join("bin").join("umu-run")
}

#[cfg(target_os = "linux")]
pub fn find_runner(configured: &str) -> Option<PathBuf> {
    let trimmed = configured.trim();
    if !trimmed.is_empty() {
        let p = PathBuf::from(trimmed);
        if p.is_file() {
            return Some(p);
        }
    }
    let managed = runner_path();
    if managed.is_file() {
        return Some(managed);
    }
    if let Ok(paths) = std::env::var("PATH") {
        for dir in paths.split(':') {
            if dir.is_empty() {
                continue;
            }
            let cand = Path::new(dir).join("umu-run");
            if cand.is_file() {
                return Some(cand);
            }
        }
    }
    None
}

#[cfg(target_os = "linux")]
pub fn check_readiness() -> Value {
    let mut checks = Vec::new();

    let (sb_st, sb_det) = match Command::new("mokutil").arg("--sb-state").output() {
        Ok(out) => {
            let text = format!(
                "{}{}",
                String::from_utf8_lossy(&out.stdout),
                String::from_utf8_lossy(&out.stderr)
            );
            let (st, det) = parse_secure_boot(&text);
            (st, det.to_string())
        }
        Err(_) => ("unknown", "mokutil not found".to_string()),
    };
    checks.push(item("secure_boot", "Secure Boot", sb_st, &sb_det));

    let (tpm_st, tpm_det) = match fs::read_to_string("/sys/class/tpm/tpm0/tpm_version_major") {
        Ok(s) => {
            let (st, det) = parse_tpm(&s);
            (st, det.to_string())
        }
        Err(_) => (
            "unknown",
            "/sys/class/tpm/tpm0/tpm_version_major missing".to_string(),
        ),
    };
    checks.push(item("tpm", "TPM 2.0", tpm_st, &tpm_det));

    let (ld_st, ld_det) = match fs::read_to_string("/sys/kernel/security/lockdown") {
        Ok(s) => {
            let (st, det) = parse_lockdown(&s);
            (st, det.to_string())
        }
        Err(_) => (
            "unknown",
            "/sys/kernel/security/lockdown unreadable".to_string(),
        ),
    };
    checks.push(item("lockdown", "Kernel Lockdown", ld_st, &ld_det));

    let (bpf_st, bpf_det) = match fs::read_to_string("/sys/kernel/security/lsm") {
        Ok(s) => parse_bpf_lsm(&s),
        Err(_) => ("unknown", "/sys/kernel/security/lsm unreadable"),
    };
    checks.push(item("bpf_lsm", "BPF LSM", bpf_st, bpf_det));

    let (kx_st, kx_det) = match fs::read_to_string("/proc/sys/kernel/kexec_load_disabled") {
        Ok(s) => parse_kexec(&s),
        Err(_) => ("unknown", "/proc/sys/kernel/kexec_load_disabled unreadable"),
    };
    checks.push(item("kexec", "Kexec Disabled", kx_st, kx_det));

    let (io_st, io_det) = if fs::read_dir("/sys/class/iommu")
        .map(|mut rd| rd.next().is_some())
        .unwrap_or(false)
    {
        ("ok", "IOMMU entries found")
    } else {
        (
            "unknown",
            "Check BIOS VT-d / AMD-Vi and iommu.passthrough=0",
        )
    };
    checks.push(item("iommu", "IOMMU", io_st, io_det));

    let settings = crate::util::read_json::<Value>(&crate::util::settings_file());
    let cfg_runner = settings
        .as_ref()
        .and_then(|v| v.get("linux_runner"))
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let (rn_st, rn_det) = match find_runner(cfg_runner) {
        Some(p) => ("ok", format!("Found {}", p.display())),
        None => (
            "fail",
            "umu-run not found; install umu-launcher or set linux_runner".to_string(),
        ),
    };
    checks.push(item("runner", "Proton Runner", rn_st, &rn_det));

    checks.push(item(
        "signed_kernel",
        "Signed Kernel & Modules",
        "unknown",
        "verified by Easy Anti-Cheat at launch",
    ));
    checks.push(item(
        "measured_boot",
        "Measured Boot",
        "unknown",
        "verified by Easy Anti-Cheat at launch",
    ));

    let ready = checks_ready(&checks);
    json!({
        "ok": true,
        "supported": true,
        "ready": ready,
        "checks": checks,
    })
}

#[cfg(target_os = "linux")]
pub fn install_runner() -> Result<(PathBuf, String), String> {
    let client = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(60))
        .user_agent("FNUpdater/1.1.0")
        .build()
        .map_err(|e| format!("HTTP client error: {e}"))?;

    let rel: Value = client
        .get("https://api.github.com/repos/Open-Wine-Components/umu-launcher/releases/latest")
        .send()
        .map_err(|e| format!("Failed to reach GitHub releases: {e}"))?
        .error_for_status()
        .map_err(|e| format!("GitHub releases returned error: {e}"))?
        .json()
        .map_err(|e| format!("Invalid GitHub release JSON: {e}"))?;

    let version = rel
        .get("tag_name")
        .and_then(|v| v.as_str())
        .unwrap_or("latest")
        .to_string();

    let dl_url = rel
        .get("assets")
        .and_then(|v| v.as_array())
        .and_then(|arr| {
            arr.iter().find_map(|a| {
                let name = a.get("name").and_then(|v| v.as_str())?;
                if name.ends_with("-zipapp.tar") {
                    a.get("browser_download_url")
                        .and_then(|v| v.as_str())
                        .map(str::to_string)
                } else {
                    None
                }
            })
        })
        .ok_or_else(|| "umu-launcher zipapp asset not found in latest release.".to_string())?;

    if !dl_url.starts_with("https://github.com/")
        && !dl_url.starts_with("https://objects.githubusercontent.com/")
    {
        return Err("Unexpected download host for umu-launcher.".to_string());
    }

    let bytes = client
        .get(&dl_url)
        .send()
        .map_err(|e| format!("Failed to download umu-launcher: {e}"))?
        .error_for_status()
        .map_err(|e| format!("Download failed: {e}"))?
        .bytes()
        .map_err(|e| format!("Failed reading download body: {e}"))?;

    let bin_dir = crate::util::local_dir().join("bin");
    let tmp_dir = crate::util::local_dir().join("cache").join("umu_tmp");
    let _ = fs::remove_dir_all(&tmp_dir);
    fs::create_dir_all(&bin_dir).map_err(|e| format!("Failed to create bin dir: {e}"))?;
    fs::create_dir_all(&tmp_dir).map_err(|e| format!("Failed to create temp dir: {e}"))?;

    let tar_path = tmp_dir.join("umu-zipapp.tar");
    fs::write(&tar_path, &bytes).map_err(|e| format!("Failed to save archive: {e}"))?;

    let out = Command::new("tar")
        .args([
            "-xf",
            &tar_path.to_string_lossy(),
            "-C",
            &tmp_dir.to_string_lossy(),
        ])
        .output()
        .map_err(|e| format!("Failed to run tar: {e}"))?;
    if !out.status.success() {
        let _ = fs::remove_dir_all(&tmp_dir);
        return Err(format!(
            "tar extraction failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }

    let cand_a = tmp_dir.join("umu").join("umu-run");
    let cand_b = tmp_dir.join("umu-run");
    let extracted = if cand_a.is_file() {
        cand_a
    } else if cand_b.is_file() {
        cand_b
    } else {
        let _ = fs::remove_dir_all(&tmp_dir);
        return Err("umu-run binary not found inside zipapp archive.".to_string());
    };

    let dest = runner_path();
    fs::copy(&extracted, &dest).map_err(|e| format!("Failed to install umu-run: {e}"))?;
    let mut perms = fs::metadata(&dest)
        .map_err(|e| format!("Failed to read umu-run metadata: {e}"))?
        .permissions();
    perms.set_mode(0o755);
    fs::set_permissions(&dest, perms)
        .map_err(|e| format!("Failed to mark umu-run executable: {e}"))?;
    let _ = fs::remove_dir_all(&tmp_dir);

    Ok((dest, version))
}

#[cfg(target_os = "linux")]
pub fn ensure_proton() -> Result<(), String> {
    let home = std::env::var("HOME").unwrap_or_default();
    if home.is_empty() {
        return Err("HOME environment variable is not set.".to_string());
    }
    let compat_dir = PathBuf::from(&home)
        .join(".local")
        .join("share")
        .join("Steam")
        .join("compatibilitytools.d");
    fs::create_dir_all(&compat_dir)
        .map_err(|e| format!("Failed to create compatibilitytools.d: {e}"))?;

    crate::util::phase("launch", "Fetching latest GE-Proton release...");
    let client = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(120))
        .user_agent("FNUpdater/1.1.0")
        .build()
        .map_err(|e| format!("HTTP client error: {e}"))?;

    let rel: Value = client
        .get("https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases/latest")
        .send()
        .map_err(|e| format!("Failed to reach GE-Proton releases: {e}"))?
        .error_for_status()
        .map_err(|e| format!("GE-Proton releases error: {e}"))?
        .json()
        .map_err(|e| format!("Invalid GE-Proton release JSON: {e}"))?;

    let (asset_name, dl_url, total_size) = rel
        .get("assets")
        .and_then(|v| v.as_array())
        .and_then(|arr| {
            arr.iter().find_map(|a| {
                let name = a.get("name").and_then(|v| v.as_str())?;
                let low = name.to_ascii_lowercase();
                if low.ends_with(".tar.gz") && !low.contains("aarch64") && !low.contains("arm64") {
                    let url = a.get("browser_download_url").and_then(|v| v.as_str())?;
                    let size = a.get("size").and_then(|v| v.as_u64()).unwrap_or(0);
                    Some((name.to_string(), url.to_string(), size))
                } else {
                    None
                }
            })
        })
        .ok_or_else(|| "GE-Proton .tar.gz asset not found in latest release.".to_string())?;

    if !dl_url.starts_with("https://github.com/")
        && !dl_url.starts_with("https://objects.githubusercontent.com/")
    {
        return Err("Unexpected download host for GE-Proton.".to_string());
    }

    let label = asset_name.trim_end_matches(".tar.gz").to_string();
    let cache_dir = crate::util::local_dir().join("cache");
    fs::create_dir_all(&cache_dir).map_err(|e| format!("Failed to create cache dir: {e}"))?;
    let tar_path = cache_dir.join(&asset_name);

    let file = OpenOptions::new()
        .create(true)
        .write(true)
        .truncate(true)
        .open(&tar_path)
        .map_err(|e| format!("Failed to create temp archive: {e}"))?;
    if total_size > 0 {
        file.set_len(total_size)
            .map_err(|e| format!("Failed to preallocate archive: {e}"))?;
    }
    let file = Arc::new(file);
    let done = Arc::new(AtomicU64::new(0));
    let failed = Arc::new(AtomicBool::new(false));
    let err_msg = Arc::new(Mutex::new(String::new()));

    let threads: u64 = if total_size >= 8 * 1024 * 1024 { 8 } else { 1 };
    let chunk = if total_size > 0 {
        total_size.div_ceil(threads)
    } else {
        0
    };

    let done_c = Arc::clone(&done);
    let stop = Arc::new(AtomicBool::new(false));
    let stop_c = Arc::clone(&stop);
    let label_c = label.clone();
    let reporter = thread::spawn(move || {
        let mut last_done = 0u64;
        let mut last_at = Instant::now();
        while !stop_c.load(Ordering::Relaxed) {
            thread::sleep(Duration::from_millis(250));
            let cur = done_c.load(Ordering::Relaxed);
            let now = Instant::now();
            let dt = now.duration_since(last_at).as_secs_f64().max(0.001);
            let speed = if cur >= last_done {
                (cur - last_done) as f64 / dt
            } else {
                0.0
            };
            last_done = cur;
            last_at = now;
            let pct = if total_size > 0 {
                (cur as f64 / total_size as f64 * 100.0).clamp(0.0, 99.0)
            } else {
                0.0
            };
            crate::util::emit(json!({
                "type": "progress",
                "phase": "download",
                "done": cur,
                "total": total_size,
                "files_done": 0,
                "files_total": 1,
                "speed": speed,
                "percent": pct,
                "label": label_c,
            }));
        }
    });

    let mut handles = Vec::new();
    for i in 0..threads {
        let start = i * chunk;
        if total_size > 0 && start >= total_size {
            break;
        }
        let end = if total_size > 0 {
            ((i + 1) * chunk - 1).min(total_size - 1)
        } else {
            0
        };
        let url = dl_url.clone();
        let file = Arc::clone(&file);
        let done = Arc::clone(&done);
        let failed = Arc::clone(&failed);
        let err_msg = Arc::clone(&err_msg);
        let use_range = total_size > 0 && threads > 1;
        handles.push(thread::spawn(move || {
            let Ok(c) = reqwest::blocking::Client::builder()
                .timeout(Duration::from_secs(300))
                .user_agent("FNUpdater/1.1.0")
                .build()
            else {
                failed.store(true, Ordering::Relaxed);
                return;
            };
            let mut req = c.get(&url);
            if use_range {
                req = req.header("Range", format!("bytes={start}-{end}"));
            }
            let mut resp = match req.send().and_then(|r| r.error_for_status()) {
                Ok(r) => r,
                Err(e) => {
                    if let Ok(mut m) = err_msg.lock() {
                        *m = format!("GE-Proton download failed: {e}");
                    }
                    failed.store(true, Ordering::Relaxed);
                    return;
                }
            };
            let mut buf = vec![0u8; 256 * 1024];
            let mut offset = start;
            loop {
                if crate::util::is_cancelled() || failed.load(Ordering::Relaxed) {
                    return;
                }
                match resp.read(&mut buf) {
                    Ok(0) => break,
                    Ok(n) => {
                        if let Err(e) = file.write_all_at(&buf[..n], offset) {
                            if let Ok(mut m) = err_msg.lock() {
                                *m = format!("Disk write error: {e}");
                            }
                            failed.store(true, Ordering::Relaxed);
                            return;
                        }
                        offset += n as u64;
                        done.fetch_add(n as u64, Ordering::Relaxed);
                    }
                    Err(e) => {
                        if let Ok(mut m) = err_msg.lock() {
                            *m = format!("Stream read error: {e}");
                        }
                        failed.store(true, Ordering::Relaxed);
                        return;
                    }
                }
            }
        }));
    }

    for h in handles {
        let _ = h.join();
    }
    stop.store(true, Ordering::Relaxed);
    let _ = reporter.join();
    drop(file);

    if crate::util::is_cancelled() {
        let _ = fs::remove_file(&tar_path);
        return Err("__CANCELLED__".to_string());
    }
    if failed.load(Ordering::Relaxed) {
        let _ = fs::remove_file(&tar_path);
        let msg = err_msg
            .lock()
            .map(|m| m.clone())
            .unwrap_or_else(|_| "GE-Proton download failed.".to_string());
        return Err(if msg.is_empty() {
            "GE-Proton download failed.".to_string()
        } else {
            msg
        });
    }

    crate::util::phase("launch", &format!("Extracting {label}..."));
    let out = Command::new("tar")
        .args([
            "-xzf",
            &tar_path.to_string_lossy(),
            "-C",
            &compat_dir.to_string_lossy(),
        ])
        .output()
        .map_err(|e| format!("Failed to extract GE-Proton: {e}"))?;
    let _ = fs::remove_file(&tar_path);
    if !out.status.success() {
        return Err(format!(
            "Failed to extract GE-Proton: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }
    crate::util::emit(json!({
        "type": "progress",
        "phase": "download",
        "done": total_size,
        "total": total_size,
        "files_done": 1,
        "files_total": 1,
        "speed": 0.0,
        "percent": 100.0,
        "label": label,
    }));
    Ok(())
}

#[cfg(target_os = "linux")]
fn umu_cache_dir() -> PathBuf {
    if let Ok(xdg) = std::env::var("XDG_CACHE_HOME") {
        if !xdg.trim().is_empty() {
            return PathBuf::from(xdg).join("umu");
        }
    }
    std::env::var("HOME")
        .map(|home| PathBuf::from(home).join(".cache").join("umu"))
        .unwrap_or_else(|_| PathBuf::from(".cache/umu"))
}

#[cfg(target_os = "linux")]
fn steam_compat_dir() -> PathBuf {
    std::env::var("HOME")
        .map(|home| {
            PathBuf::from(home)
                .join(".local")
                .join("share")
                .join("Steam")
                .join("compatibilitytools.d")
        })
        .unwrap_or_else(|_| PathBuf::from("compatibilitytools.d"))
}

#[cfg(target_os = "linux")]
pub fn find_proton_dir() -> Option<PathBuf> {
    let dir = steam_compat_dir();
    let entries = fs::read_dir(dir).ok()?;
    let mut found: Vec<PathBuf> = entries
        .flatten()
        .filter_map(|entry| {
            let name = entry.file_name().to_string_lossy().to_string();
            let low = name.to_ascii_lowercase();
            let p = entry.path();
            if name.starts_with("GE-Proton")
                && !low.contains("aarch64")
                && !low.contains("arm64")
                && p.join("proton").is_file()
            {
                Some(p)
            } else {
                None
            }
        })
        .collect();
    found.sort();
    found.pop()
}

#[cfg(target_os = "linux")]
pub fn proton_ready() -> bool {
    find_proton_dir().is_some()
}

#[cfg(target_os = "linux")]
fn umu_parts_progress() -> (u64, String) {
    let mut done = 0u64;
    let mut label = String::new();
    let mut best_mtime = SystemTime::UNIX_EPOCH;
    let mut stack = vec![umu_cache_dir()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            let path = entry.path();
            if path.is_dir() {
                stack.push(path);
                continue;
            }
            let name = entry.file_name().to_string_lossy().to_string();
            if name.ends_with(".parts") || name.ends_with(".tar.gz") {
                let Ok(meta) = entry.metadata() else {
                    continue;
                };
                let size = meta.len();
                let mtime = meta.modified().unwrap_or(SystemTime::UNIX_EPOCH);
                if mtime > best_mtime || (mtime == best_mtime && size >= done) {
                    best_mtime = mtime;
                    done = size;
                    label = name.trim_end_matches(".parts").to_string();
                }
            }
        }
    }
    (done, label)
}

#[cfg(target_os = "linux")]
fn proton_asset_size(asset_name: &str) -> u64 {
    if asset_name.is_empty() {
        return 0;
    }
    let Ok(client) = reqwest::blocking::Client::builder()
        .timeout(Duration::from_secs(15))
        .user_agent("FNUpdater/1.1.0")
        .build()
    else {
        return 0;
    };
    let Ok(resp) = client
        .get("https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases/latest")
        .send()
    else {
        return 0;
    };
    let Ok(body) = resp.json::<Value>() else {
        return 0;
    };
    body.get("assets")
        .and_then(|v| v.as_array())
        .and_then(|assets| {
            assets.iter().find_map(|asset| {
                let name = asset.get("name").and_then(|v| v.as_str())?;
                if name == asset_name {
                    asset.get("size").and_then(|v| v.as_u64())
                } else {
                    None
                }
            })
        })
        .unwrap_or(0)
}

#[cfg(target_os = "linux")]
pub fn wait_for_proton(child: &mut Child) -> Result<(), String> {
    let mut last_done = 0u64;
    let mut last_at = Instant::now();
    let mut total = 0u64;
    let mut saw_dl = false;
    crate::util::phase("launch", "Preparing GE-Proton...");
    loop {
        if crate::util::is_cancelled() {
            let _ = child.kill();
            return Err("__CANCELLED__".to_string());
        }
        let (done, label) = umu_parts_progress();
        if done > 0 {
            saw_dl = true;
            if total == 0 && !label.is_empty() {
                total = proton_asset_size(&label);
            }
        }
        let now = Instant::now();
        let dt = now.duration_since(last_at).as_secs_f64().max(0.001);
        let speed = if done >= last_done {
            (done - last_done) as f64 / dt
        } else {
            0.0
        };
        last_done = done;
        last_at = now;
        let ready = proton_ready();
        let pct = if ready {
            100.0
        } else if total > 0 {
            (done as f64 / total as f64 * 100.0).clamp(0.0, 99.0)
        } else {
            0.0
        };
        crate::util::emit(json!({
            "type": "progress",
            "phase": "download",
            "done": if ready && total > 0 { total } else { done },
            "total": total,
            "files_done": if ready { 1 } else { 0 },
            "files_total": 1,
            "speed": speed,
            "percent": pct,
            "label": if label.is_empty() { "GE-Proton" } else { label.as_str() },
        }));
        if ready && (saw_dl || done == 0) {
            return Ok(());
        }
        match child.try_wait() {
            Ok(Some(status)) => {
                if proton_ready() {
                    return Ok(());
                }
                return Err(format!(
                    "umu-run exited before GE-Proton finished downloading (status {status})."
                ));
            }
            Ok(None) => {}
            Err(e) => return Err(format!("Failed to watch umu-run: {e}")),
        }
        thread::sleep(Duration::from_millis(400));
    }
}

#[cfg(target_os = "linux")]
pub fn install_runner_json() -> Value {
    match install_runner() {
        Ok((path, version)) => json!({
            "ok": true,
            "path": path.to_string_lossy(),
            "version": version,
        }),
        Err(e) => json!({
            "ok": false,
            "error": e,
        }),
    }
}

#[cfg(not(target_os = "linux"))]
pub fn install_runner_json() -> Value {
    json!({
        "ok": false,
        "error": "Linux runner installation is only supported on Linux.",
    })
}

#[cfg(not(target_os = "linux"))]
pub fn check_readiness() -> Value {
    json!({
        "ok": true,
        "supported": false,
        "ready": false,
        "checks": [],
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parsers() {
        assert_eq!(parse_secure_boot("SecureBoot enabled\n").0, "ok");
        assert_eq!(parse_secure_boot("SecureBoot disabled").0, "fail");
        assert_eq!(
            parse_secure_boot("EFI variables not supported").0,
            "unknown"
        );

        assert_eq!(parse_tpm("2\n").0, "ok");
        assert_eq!(parse_tpm("1.2").0, "fail");
        assert_eq!(parse_tpm("").0, "unknown");

        assert_eq!(parse_lockdown("none [integrity] confidentiality").0, "ok");
        assert_eq!(parse_lockdown("none integrity [confidentiality]").0, "ok");
        assert_eq!(parse_lockdown("[none] integrity confidentiality").0, "fail");
        assert_eq!(parse_lockdown("?").0, "unknown");

        assert_eq!(parse_bpf_lsm("capability,lockdown,yama,bpf").0, "ok");
        assert_eq!(parse_bpf_lsm("capability,yama,apparmor").0, "fail");
        assert_eq!(parse_bpf_lsm("").0, "unknown");

        assert_eq!(parse_kexec("1\n").0, "ok");
        assert_eq!(parse_kexec("0").0, "fail");
        assert_eq!(parse_kexec("x").0, "unknown");
    }

    #[test]
    fn ready_checks() {
        let pass = vec![
            item("secure_boot", "Secure Boot", "ok", ""),
            item("runner", "Proton Runner", "ok", ""),
            item("signed_kernel", "Signed Kernel & Modules", "unknown", ""),
            item("measured_boot", "Measured Boot", "unknown", ""),
        ];
        assert!(checks_ready(&pass));

        let fail = vec![
            item("secure_boot", "Secure Boot", "fail", ""),
            item("runner", "Proton Runner", "ok", ""),
            item("signed_kernel", "Signed Kernel & Modules", "unknown", ""),
        ];
        assert!(!checks_ready(&fail));

        let unknown = vec![
            item("secure_boot", "Secure Boot", "unknown", ""),
            item("runner", "Proton Runner", "ok", ""),
        ];
        assert!(!checks_ready(&unknown));
        assert!(!checks_ready(&[]));
    }
}
