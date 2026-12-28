use std::fs;
use std::path::{Component, Path, PathBuf};
use std::time::{Duration, Instant};

use serde_json::json;

use crate::util::{emit, fmt_bytes, is_cancelled, log, phase};

const INSTALL_MARKERS: &[&str] = &[".fnupdater", ".egstore", "FortniteGame"];

struct ScanTotals {
    files: u64,
    bytes: u64,
}

struct RemoveOutcome {
    removed_files: u64,
    removed_bytes: u64,
    failed: Vec<serde_json::Value>,
    folder_removed: bool,
    cancelled: bool,
}

fn simplify_path(path: &Path) -> PathBuf {
    let s = path.to_string_lossy();
    if let Some(rest) = s.strip_prefix(r"\\?\UNC\") {
        PathBuf::from(format!(r"\\{rest}"))
    } else if let Some(rest) = s.strip_prefix(r"\\?\") {
        PathBuf::from(rest)
    } else {
        path.to_path_buf()
    }
}

fn path_key(path: &Path) -> String {
    path.to_string_lossy()
        .replace('/', "\\")
        .trim_end_matches('\\')
        .to_ascii_lowercase()
}

fn is_same_or_inside(child: &Path, parent: &Path) -> bool {
    let c = path_key(child);
    let p = path_key(parent);
    if c == p {
        return true;
    }
    c.strip_prefix(&p)
        .map(|rest| rest.starts_with('\\'))
        .unwrap_or(false)
}

fn env_paths(keys: &[&str]) -> Vec<PathBuf> {
    let mut out = Vec::new();
    for key in keys {
        if let Ok(val) = std::env::var(key) {
            let val = val.trim();
            if !val.is_empty() {
                out.push(PathBuf::from(val));
            }
        }
    }
    out
}

fn protected_targets() -> Vec<PathBuf> {
    let mut dirs = Vec::new();
    #[cfg(windows)]
    {
        dirs.extend(env_paths(&[
            "ProgramFiles",
            "ProgramFiles(x86)",
            "ProgramData",
        ]));
        if let Some(profile) = env_paths(&["USERPROFILE"]).into_iter().next() {
            dirs.push(profile.clone());
            for sub in [
                "Desktop",
                "Documents",
                "Downloads",
                "Pictures",
                "Music",
                "Videos",
                "OneDrive",
                "AppData",
            ] {
                dirs.push(profile.join(sub));
            }
        }
        dirs.extend(env_paths(&["APPDATA", "LOCALAPPDATA", "PUBLIC"]));
    }
    #[cfg(unix)]
    {
        for sys in [
            "/", "/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/opt", "/proc", "/root",
            "/run", "/sbin", "/srv", "/sys", "/tmp", "/usr", "/var", "/home",
        ] {
            dirs.push(PathBuf::from(sys));
        }
        if let Some(home) = env_paths(&["HOME"]).into_iter().next() {
            dirs.push(home.clone());
            for sub in [
                "Desktop",
                "Documents",
                "Downloads",
                "Pictures",
                "Music",
                "Videos",
                ".config",
                ".local",
            ] {
                dirs.push(home.join(sub));
            }
        }
    }
    dirs
}

fn validate_target(target: &Path) -> Result<(), String> {
    let normal_dirs = target
        .components()
        .filter(|c| matches!(c, Component::Normal(_)))
        .count();
    if normal_dirs == 0 {
        return Err("Uninstall blocked. This folder is a drive root.".to_string());
    }

    #[cfg(windows)]
    for win in env_paths(&["WINDIR", "SystemRoot"]) {
        if is_same_or_inside(target, &win) {
            return Err(format!(
                "Uninstall blocked. This folder is inside the Windows system folder:\n{}",
                target.display()
            ));
        }
    }

    #[cfg(unix)]
    {
        let in_run_media = is_same_or_inside(target, Path::new("/run/media"));
        for sys in [
            "/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/opt", "/proc", "/root", "/run",
            "/sbin", "/srv", "/sys", "/tmp", "/usr", "/var",
        ] {
            if sys == "/run" && in_run_media {
                continue;
            }
            if is_same_or_inside(target, Path::new(sys)) {
                return Err(format!(
                    "Uninstall blocked. This folder is inside a system folder:\n{}",
                    target.display()
                ));
            }
        }
    }

    for protected in protected_targets() {
        if is_same_or_inside(&protected, target) {
            return Err(format!(
                "Uninstall blocked. This folder is a protected system or user folder:\n{}",
                target.display()
            ));
        }
    }
    Ok(())
}

