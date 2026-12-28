use std::collections::HashMap;
use std::fs::{self, OpenOptions};
use std::io::{Cursor, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;
use std::thread;
use std::time::{Duration, Instant};

use flate2::read::ZlibDecoder;
use once_cell::sync::Lazy;
use rayon::prelude::*;
use reqwest::blocking::Client;
use serde_json::json;
use sha1::{Digest, Sha1};

use crate::constants::{IGNORED_DIRS, SPACE_MARGIN};
use crate::manifest::{
    load_job, load_state, ChunkInfo, ChunkPart, ExtraFile, FileManifest, FileStateEntry, JobFile,
    Manifest, Plan,
};
use crate::util::{
    atomic_write_json, emit, file_mtime_ns, fmt_bytes, http_client, is_cancelled, log,
    now_timestamp, phase, safe_join, sha1_file, state_dir,
};

const CHUNK_MAGIC: u32 = 0xB1FE_3AA2;

static CDN_CLIENT: Lazy<Client> = Lazy::new(|| http_client(30));
static CDN_RR: AtomicUsize = AtomicUsize::new(0);

fn parse_chunk_buffer(raw: &[u8]) -> Result<Vec<u8>, String> {
    if raw.len() < 41 {
        return Err("Chunk buffer too small".to_string());
    }
    let mut cur = Cursor::new(raw);
    let mut b4 = [0u8; 4];
    cur.read_exact(&mut b4).map_err(|e| e.to_string())?;
    let magic = u32::from_le_bytes(b4);
    if magic != CHUNK_MAGIC {
        return Err(format!("Chunk magic mismatch: 0x{magic:08X}"));
    }
    cur.read_exact(&mut b4).map_err(|e| e.to_string())?;
    let header_version = u32::from_le_bytes(b4);
    cur.read_exact(&mut b4).map_err(|e| e.to_string())?;
    let header_size = u32::from_le_bytes(b4) as u64;
    cur.read_exact(&mut b4).map_err(|e| e.to_string())?;
    let _compressed_size = u32::from_le_bytes(b4);
    cur.seek(SeekFrom::Current(24)).map_err(|e| e.to_string())?;
    let mut b1 = [0u8; 1];
    cur.read_exact(&mut b1).map_err(|e| e.to_string())?;
    let stored_as = b1[0];
    if header_version >= 2 {
        cur.seek(SeekFrom::Current(21)).map_err(|e| e.to_string())?;
    }
    if header_version >= 3 {
        cur.seek(SeekFrom::Current(4)).map_err(|e| e.to_string())?;
    }
    if header_version >= 4 {
        cur.seek(SeekFrom::Current(32)).map_err(|e| e.to_string())?;
    }
    if cur.position() != header_size {
        return Err("Did not read entire chunk header".to_string());
    }
    if (stored_as & 0x2) != 0 {
        return Err("Encrypted chunk is not supported without key".to_string());
    }
    let payload = &raw[header_size as usize..];
    if (stored_as & 0x1) != 0 {
        let mut dec = ZlibDecoder::new(payload);
        let mut out = Vec::with_capacity(1024 * 1024);
        dec.read_to_end(&mut out)
            .map_err(|e| format!("Chunk zlib decompress failed: {e}"))?;
        Ok(out)
    } else {
        Ok(payload.to_vec())
    }
}

pub fn fetch_chunk(chunk_meta: &ChunkInfo, bases: &[String]) -> Result<Vec<u8>, String> {
    if bases.is_empty() {
        return Err("No CDN base URLs configured".to_string());
    }
    let client = &*CDN_CLIENT;
    let chunk_path = chunk_meta.path();
    let start_idx = CDN_RR.fetch_add(1, Ordering::Relaxed);
    let mut last = String::new();
    for attempt in 0..8 {
        if is_cancelled() {
            return Err("__CANCELLED__".to_string());
        }
        let base = &bases[(start_idx + attempt) % bases.len()];
        let url = format!("{base}/{chunk_path}");
        match client.get(&url).send() {
            Ok(resp) if resp.status().is_success() => {
                if let Ok(bytes) = resp.bytes() {
                    match parse_chunk_buffer(&bytes) {
                        Ok(data) => {
                            let mut hasher = Sha1::new();
                            hasher.update(&data);
                            let digest = hasher.finalize();
                            if digest.as_slice() == chunk_meta.sha_hash.as_slice() {
                                return Ok(data);
                            }
                            last = "chunk SHA1 mismatch".to_string();
                        }
                        Err(e) => last = e,
                    }
                } else {
                    last = "Failed reading chunk body".to_string();
                }
            }
            Ok(resp) => last = format!("HTTP {}", resp.status().as_u16()),
            Err(e) => last = e.to_string(),
        }
        if attempt < 7 {
            let delay_ms = (300u64 << attempt.min(3)).min(2500);
            thread::sleep(Duration::from_millis(delay_ms));
        }
    }
    Err(format!(
        "Failed to download chunk {} after 8 attempts: {last}",
        chunk_meta.guid_str()
    ))
}

fn assemble_file(
    fm: &FileManifest,
    manifest: &Manifest,
    bases: &[String],
    target: &Path,
    pool: &rayon::ThreadPool,
    on_bytes: Arc<dyn Fn(u64) + Send + Sync>,
) -> Result<PathBuf, String> {
    if let Some(parent) = target.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("mkdir failed: {e}"))?;
    }
    let tmp_name = format!(
        "{}.fnpart",
        target
            .file_name()
            .and_then(|n| n.to_str())
            .unwrap_or("file")
    );
    let tmp = target.with_file_name(tmp_name);

    let res: Result<(), String> = (|| {
        if fm.chunk_parts.is_empty() {
            fs::write(&tmp, []).map_err(|e| e.to_string())?;
            return Ok(());
        }
        let mut parts_by_guid: HashMap<u128, Vec<ChunkPart>> = HashMap::new();
        for cp in &fm.chunk_parts {
            parts_by_guid
                .entry(cp.guid_num)
                .or_default()
                .push(cp.clone());
        }
        let mut jobs: Vec<(&ChunkInfo, Vec<ChunkPart>)> = Vec::with_capacity(parts_by_guid.len());
        for (g, parts) in parts_by_guid {
            let meta = manifest
                .get_chunk(g)
                .ok_or_else(|| format!("Chunk metadata missing for {}", fm.filename))?;
            jobs.push((meta, parts));
        }

        let fh = OpenOptions::new()
            .create(true)
            .write(true)
            .truncate(true)
            .open(&tmp)
            .map_err(|e| format!("Open temp file failed: {e}"))?;
        fh.set_len(fm.file_size)
            .map_err(|e| format!("Preallocate temp file failed: {e}"))?;
        drop(fh);

        let writer = std::sync::Mutex::new(
            OpenOptions::new()
                .write(true)
                .open(&tmp)
                .map_err(|e| format!("Reopen temp file failed: {e}"))?,
        );

        pool.install(|| {
            jobs.par_iter()
                .try_for_each(|(meta, parts)| -> Result<(), String> {
                    if is_cancelled() {
                        return Err("__CANCELLED__".to_string());
                    }
                    let data = fetch_chunk(meta, bases)?;
                    let mut written = 0u64;
                    {
                        let mut guard = writer
                            .lock()
                            .map_err(|_| "Writer lock poisoned".to_string())?;
                        for cp in parts {
                            let start = cp.offset as usize;
                            let end = start + cp.size as usize;
                            if end > data.len() {
                                return Err(format!(
                                    "Chunk slice out of bounds in {}",
                                    fm.filename
                                ));
                            }
                            guard
                                .seek(SeekFrom::Start(cp.file_offset))
                                .map_err(|e| e.to_string())?;
                            guard
                                .write_all(&data[start..end])
                                .map_err(|e| e.to_string())?;
                            written += cp.size as u64;
                        }
                    }
                    on_bytes(written);
                    Ok(())
                })
        })
    })();

    if let Err(e) = res {
        let _ = fs::remove_file(&tmp);
        return Err(e);
    }
    Ok(tmp)
}

