use std::collections::{HashMap, HashSet};
use std::ffi::{CStr, CString};
use std::fs;
use std::os::raw::{c_char, c_int};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::path::Path;
use std::sync::Arc;
use std::time::Instant;

use serde_json::json;

use crate::auth::{
    check_epic_status, check_lightswitch, launch_fortnite, list_accounts as auth_list_accounts,
    login_device as auth_login_device, resolve_launch_exe,
};
use crate::constants::{BASE_TAGS, SPACE_MARGIN};
use crate::download::{
    check_space_for, delete_extras, download_file_chunks, run_update, UpdateOptions,
};
use crate::manifest::{
    build_plan, clear_manifest_cache, component_catalog, fetch_latest_manifest_info, find_extras,
    load_cached_manifest_meta, load_state, parse_tags, save_tags, select_files, tag_catalog,
};
use crate::util::{
    disk_free_for, emit, fmt_bytes, log, norm_tags, phase, request_cancel, safe_join, set_callback,
    sha1_file, EventCallback,
};

fn read_cstr(ptr: *const c_char) -> String {
    if ptr.is_null() {
        return String::new();
    }
    unsafe { CStr::from_ptr(ptr).to_string_lossy().into_owned() }
}

fn json_cstr(val: &serde_json::Value) -> *mut c_char {
    let serialized = serde_json::to_string(val).unwrap_or_else(|_| r#"{"ok":false}"#.to_string());
    match CString::new(serialized) {
        Ok(cs) => cs.into_raw(),
        Err(_) => CString::new(r#"{"ok":false}"#)
            .map(CString::into_raw)
            .unwrap_or(std::ptr::null_mut()),
    }
}

fn finish_result(res: Result<(), String>) -> c_int {
    match res {
        Ok(()) => 0,
        Err(msg) if msg == "__CANCELLED__" => {
            emit(json!({"type": "cancelled", "message": "Cancelled"}));
            3
        }
        Err(msg) => {
            emit(json!({"type": "error", "message": msg}));
            1
        }
    }
}

fn run_guarded<F: FnOnce() -> Result<(), String>>(f: F) -> c_int {
    reset_cancel();
    let res = match catch_unwind(AssertUnwindSafe(f)) {
        Ok(res) => finish_result(res),
        Err(_) => {
            emit(json!({"type": "error", "message": "Internal Rust engine panic"}));
            1
        }
    };
    clear_manifest_cache();
    res
}

#[no_mangle]
pub extern "C" fn clear_cache() {
    clear_manifest_cache();
}

#[no_mangle]
pub extern "C" fn register_callback(cb: Option<EventCallback>) {
    set_callback(cb);
}

#[no_mangle]
pub extern "C" fn cancel() {
    request_cancel();
}

#[no_mangle]
pub extern "C" fn reset_cancel() {
    crate::util::reset_cancel();
}

fn space(dir: &Path, plan: &crate::manifest::Plan) -> u64 {
    let mut delta: u64 = 0;
    let mut max_file: u64 = 0;
    for fm in &plan.need {
        let cur = safe_join(dir, &fm.filename)
            .ok()
            .and_then(|p| fs::metadata(p).ok())
            .map(|m| m.len())
            .unwrap_or(0);
        delta = delta.saturating_add(fm.file_size.saturating_sub(cur));
        max_file = max_file.max(fm.file_size);
    }
    delta.saturating_add(max_file).min(plan.need_bytes)
}

#[no_mangle]
pub extern "C" fn check(install_dir: *const c_char) -> c_int {
    let dir_s = read_cstr(install_dir);
    run_guarded(|| {
        let dir = Path::new(&dir_s);
        phase("auth", "Connecting to Epic Games...");
        let info = fetch_latest_manifest_info()?;
        let tags = parse_tags();
        let catalog = tag_catalog(&info.manifest, &tags);
        let components = component_catalog(&info.manifest, &tags);
        let total_manifest_files = info.manifest.files.len();
        let total_manifest_bytes: u64 = info.manifest.files.iter().map(|f| f.file_size).sum();

        phase("plan", "Analyzing manifest and scanning local files...");
        let selected = select_files(&info.manifest, &tags);
        let plan = build_plan(
            &info.manifest,
            &info.manifest_id,
            &tags,
            &selected,
            dir,
            false,
        );
        let old_state = load_state(dir).unwrap_or_default();
        let req = space(dir, &plan);
        let free = disk_free_for(dir);
        let (launch_exe_path, shipping_ok, _, launch_rel) =
            resolve_launch_exe(dir, "auto", Some(&info.manifest));
        let can_launch = launch_exe_path.is_some() && shipping_ok && plan.need.is_empty();
        let up_to_date = plan.need.is_empty() && plan.candidates.is_empty();
        let needs_verify = !plan.need.is_empty() || !plan.candidates.is_empty();

        log(&format!("Latest Live build: {}", info.build_version));
        log(&format!(
            "Selected: {} files ({}) across {} tags",
            plan.selected_files,
            fmt_bytes(plan.selected_bytes),
            tags.len()
        ));
        log(&format!(
            "To download (missing/mismatch): {} files ({})",
            plan.need.len(),
            fmt_bytes(plan.need_bytes)
        ));
        if plan.egstore_trusted > 0 {
            log(&format!(
                "Trusted from Epic .egstore manifest (no disk re-hash): {} files",
                plan.egstore_trusted
            ));
        }
        log(&format!(
            "Existing (pending SHA1 verify): {} files ({})",
            plan.candidates.len(),
            fmt_bytes(plan.candidate_bytes)
        ));
        if plan.extras_files > 0 {
            log(&format!(
                "Unselected optional extras on disk: {} files ({})",
                plan.extras_files,
                fmt_bytes(plan.extras_bytes)
            ));
        }

        emit(json!({
            "type": "result",
            "ok": true,
            "account": info.account,
            "version": info.build_version,
            "installed_version": old_state.version,
            "manifest_sha": info.manifest_id,
            "install_path": dir_s,
            "total_manifest_files": total_manifest_files,
            "total_manifest_bytes": total_manifest_bytes,
            "tags_count": tags.len(),
            "tags": tags,
            "available_tags": catalog,
            "components": components,
            "selected_files": plan.selected_files,
            "selected_bytes": plan.selected_bytes,
            "need_files": plan.need.len(),
            "need_bytes": plan.need_bytes,
            "existing_files": plan.candidates.len(),
            "existing_bytes": plan.candidate_bytes,
            "carried_files": plan.carried_files,
            "missing_files": plan.missing_files,
            "mismatch_files": plan.mismatch_files,
            "extras_files": plan.extras_files,
            "extras_bytes": plan.extras_bytes,
            "free_bytes": free,
            "enough_space": free >= req + if needs_verify { SPACE_MARGIN } else { 0 },
            "up_to_date": up_to_date,
            "needs_update": !up_to_date,
            "can_launch": can_launch,
            "launch_exe": if launch_exe_path.is_some() { launch_rel } else { String::new() },
            "mode": "normal",
        }));
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn update(
    install_dir: *const c_char,
    workers: c_int,
    clean_extras: c_int,
    force_verify: c_int,
) -> c_int {
    let dir_s = read_cstr(install_dir);
    let w = (workers as usize).clamp(1, 32);
    run_guarded(|| {
        let dir = Path::new(&dir_s);
        phase("auth", "Connecting to Epic Games...");
        let info = fetch_latest_manifest_info()?;
        let tags = parse_tags();

        phase("plan", "Analyzing manifest and scanning local files...");
        let selected = select_files(&info.manifest, &tags);
        let mut plan = build_plan(
            &info.manifest,
            &info.manifest_id,
            &tags,
            &selected,
            dir,
            force_verify != 0,
        );
        log(&format!("Latest Live build: {}", info.build_version));
        log(&format!(
            "Selected files (active tags): {} ({})",
            plan.selected_files,
            fmt_bytes(plan.selected_bytes)
        ));
        log(&format!(
            "Required downloads: {} files ({})",
            plan.need.len(),
            fmt_bytes(plan.need_bytes)
        ));
        if plan.egstore_trusted > 0 {
            log(&format!(
                "Trusted from Epic .egstore manifest (no disk re-hash): {} files",
                plan.egstore_trusted
            ));
        }
        if !plan.candidates.is_empty() {
            log(&format!(
                "Untrusted files queued for SHA1 verification: {} ({})",
                plan.candidates.len(),
                fmt_bytes(plan.candidate_bytes)
            ));
        }
        log(&format!(
            "Fast-path carried/trusted files: {} files",
            plan.carried.len()
        ));

        if !plan.need.is_empty() || !plan.candidates.is_empty() {
            check_space_for(dir, space(dir, &plan))?;
        }

        run_update(
            &mut plan,
            &UpdateOptions {
                manifest: &info.manifest,
                bases: &info.base_urls,
                manifest_id: &info.manifest_id,
                version: &info.build_version,
                tags: &tags,
                install_dir: dir,
                workers: w,
                clean_extras: clean_extras != 0,
            },
        )
    })
}

#[no_mangle]
pub extern "C" fn list(install_dir: *const c_char) -> c_int {
    let dir_s = read_cstr(install_dir);
    run_guarded(|| {
        let dir = Path::new(&dir_s);
        phase("auth", "Connecting to Epic Games...");
        let info = fetch_latest_manifest_info()?;
        let tags = parse_tags();
        let catalog = tag_catalog(&info.manifest, &tags);
        let components = component_catalog(&info.manifest, &tags);

        phase("plan", "Loading manifest file list...");
        let sel_names: HashSet<String> = select_files(&info.manifest, &tags)
            .into_iter()
            .map(|f| f.filename.clone())
            .collect();

        let mut files: Vec<_> = info
            .manifest
            .files
            .iter()
            .map(|f| {
                let on_disk = safe_join(dir, &f.filename)
                    .ok()
                    .and_then(|p| fs::metadata(&p).ok())
                    .map(|m| m.is_file() && m.len() == f.file_size)
                    .unwrap_or(false);
                json!({
                    "name": f.filename,
                    "size": f.file_size,
                    "tags": norm_tags(&f.install_tags),
                    "sha1": f.hash_hex,
                    "selected": sel_names.contains(&f.filename),
                    "on_disk": on_disk,
                })
            })
            .collect();
        files.sort_by(|a, b| {
            let na = a["name"].as_str().unwrap_or("").to_lowercase();
            let nb = b["name"].as_str().unwrap_or("").to_lowercase();
            na.cmp(&nb)
        });

        emit(json!({
            "type": "manifest",
            "version": info.build_version,
            "manifest_sha": info.manifest_id,
            "install_path": dir_s,
            "tags": catalog,
            "components": components,
            "selected_tags": tags,
            "files": files,
        }));
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn download_file(
    install_dir: *const c_char,
    file_name: *const c_char,
    workers: c_int,
) -> c_int {
    let dir_s = read_cstr(install_dir);
    let fname_s = read_cstr(file_name);
    let w = (workers as usize).clamp(1, 32);
    run_guarded(|| {
        let dir = Path::new(&dir_s);
        phase("auth", "Connecting to Epic Games...");
        let info = fetch_latest_manifest_info()?;
        let rel = fname_s
            .replace('\\', "/")
            .trim_start_matches('/')
            .to_string();
        let fm = info
            .manifest
            .files
            .iter()
            .find(|f| f.filename == rel)
            .or_else(|| {
                let low = rel.to_lowercase();
                info.manifest
                    .files
                    .iter()
                    .find(|f| f.filename.to_lowercase() == low)
            })
            .ok_or_else(|| format!("File not found in the current Live manifest: {rel}"))?;

        let target = safe_join(dir, &fm.filename)?;
        let start_t = Instant::now();
        phase("plan", &format!("Preparing file: {}", fm.filename));
        log(&format!(
            "Target file: {} ({})",
            fm.filename,
            fmt_bytes(fm.file_size)
        ));

        if fs::metadata(&target)
            .map(|m| m.is_file() && m.len() == fm.file_size)
            .unwrap_or(false)
            && sha1_file(&target)
                .map(|h| h == fm.hash_hex)
                .unwrap_or(false)
        {
            log(
                "File is already present on disk and passed SHA1 verification. Nothing downloaded.",
            );
            emit(json!({
                "type": "done",
                "version": info.build_version,
                "file": fm.filename,
                "size": fm.file_size,
                "already_present": true,
                "files_downloaded": 0,
                "bytes_downloaded": 0,
                "files_removed": 0,
                "extras_removed": 0,
                "extras_bytes": 0,
                "seconds": (start_t.elapsed().as_secs_f64() * 10.0).round() / 10.0,
            }));
            return Ok(());
        }

        check_space_for(dir, fm.file_size)?;
        phase("download", &format!("Downloading file: {}", fm.filename));
        emit(json!({
            "type": "file_start",
            "file": fm.filename,
            "index": 1,
            "total": 1,
            "size": fm.file_size,
        }));
        let total = fm.file_size.max(1);
        let done = Arc::new(std::sync::atomic::AtomicU64::new(0));
        let done_cb = Arc::clone(&done);
        let cb = Arc::new(move |n: u64| {
            let cur = done_cb.fetch_add(n, std::sync::atomic::Ordering::Relaxed) + n;
            emit(json!({
                "type": "progress",
                "phase": "download",
                "done": cur,
                "total": total,
                "files_done": 0,
                "files_total": 1,
                "speed": 0.0,
                "percent": (cur as f64 / total as f64 * 100.0).min(100.0),
            }));
        });
        download_file_chunks(fm, &info.manifest, &info.base_urls, &target, w, cb)?;
        emit(json!({
            "type": "file_done",
            "file": fm.filename,
            "index": 1,
            "total": 1,
        }));
        log(&format!("Downloaded and verified: {}", fm.filename));
        emit(json!({
            "type": "done",
            "version": info.build_version,
            "file": fm.filename,
            "size": fm.file_size,
            "already_present": false,
            "files_downloaded": 1,
            "bytes_downloaded": fm.file_size,
            "files_removed": 0,
            "extras_removed": 0,
            "extras_bytes": 0,
            "seconds": (start_t.elapsed().as_secs_f64() * 10.0).round() / 10.0,
        }));
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn clean(install_dir: *const c_char, apply: c_int) -> c_int {
    let dir_s = read_cstr(install_dir);
    run_guarded(|| {
        let dir = Path::new(&dir_s);
        phase("auth", "Connecting to Epic Games...");
        let info = fetch_latest_manifest_info()?;
        let tags = parse_tags();

        phase("plan", "Scanning for unselected optional files...");
        let sel_names: HashSet<String> = select_files(&info.manifest, &tags)
            .into_iter()
            .map(|f| f.filename.clone())
            .collect();
        let extras = find_extras(&info.manifest, &sel_names, dir);
        let mut by_tag: HashMap<String, (usize, u64)> = HashMap::new();
        for e in &extras {
            let key = if e.tags.is_empty() {
                "untagged".to_string()
            } else {
                e.tags.join(", ")
            };
            let entry = by_tag.entry(key).or_insert((0, 0));
            entry.0 += 1;
            entry.1 += e.size;
        }
        let mut tag_list: Vec<_> = by_tag
            .into_iter()
            .map(|(tag, (files, bytes))| json!({"tag": tag, "files": files, "bytes": bytes}))
            .collect();
        tag_list.sort_by(|a, b| b["bytes"].as_u64().cmp(&a["bytes"].as_u64()));
        let total_bytes: u64 = extras.iter().map(|e| e.size).sum();
        let sample: Vec<String> = extras.iter().take(20).map(|e| e.name.clone()).collect();

        emit(json!({
            "type": "clean_preview",
            "extras_files": extras.len(),
            "extras_bytes": total_bytes,
            "sample": sample,
            "by_tag": tag_list,
        }));

        if apply == 0 {
            log(&format!(
                "Unselected optional extras: {} files ({}) (dry run, pass --apply to delete).",
                extras.len(),
                fmt_bytes(total_bytes)
            ));
            return Ok(());
        }

        let (removed, removed_bytes, failed) = delete_extras(dir, &extras);
        let suffix = if failed.is_empty() {
            String::new()
        } else {
            format!(", failed: {}", failed.len())
        };
        log(&format!(
            "Removed {removed} unselected optional files ({}){suffix}",
            fmt_bytes(removed_bytes)
        ));
        emit(json!({
            "type": "clean_done",
            "removed_files": removed,
            "removed_bytes": removed_bytes,
            "failed_files": failed.len(),
            "failed_sample": failed.into_iter().take(10).collect::<Vec<_>>(),
            "extras_files_before": extras.len(),
        }));
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn uninstall(install_dir: *const c_char) -> c_int {
    let dir_s = read_cstr(install_dir);
    run_guarded(|| crate::uninstall::uninstall(Path::new(&dir_s)))
}

#[no_mangle]
pub extern "C" fn library(enabled: c_int) -> c_int {
    run_guarded(|| crate::auth::fetch_library_items(enabled != 0))
}

#[no_mangle]
pub extern "C" fn tags() -> c_int {
    run_guarded(|| {
        phase("auth", "Connecting to Epic Games...");
        let info = fetch_latest_manifest_info()?;
        let tags = parse_tags();
        emit(json!({
            "type": "tags",
            "version": info.build_version,
            "tags": tag_catalog(&info.manifest, &tags),
            "components": component_catalog(&info.manifest, &tags),
            "selected": tags,
            "default": BASE_TAGS,
        }));
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn set_tags(csv_tags: *const c_char) -> c_int {
    let csv = read_cstr(csv_tags);
    run_guarded(|| {
        let list: Vec<String> = csv
            .split(',')
            .map(|s| s.trim().to_string())
            .filter(|s| !s.is_empty())
            .collect();
        let saved = save_tags(&list)?;
        log(&format!("Saved active install tags: {} tags", saved.len()));
        emit(json!({
            "type": "tags_saved",
            "tags": saved,
        }));
        Ok(())
    })
}

#[no_mangle]
pub extern "C" fn login_device() -> c_int {
    run_guarded(auth_login_device)
}

#[no_mangle]
pub extern "C" fn launch(
    install_dir: *const c_char,
    locale: *const c_char,
    preferred_exe: *const c_char,
    dry_run: c_int,
) -> c_int {
    let dir_s = read_cstr(install_dir);
    let loc_s = read_cstr(locale);
    let exe_s = read_cstr(preferred_exe);
    run_guarded(|| {
        let manifest_opt = fetch_latest_manifest_info()
            .map(|i| i.manifest)
            .ok()
            .or_else(load_cached_manifest_meta);
        launch_fortnite(
            Path::new(&dir_s),
            &loc_s,
            &exe_s,
            dry_run != 0,
            manifest_opt.as_ref(),
        )
    })
}

#[no_mangle]
pub extern "C" fn sync_keyart(
    install_dir: *const c_char,
    asset: *const c_char,
    container: *const c_char,
    force: c_int,
    manifest_only: c_int,
) -> *mut c_char {
    let dir_s = read_cstr(install_dir);
    let asset_s = read_cstr(asset);
    let cont_s = read_cstr(container);
    let val = catch_unwind(AssertUnwindSafe(|| {
        crate::keyart::sync_keyart(&dir_s, &asset_s, &cont_s, force != 0, manifest_only != 0)
    }))
    .unwrap_or_else(|_| json!({"ok": false, "updated": false, "error": "Panic in sync_keyart"}));
    clear_manifest_cache();
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn server_status(prefer_lightswitch: c_int) -> *mut c_char {
    let val = catch_unwind(AssertUnwindSafe(|| {
        if prefer_lightswitch != 0 {
            if let Ok(ls) = check_lightswitch() {
                return ls;
            }
        }
        match check_epic_status() {
            Ok(sp) => sp,
            Err(e) => json!({
                "ok": false,
                "status": "UNKNOWN",
                "can_play": false,
                "message": e,
            }),
        }
    }))
    .unwrap_or_else(
        |_| json!({"ok": false, "status": "UNKNOWN", "message": "Panic in server_status"}),
    );
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn list_accounts() -> *mut c_char {
    let val = catch_unwind(AssertUnwindSafe(auth_list_accounts))
        .unwrap_or_else(|_| json!({"ok": false, "accounts": []}));
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn switch_account(account_id: *const c_char) -> *mut c_char {
    let id = read_cstr(account_id);
    let val = catch_unwind(AssertUnwindSafe(|| {
        match crate::auth::switch_account(&id) {
            Ok(v) => v,
            Err(e) => json!({"ok": false, "error": e}),
        }
    }))
    .unwrap_or_else(|_| json!({"ok": false, "error": "Panic in switch_account"}));
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn remove_account(account_id: *const c_char) -> *mut c_char {
    let id = read_cstr(account_id);
    let val = catch_unwind(AssertUnwindSafe(|| {
        match crate::auth::remove_account(&id) {
            Ok(v) => v,
            Err(e) => json!({"ok": false, "error": e}),
        }
    }))
    .unwrap_or_else(|_| json!({"ok": false, "error": "Panic in remove_account"}));
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn fetch_account_avatar(
    account_id: *const c_char,
    install_dir: *const c_char,
) -> *mut c_char {
    let id = read_cstr(account_id);
    let dir = read_cstr(install_dir);
    let val = catch_unwind(AssertUnwindSafe(|| {
        crate::auth::fetch_account_avatar(&id, &dir)
    }))
    .unwrap_or_else(|_| json!({"ok": false, "error": "Panic in fetch_account_avatar"}));
    clear_manifest_cache();
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn linux_readiness() -> *mut c_char {
    let val = catch_unwind(AssertUnwindSafe(crate::linux::check_readiness))
        .unwrap_or_else(|_| json!({"ok": false, "supported": false, "checks": []}));
    json_cstr(&val)
}

#[no_mangle]
pub extern "C" fn install_linux_runner() -> *mut c_char {
    let val = catch_unwind(AssertUnwindSafe(crate::linux::install_runner_json))
        .unwrap_or_else(|_| json!({"ok": false, "error": "Panic in install_linux_runner"}));
    json_cstr(&val)
}

#[no_mangle]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = unsafe { CString::from_raw(ptr) };
    }
}