fn has_markers(dir: &Path) -> bool {
    INSTALL_MARKERS.iter().any(|name| dir.join(name).is_dir())
}

fn is_marker(path: &Path) -> bool {
    path.file_name()
        .and_then(|name| name.to_str())
        .map(|name| {
            INSTALL_MARKERS
                .iter()
                .any(|marker| name.eq_ignore_ascii_case(marker))
        })
        .unwrap_or(false)
}

fn is_link_like(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
        if (meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT) != 0 {
            return true;
        }
    }
    meta.file_type().is_symlink()
}

fn scan_tree(root: &Path) -> ScanTotals {
    let mut totals = ScanTotals { files: 0, bytes: 0 };
    let mut stack = vec![root.to_path_buf()];
    'outer: while let Some(dir) = stack.pop() {
        if is_cancelled() {
            break;
        }
        let Ok(entries) = fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            if is_cancelled() {
                break 'outer;
            }
            let path = entry.path();
            let Ok(meta) = fs::symlink_metadata(&path) else {
                continue;
            };
            if is_link_like(&meta) {
                totals.files += 1;
            } else if meta.is_dir() {
                stack.push(path);
            } else if meta.is_file() {
                totals.files += 1;
                totals.bytes += meta.len();
            }
        }
    }
    totals
}

fn remove_link(path: &Path) -> std::io::Result<()> {
    fs::remove_file(path).or_else(|_| fs::remove_dir(path))
}

#[allow(clippy::permissions_set_readonly_false)]
fn clear_readonly(path: &Path) -> bool {
    if let Ok(meta) = fs::symlink_metadata(path) {
        let mut perms = meta.permissions();
        if perms.readonly() {
            perms.set_readonly(false);
            let _ = fs::set_permissions(path, perms);
            return true;
        }
    }
    false
}

fn remove_file_force(path: &Path) -> std::io::Result<()> {
    match fs::remove_file(path) {
        Ok(()) => Ok(()),
        Err(first) => {
            if clear_readonly(path) {
                return fs::remove_file(path);
            }
            Err(first)
        }
    }
}

fn remove_dir_force(path: &Path) -> std::io::Result<()> {
    match fs::remove_dir(path) {
        Ok(()) => Ok(()),
        Err(first) => {
            if clear_readonly(path) {
                return fs::remove_dir(path);
            }
            Err(first)
        }
    }
}

fn failure_entry(path: &Path, err: &std::io::Error) -> serde_json::Value {
    json!({
        "name": path.file_name().unwrap_or_default().to_string_lossy(),
        "error": err.to_string(),
    })
}

fn remove_tree(root: &Path, totals: &ScanTotals) -> RemoveOutcome {
    let mut outcome = RemoveOutcome {
        removed_files: 0,
        removed_bytes: 0,
        failed: Vec::new(),
        folder_removed: false,
        cancelled: false,
    };
    let mut dirs: Vec<PathBuf> = Vec::new();
    let mut stack = vec![root.to_path_buf()];
    let mut deferred_markers: Vec<PathBuf> = Vec::new();
    let mut files_done = 0u64;
    let mut bytes_done = 0u64;
    let mut last_progress = Instant::now();
    let mut cancelled = false;

    let percent = |bytes_done: u64, files_done: u64| -> f64 {
        if totals.bytes > 0 {
            (bytes_done as f64 / totals.bytes as f64 * 100.0).clamp(0.0, 100.0)
        } else if totals.files > 0 {
            (files_done as f64 / totals.files as f64 * 100.0).clamp(0.0, 100.0)
        } else {
            100.0
        }
    };

    let emit_progress = |files_done: u64, bytes_done: u64| {
        emit(json!({
            "type": "progress",
            "phase": "uninstall",
            "done": bytes_done,
            "total": totals.bytes,
            "files_done": files_done,
            "files_total": totals.files,
            "speed": 0.0,
            "percent": percent(bytes_done, files_done),
        }));
    };

    loop {
        while let Some(dir) = stack.pop() {
            if is_cancelled() {
                cancelled = true;
                break;
            }
            dirs.push(dir.clone());
            let entries = match fs::read_dir(&dir) {
                Ok(entries) => entries,
                Err(ex) => {
                    outcome.failed.push(failure_entry(&dir, &ex));
                    continue;
                }
            };
            for entry in entries.flatten() {
                if is_cancelled() {
                    cancelled = true;
                    break;
                }
                let path = entry.path();
                let Ok(meta) = fs::symlink_metadata(&path) else {
                    continue;
                };
                if is_link_like(&meta) {
                    match remove_link(&path) {
                        Ok(()) => outcome.removed_files += 1,
                        Err(ex) => outcome.failed.push(failure_entry(&path, &ex)),
                    }
                    files_done += 1;
                } else if meta.is_dir() {
                    if dir == root && is_marker(&path) {
                        deferred_markers.push(path);
                    } else {
                        stack.push(path);
                    }
                    continue;
                } else {
                    let size = meta.len();
                    match remove_file_force(&path) {
                        Ok(()) => {
                            outcome.removed_files += 1;
                            outcome.removed_bytes += size;
                        }
                        Err(ex) => outcome.failed.push(failure_entry(&path, &ex)),
                    }
                    files_done += 1;
                    bytes_done += size;
                }
                if last_progress.elapsed() >= Duration::from_millis(120) {
                    last_progress = Instant::now();
                    emit_progress(files_done, bytes_done);
                }
            }
            if cancelled {
                break;
            }
        }
        if cancelled || deferred_markers.is_empty() {
            break;
        }
        stack.append(&mut deferred_markers);
    }

    outcome.cancelled = cancelled;
    if !cancelled {
        for dir in dirs.into_iter().rev() {
            let _ = remove_dir_force(&dir);
        }
    }
    outcome.folder_removed = !root.exists();
    emit_progress(files_done, bytes_done);
    outcome
}