fn finish_file(tmp: &Path, target: &Path, fm: &FileManifest) -> Result<(), String> {
    let sz = fs::metadata(tmp).map(|m| m.len()).unwrap_or(0);
    if sz != fm.file_size {
        let _ = fs::remove_file(tmp);
        return Err(format!("Assembled file size mismatch: {}", fm.filename));
    }
    match sha1_file(tmp) {
        Ok(h) if h == fm.hash_hex => {}
        Ok(_) => {
            let _ = fs::remove_file(tmp);
            return Err(format!("Assembled file SHA1 mismatch: {}", fm.filename));
        }
        Err(e) => {
            let _ = fs::remove_file(tmp);
            return Err(e.to_string());
        }
    }
    if target.exists() {
        let _ = fs::remove_file(target);
    }
    fs::rename(tmp, target).map_err(|e| format!("Replace failed ({}): {e}", fm.filename))
}

pub fn download_file_chunks(
    fm: &FileManifest,
    manifest: &Manifest,
    bases: &[String],
    target: &Path,
    workers: usize,
    on_bytes: Arc<dyn Fn(u64) + Send + Sync>,
) -> Result<(), String> {
    let pool = rayon::ThreadPoolBuilder::new()
        .num_threads(workers.clamp(1, 32))
        .build()
        .map_err(|e| format!("ThreadPool error: {e}"))?;
    let tmp = assemble_file(fm, manifest, bases, target, &pool, on_bytes)?;
    finish_file(&tmp, target, fm)
}

pub fn delete_extras(
    install_dir: &Path,
    extras: &[ExtraFile],
) -> (usize, u64, Vec<serde_json::Value>) {
    let mut removed = 0usize;
    let mut removed_bytes = 0u64;
    let mut failed = Vec::new();
    for e in extras {
        match safe_join(install_dir, &e.name) {
            Ok(p) if p.is_file() => {
                let sz = fs::metadata(&p).map(|m| m.len()).unwrap_or(0);
                match fs::remove_file(&p) {
                    Ok(_) => {
                        removed += 1;
                        removed_bytes += sz;
                    }
                    Err(ex) => failed.push(json!({"name": e.name, "error": ex.to_string()})),
                }
            }
            Ok(_) => {}
            Err(ex) => failed.push(json!({"name": e.name, "error": ex})),
        }
    }
    prune_empty_dirs(install_dir, true);
    (removed, removed_bytes, failed)
}

fn prune_empty_dirs(dir: &Path, is_root: bool) {
    let entries = match fs::read_dir(dir) {
        Ok(rd) => rd,
        Err(_) => return,
    };
    for entry in entries.flatten() {
        let p = entry.path();
        if p.is_dir() {
            if is_root {
                let name = entry.file_name().to_string_lossy().to_string();
                if IGNORED_DIRS.iter().any(|d| name.eq_ignore_ascii_case(d)) {
                    continue;
                }
            }
            prune_empty_dirs(&p, false);
        }
    }
    if !is_root {
        if let Ok(mut rd) = fs::read_dir(dir) {
            if rd.next().is_none() {
                let _ = fs::remove_dir(dir);
            }
        }
    }
}

pub struct UpdateOptions<'a> {
    pub manifest: &'a Manifest,
    pub bases: &'a [String],
    pub manifest_id: &'a str,
    pub version: &'a str,
    pub tags: &'a [String],
    pub install_dir: &'a Path,
    pub workers: usize,
    pub clean_extras: bool,
}