pub fn uninstall(install_dir: &Path) -> Result<(), String> {
    let started = Instant::now();
    let input = install_dir.to_string_lossy().trim().to_string();
    if input.is_empty() {
        return Err("Install folder is not configured.".to_string());
    }
    let input_path = Path::new(&input);
    if !input_path.is_absolute() {
        return Err(format!("Install folder must be an absolute path:\n{input}"));
    }
    if !input_path.exists() {
        return Err(format!("Install folder does not exist:\n{input}"));
    }
    if !input_path.is_dir() {
        return Err(format!("Install path is not a folder:\n{input}"));
    }

    phase("uninstall", "Validating installation folder...");
    let resolved =
        fs::canonicalize(input_path).map_err(|e| format!("Cannot access install folder: {e}"))?;
    let display_path = simplify_path(&resolved);

    validate_target(&display_path)?;
    if !has_markers(&resolved) {
        return Err(format!(
            "This folder does not look like a Fortnite installation:\n{}\n\nNothing was deleted. Expected FortniteGame, .egstore, or .fnupdater inside it.",
            display_path.display()
        ));
    }

    let (running, proc_name) = crate::auth::is_fortnite_running();
    if running {
        return Err(format!(
            "Fortnite is currently running ({proc_name}). Close the game before uninstalling."
        ));
    }

    phase("uninstall", "Scanning installation files...");
    let totals = scan_tree(&resolved);
    log(&format!("Install folder: {}", display_path.display()));
    log(&format!(
        "Files to remove: {} ({})",
        totals.files,
        fmt_bytes(totals.bytes)
    ));
    emit(json!({
        "type": "progress",
        "phase": "uninstall",
        "done": 0,
        "total": totals.bytes,
        "files_done": 0,
        "files_total": totals.files,
        "speed": 0.0,
        "percent": 0.0,
    }));
    phase(
        "uninstall",
        &if totals.files == 0 {
            "Removing empty install folder...".to_string()
        } else {
            format!(
                "Removing {} files ({})...",
                totals.files,
                fmt_bytes(totals.bytes)
            )
        },
    );

    let outcome = remove_tree(&resolved, &totals);

    let suffix = if outcome.failed.is_empty() {
        String::new()
    } else {
        format!(", failed: {}", outcome.failed.len())
    };
    if outcome.cancelled {
        log(&format!(
            "Removed {} files ({}){suffix} before cancellation",
            outcome.removed_files,
            fmt_bytes(outcome.removed_bytes),
        ));
    } else {
        log(&format!(
            "Removed {} files ({}){}{}",
            outcome.removed_files,
            fmt_bytes(outcome.removed_bytes),
            suffix,
            if outcome.folder_removed {
                "; install folder removed"
            } else {
                ""
            }
        ));
    }

    if outcome.cancelled {
        return Err("__CANCELLED__".to_string());
    }

    emit(json!({
        "type": "uninstall_done",
        "removed_files": outcome.removed_files,
        "removed_bytes": outcome.removed_bytes,
        "failed_files": outcome.failed.len(),
        "failed_sample": outcome.failed.into_iter().take(10).collect::<Vec<_>>(),
        "folder_removed": outcome.folder_removed,
        "install_path": display_path.to_string_lossy(),
        "seconds": (started.elapsed().as_secs_f64() * 10.0).round() / 10.0,
    }));
    Ok(())
}