pub fn run_update(plan: &mut Plan, opts: &UpdateOptions<'_>) -> Result<(), String> {
    let manifest = opts.manifest;
    let bases = opts.bases;
    let manifest_id = opts.manifest_id;
    let version = opts.version;
    let tags = opts.tags;
    let install_dir = opts.install_dir;
    let workers = opts.workers;
    let clean_extras = opts.clean_extras;
    fs::create_dir_all(state_dir(install_dir)).map_err(|e| e.to_string())?;
    fs::create_dir_all(install_dir).map_err(|e| e.to_string())?;

    let job_path = state_dir(install_dir).join("job.json");
    let mut job = JobFile {
        manifest_sha: manifest_id.to_string(),
        version: version.to_string(),
        done: HashMap::new(),
    };
    if let Some(prev) = load_job(install_dir, manifest_id) {
        for (name, meta) in prev.done {
            if plan.carried.contains_key(&name) && plan.selected.contains_key(&name) {
                job.done.insert(name, meta);
            }
        }
        if !job.done.is_empty() {
            log(&format!(
                "Resuming previous job: {} files already verified/completed.",
                job.done.len()
            ));
        }
    }
    let _ = atomic_write_json(&job_path, &job);

    let start_t = Instant::now();
    let mut verify_matched = 0usize;
    let mut verify_bad = 0usize;
    let mut last_flush = Instant::now();
    let mut dirty = 0usize;

    let flush_job =
        |job_ref: &JobFile, dirty_ref: &mut usize, last_ref: &mut Instant, force: bool| {
            if (force || *dirty_ref >= 25 || last_ref.elapsed() >= Duration::from_secs(2))
                && (*dirty_ref > 0 || force)
            {
                let _ = atomic_write_json(&job_path, job_ref);
                *last_ref = Instant::now();
                *dirty_ref = 0;
            }
        };

    let download_list = |items: &[FileManifest],
                         job_ref: &mut JobFile,
                         dirty_ref: &mut usize,
                         last_ref: &mut Instant|
     -> Result<(usize, u64), String> {
        let total_f = items.len();
        if total_f == 0 {
            return Ok((0, 0));
        }
        let total_w: u64 = items.iter().map(|f| f.file_size).sum();
        let done_w = Arc::new(AtomicU64::new(0));
        let mut f_done = 0usize;
        let pool = rayon::ThreadPoolBuilder::new()
            .num_threads(workers.clamp(1, 32))
            .build()
            .map_err(|e| format!("ThreadPool error: {e}"))?;
        type HashJob = (
            usize,
            FileManifest,
            PathBuf,
            thread::JoinHandle<Result<(), String>>,
        );
        let mut hashing: Option<HashJob> = None;
        let last_emit = Arc::new(std::sync::Mutex::new((
            Instant::now() - Duration::from_secs(1),
            0u64,
            0.0f64,
        )));

        emit(json!({
            "type": "plan",
            "files": total_f,
            "bytes": total_w,
            "total_files": plan.selected_files,
            "total_bytes": plan.selected_bytes,
        }));

        let emit_progress = |done: u64, fd: usize, force: bool| {
            let mut g = match last_emit.lock() {
                Ok(x) => x,
                Err(_) => return,
            };
            let elapsed = g.0.elapsed().as_secs_f64();
            if !force && elapsed < 0.35 {
                return;
            }
            if elapsed > 0.0 {
                let inst = (done.saturating_sub(g.1)) as f64 / elapsed.max(1e-6);
                g.2 = if g.2 == 0.0 {
                    inst
                } else {
                    g.2 * 0.6 + inst * 0.4
                };
            }
            g.0 = Instant::now();
            g.1 = done;
            let pct = if total_w > 0 {
                done as f64 / total_w as f64 * 100.0
            } else {
                100.0
            };
            emit(json!({
                "type": "progress",
                "phase": "download",
                "done": done,
                "total": total_w,
                "files_done": fd,
                "files_total": total_f,
                "speed": g.2.max(0.0),
                "percent": pct,
            }));
        };

        for (i, fm) in items.iter().enumerate() {
            if is_cancelled() {
                if let Some((_, _, _, handle)) = hashing.take() {
                    let _ = handle.join();
                }
                flush_job(job_ref, dirty_ref, last_ref, true);
                return Err("__CANCELLED__".to_string());
            }
            let target = safe_join(install_dir, &fm.filename)?;
            emit(json!({
                "type": "file_start",
                "file": fm.filename,
                "index": i + 1,
                "total": total_f,
                "size": fm.file_size,
            }));

            let dw_cb = Arc::clone(&done_w);
            let le_cb = Arc::clone(&last_emit);
            let fd_snapshot = f_done;
            let cb = Arc::new(move |n: u64| {
                let cur = dw_cb.fetch_add(n, Ordering::Relaxed) + n;
                if let Ok(mut g) = le_cb.lock() {
                    let elapsed = g.0.elapsed().as_secs_f64();
                    if elapsed >= 0.35 {
                        let inst = (cur.saturating_sub(g.1)) as f64 / elapsed.max(1e-6);
                        g.2 = if g.2 == 0.0 {
                            inst
                        } else {
                            g.2 * 0.6 + inst * 0.4
                        };
                        g.0 = Instant::now();
                        g.1 = cur;
                        let pct = if total_w > 0 {
                            cur as f64 / total_w as f64 * 100.0
                        } else {
                            100.0
                        };
                        emit(json!({
                            "type": "progress",
                            "phase": "download",
                            "done": cur,
                            "total": total_w,
                            "files_done": fd_snapshot,
                            "files_total": total_f,
                            "speed": g.2.max(0.0),
                            "percent": pct,
                        }));
                    }
                }
            });

            let tmp = match assemble_file(fm, manifest, bases, &target, &pool, cb) {
                Ok(tmp) => tmp,
                Err(e) => {
                    if let Some((_, _, _, handle)) = hashing.take() {
                        let _ = handle.join();
                    }
                    flush_job(job_ref, dirty_ref, last_ref, true);
                    return Err(e);
                }
            };

            if let Some((pi, prev, prev_target, handle)) = hashing.take() {
                let hashed = match handle.join() {
                    Ok(r) => r,
                    Err(_) => Err("SHA1 worker failed".to_string()),
                };
                if let Err(e) = hashed {
                    let _ = fs::remove_file(&tmp);
                    flush_job(job_ref, dirty_ref, last_ref, true);
                    return Err(e);
                }
                let mt = fs::metadata(&prev_target)
                    .map(|m| file_mtime_ns(&m))
                    .unwrap_or(0);
                f_done += 1;
                job_ref.done.insert(
                    prev.filename.clone(),
                    FileStateEntry {
                        sha1: prev.hash_hex.clone(),
                        size: prev.file_size,
                        mtime_ns: Some(mt),
                    },
                );
                *dirty_ref += 1;
                flush_job(job_ref, dirty_ref, last_ref, false);
                emit_progress(done_w.load(Ordering::Relaxed), f_done, true);
                emit(json!({
                    "type": "file_done",
                    "file": prev.filename,
                    "index": pi + 1,
                    "total": total_f,
                }));
            }

            let hash_tmp = tmp.clone();
            let hash_target = target.clone();
            let hash_fm = fm.clone();
            hashing = Some((
                i,
                fm.clone(),
                target,
                thread::spawn(move || finish_file(&hash_tmp, &hash_target, &hash_fm)),
            ));
        }

        if let Some((pi, prev, prev_target, handle)) = hashing.take() {
            let hashed = match handle.join() {
                Ok(r) => r,
                Err(_) => Err("SHA1 worker failed".to_string()),
            };
            if let Err(e) = hashed {
                flush_job(job_ref, dirty_ref, last_ref, true);
                return Err(e);
            }
            let mt = fs::metadata(&prev_target)
                .map(|m| file_mtime_ns(&m))
                .unwrap_or(0);
            f_done += 1;
            job_ref.done.insert(
                prev.filename.clone(),
                FileStateEntry {
                    sha1: prev.hash_hex.clone(),
                    size: prev.file_size,
                    mtime_ns: Some(mt),
                },
            );
            *dirty_ref += 1;
            flush_job(job_ref, dirty_ref, last_ref, false);
            emit_progress(done_w.load(Ordering::Relaxed), f_done, true);
            emit(json!({
                "type": "file_done",
                "file": prev.filename,
                "index": pi + 1,
                "total": total_f,
            }));
        }
        flush_job(job_ref, dirty_ref, last_ref, true);
        Ok((total_f, total_w))
    };

    let mut total_files = 0usize;
    let mut total_work = 0u64;
    if !plan.need.is_empty() {
        phase(
            "download",
            &format!(
                "Downloading {} required files ({})...",
                plan.need.len(),
                fmt_bytes(plan.need_bytes)
            ),
        );
        let (df, dw) = download_list(&plan.need, &mut job, &mut dirty, &mut last_flush)?;
        total_files += df;
        total_work += dw;
    }

    let mut bad: Vec<FileManifest> = Vec::new();
    if !plan.candidates.is_empty() {
        let v_total = plan.candidate_bytes;
        let v_count = plan.candidates.len();
        let mut v_done = 0u64;
        let mut v_files_done = 0usize;
        let mut v_last = Instant::now() - Duration::from_secs(1);
        let mut v_last_bytes = 0u64;
        let mut v_speed = 0.0f64;

        phase(
            "verify",
            &format!(
                "Verifying {v_count} untrusted files ({})...",
                fmt_bytes(v_total)
            ),
        );
        for fm in &plan.candidates {
            if is_cancelled() {
                flush_job(&job, &mut dirty, &mut last_flush, true);
                return Err("__CANCELLED__".to_string());
            }
            let target = safe_join(install_dir, &fm.filename)?;
            let (ok, mt) = match fs::metadata(&target) {
                Ok(meta) if meta.is_file() && meta.len() == fm.file_size => {
                    let m = file_mtime_ns(&meta);
                    let hash_ok = sha1_file(&target)
                        .map(|h| h == fm.hash_hex)
                        .unwrap_or(false);
                    (hash_ok, m)
                }
                _ => (false, 0),
            };
            if ok {
                verify_matched += 1;
                let entry = FileStateEntry {
                    sha1: fm.hash_hex.clone(),
                    size: fm.file_size,
                    mtime_ns: Some(mt),
                };
                plan.carried.insert(fm.filename.clone(), entry.clone());
                job.done.insert(fm.filename.clone(), entry);
                dirty += 1;
                flush_job(&job, &mut dirty, &mut last_flush, false);
            } else {
                verify_bad += 1;
                bad.push(fm.clone());
            }
            v_done += fm.file_size;
            v_files_done += 1;
            let elapsed = v_last.elapsed().as_secs_f64();
            if elapsed >= 0.35 || v_files_done == v_count {
                let inst = (v_done.saturating_sub(v_last_bytes)) as f64 / elapsed.max(1e-6);
                v_speed = if v_speed == 0.0 {
                    inst
                } else {
                    v_speed * 0.6 + inst * 0.4
                };
                v_last = Instant::now();
                v_last_bytes = v_done;
                let pct = if v_total > 0 {
                    v_done as f64 / v_total as f64 * 100.0
                } else {
                    100.0
                };
                emit(json!({
                    "type": "progress",
                    "phase": "verify",
                    "done": v_done,
                    "total": v_total,
                    "files_done": v_files_done,
                    "files_total": v_count,
                    "matched": verify_matched,
                    "bad": verify_bad,
                    "speed": v_speed.max(0.0),
                    "percent": pct,
                }));
            }
        }
        flush_job(&job, &mut dirty, &mut last_flush, true);
        log(&format!(
            "Existing files matched SHA1 and adopted without download: {verify_matched}"
        ));
        if !bad.is_empty() {
            log(&format!(
                "Corrupted/modified files queued for re-download: {}",
                bad.len()
            ));
            bad.sort_by(|a, b| {
                a.file_size
                    .cmp(&b.file_size)
                    .then_with(|| a.filename.cmp(&b.filename))
            });
            let (df2, dw2) = download_list(&bad, &mut job, &mut dirty, &mut last_flush)?;
            total_files += df2;
            total_work += dw2;
        }
    }

    emit(json!({
        "type": "verify",
        "matched": verify_matched + plan.carried.len(),
        "bad": verify_bad,
        "missing": plan.missing_files,
        "mismatch": plan.mismatch_files,
        "remaining": 0,
    }));

    if total_files == 0 {
        emit(json!({
            "type": "progress",
            "phase": "download",
            "done": 0,
            "total": 0,
            "files_done": 0,
            "files_total": 0,
            "speed": 0.0,
            "percent": 100.0,
        }));
    }

    let mut missing = Vec::new();
    let mut new_files: HashMap<String, FileStateEntry> =
        HashMap::with_capacity(plan.selected.len());
    for (name, fm) in &plan.selected {
        let target = safe_join(install_dir, name)?;
        match fs::metadata(&target) {
            Ok(meta) if meta.is_file() && meta.len() == fm.file_size => {
                new_files.insert(
                    name.clone(),
                    FileStateEntry {
                        sha1: fm.hash_hex.clone(),
                        size: fm.file_size,
                        mtime_ns: Some(file_mtime_ns(&meta)),
                    },
                );
            }
            _ => missing.push(name.clone()),
        }
    }
    if !missing.is_empty() {
        return Err(format!(
            "Update stopped: {} selected file(s) missing or size mismatched (e.g., {}).",
            missing.len(),
            missing[0]
        ));
    }

    let old_state = load_state(install_dir).unwrap_or_default();
    let mut removed = 0usize;
    for old_name in old_state.files.keys() {
        if !new_files.contains_key(old_name) {
            if let Ok(p) = safe_join(install_dir, old_name) {
                if p.is_file() && fs::remove_file(&p).is_ok() {
                    removed += 1;
                }
            }
        }
    }

    let state = json!({
        "app": "Fortnite",
        "platform": "Windows",
        "version": version,
        "manifest_sha": manifest_id,
        "tags": tags,
        "files": new_files,
        "installed_at": now_timestamp(),
    });
    let _ = atomic_write_json(&state_dir(install_dir).join("state.json"), &state);

    let mut extras_removed = 0usize;
    let mut extras_bytes = 0u64;
    if clean_extras {
        let (er, eb, failed) = delete_extras(install_dir, &plan.extras);
        extras_removed = er;
        extras_bytes = eb;
        let suffix = if failed.is_empty() {
            String::new()
        } else {
            format!(", failed: {}", failed.len())
        };
        log(&format!(
            "Cleaned unselected optional files: removed {extras_removed} ({}){suffix}",
            fmt_bytes(extras_bytes)
        ));
    }

    let _ = fs::remove_file(&job_path);
    let secs = (start_t.elapsed().as_secs_f64() * 10.0).round() / 10.0;
    emit(json!({
        "type": "done",
        "version": version,
        "files_downloaded": total_files,
        "bytes_downloaded": total_work,
        "files_removed": removed,
        "verify_matched": verify_matched,
        "verify_bad": verify_bad,
        "extras_removed": extras_removed,
        "extras_bytes": extras_bytes,
        "seconds": secs,
    }));
    Ok(())
}

pub fn check_space_for(install_dir: &Path, need_bytes: u64) -> Result<(), String> {
    let free = crate::util::disk_free_for(install_dir);
    log(&format!("Available disk space: {}", fmt_bytes(free)));
    if free < need_bytes + SPACE_MARGIN {
        return Err(format!(
            "Insufficient disk space: required {}, available {}.",
            fmt_bytes(need_bytes + SPACE_MARGIN),
            fmt_bytes(free)
        ));
    }
    Ok(())
}
