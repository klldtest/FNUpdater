#[cfg(target_os = "linux")]
use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;
use std::time::Duration;

use once_cell::sync::Lazy;
use reqwest::blocking::Client;
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

use crate::constants::{
    DEVICE_AUTH_PREFIX, DEVICE_AUTH_SUFFIX, DEVICE_AUTH_URL, DEVICE_OAUTH_BASIC, EOS_AUTH_URL,
    EOS_LOCKER_BASE_URL, EPIC_STATUS_URL, EXCHANGE_URL, FORTNITE_DEPLOYMENT_ID,
    FORTNITE_PC_OAUTH_BASIC, GAME_PROCESSES, GAME_SHIPPING_REL, LAUNCHER_OAUTH_BASIC,
    LAUNCH_CANDIDATES, LIBRARY_ITEMS_URL, LIGHTSWITCH_URL, OAUTH_URL, WINDOWS_ASSETS_URL,
};
use crate::manifest::Manifest;
use crate::util::{
    accounts_file, auth_file, emit, http_client, is_cancelled, log, now_epoch, now_timestamp,
    phase, read_auth_json, read_dpapi_json, safe_join, sanitize_id, write_dpapi_json,
};

#[cfg(windows)]
use std::os::windows::process::CommandExt;

#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;
#[cfg(windows)]
const DETACHED_PROCESS: u32 = 0x0000_0008;
#[cfg(windows)]
const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;

static AUTH_CLIENT: Lazy<Client> = Lazy::new(|| http_client(30));

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct DeviceAuth {
    pub account_id: String,
    pub device_id: String,
    pub secret: String,
}

fn http_get_bearer(
    url: &str,
    bearer: &str,
    attempts: usize,
) -> Result<reqwest::blocking::Response, String> {
    let mut last = String::new();
    for i in 0..attempts {
        match AUTH_CLIENT
            .get(url)
            .header("Authorization", format!("Bearer {bearer}"))
            .send()
        {
            Ok(resp) => {
                if resp.status().is_server_error() && i + 1 < attempts {
                    last = format!("HTTP {}", resp.status().as_u16());
                } else {
                    return Ok(resp);
                }
            }
            Err(e) => last = e.to_string(),
        }
        if i + 1 < attempts {
            thread::sleep(Duration::from_millis((500u64 << i.min(3)).min(3000)));
        }
    }
    Err(last)
}

fn http_post_form(
    url: &str,
    auth_header: &str,
    form: &[(&str, &str)],
    attempts: usize,
) -> Result<reqwest::blocking::Response, String> {
    let mut last = String::new();
    for i in 0..attempts {
        match AUTH_CLIENT
            .post(url)
            .header("Authorization", auth_header)
            .form(form)
            .send()
        {
            Ok(resp) => {
                if resp.status().is_server_error() && i + 1 < attempts {
                    last = format!("HTTP {}", resp.status().as_u16());
                } else {
                    return Ok(resp);
                }
            }
            Err(e) => last = e.to_string(),
        }
        if i + 1 < attempts {
            thread::sleep(Duration::from_millis((500u64 << i.min(3)).min(3000)));
        }
    }
    Err(last)
}

fn save_auth_with_device(token_json: &Value, device_auth: Option<&DeviceAuth>) {
    let mut data = match token_json.as_object() {
        Some(m) => m.clone(),
        None => return,
    };
    data.insert("saved_at".to_string(), Value::String(now_timestamp()));
    if let Some(da) = device_auth {
        data.insert(
            "device_auth".to_string(),
            json!({
                "account_id": da.account_id,
                "device_id": da.device_id,
                "secret": da.secret,
            }),
        );
    }
    let val = Value::Object(data);
    upsert_account_store(&val);
}

#[derive(Debug, Clone, Serialize, Deserialize, Default)]
struct AccountStore {
    #[serde(default)]
    active_id: String,
    #[serde(default)]
    accounts: std::collections::BTreeMap<String, Value>,
}

fn load_account_store() -> AccountStore {
    let mut store: AccountStore = read_dpapi_json(&accounts_file()).unwrap_or_default();
    if store.accounts.is_empty() {
        if let Some(cur) = read_auth_json::<Value>() {
            if let Some(aid) = cur
                .get("account_id")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
            {
                store.active_id = aid.to_string();
                store.accounts.insert(aid.to_string(), cur);
                if write_dpapi_json(&accounts_file(), &store).is_ok() {
                    let _ = std::fs::remove_file(auth_file());
                }
            }
        }
    } else if auth_file().exists() {
        let _ = std::fs::remove_file(auth_file());
    }
    store
}

fn upsert_account_store(val: &Value) {
    let aid = match val.get("account_id").and_then(|v| v.as_str()) {
        Some(s) if !s.trim().is_empty() => s.trim().to_string(),
        _ => return,
    };
    let mut store = load_account_store();
    store.active_id = aid.clone();
    store.accounts.insert(aid, val.clone());
    let _ = write_dpapi_json(&accounts_file(), &store);
}

pub fn list_accounts() -> Value {
    let store = load_account_store();
    let mut items = Vec::new();
    for (aid, val) in &store.accounts {
        let disp = val
            .get("displayName")
            .and_then(|v| v.as_str())
            .filter(|s| !s.trim().is_empty())
            .unwrap_or(aid)
            .to_string();
        let has_da = val
            .get("device_auth")
            .map(|v| v.is_object())
            .unwrap_or(false);
        items.push(json!({
            "account_id": aid,
            "display_name": disp,
            "has_device_auth": has_da,
            "active": aid == &store.active_id,
        }));
    }
    items.sort_by(|a, b| {
        let aa = a["active"].as_bool().unwrap_or(false);
        let bb = b["active"].as_bool().unwrap_or(false);
        bb.cmp(&aa).then_with(|| {
            let da = a["display_name"].as_str().unwrap_or("").to_lowercase();
            let db = b["display_name"].as_str().unwrap_or("").to_lowercase();
            da.cmp(&db)
        })
    });
    json!({
        "ok": true,
        "active_id": store.active_id,
        "accounts": items,
    })
}

pub fn switch_account(account_id: &str) -> Result<Value, String> {
    let target = account_id.trim();
    let mut store = load_account_store();
    let val = store
        .accounts
        .get(target)
        .cloned()
        .ok_or_else(|| "Account not found in saved list.".to_string())?;
    store.active_id = target.to_string();
    write_dpapi_json(&accounts_file(), &store)?;
    let disp = val
        .get("displayName")
        .and_then(|v| v.as_str())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or(target)
        .to_string();
    Ok(json!({
        "ok": true,
        "account_id": target,
        "display_name": disp,
    }))
}

pub fn remove_account(account_id: &str) -> Result<Value, String> {
    let target = account_id.trim();
    let mut store = load_account_store();
    store.accounts.remove(target);
    if store.active_id == target {
        if let Some((next_id, _)) = store
            .accounts
            .iter()
            .next()
            .map(|(k, v)| (k.clone(), v.clone()))
        {
            store.active_id = next_id;
        } else {
            store.active_id.clear();
        }
    }
    let _ = std::fs::remove_file(auth_file());
    let _ = std::fs::remove_file(
        std::env::temp_dir()
            .join("fnupdater_avatars")
            .join(format!("{target}.png")),
    );
    let _ = std::fs::remove_file(
        std::env::temp_dir()
            .join("fnupdater_avatars")
            .join(format!("{target}.id")),
    );
    write_dpapi_json(&accounts_file(), &store)?;
    Ok(list_accounts())
}

fn account_token(account_id: &str) -> Result<String, String> {
    let store = load_account_store();
    let entry = store
        .accounts
        .get(account_id)
        .ok_or_else(|| "Account not found".to_string())?;
    let tok = entry
        .get("access_token")
        .and_then(|v| v.as_str())
        .unwrap_or("");
    let exp = entry
        .get("expires_epoch")
        .and_then(|v| v.as_f64())
        .unwrap_or(0.0);
    if !tok.is_empty() && now_epoch() < exp - 120.0 {
        return Ok(tok.to_string());
    }
    if let Some(da) = read_device_auth(entry) {
        let disp = entry
            .get("displayName")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        if let Some(fresh) = token_from_device_auth(&da, disp) {
            if let Some(ft) = fresh.get("access_token").and_then(|v| v.as_str()) {
                if !ft.is_empty() {
                    let mut obj = fresh.as_object().cloned().unwrap_or_default();
                    obj.insert("saved_at".to_string(), Value::String(now_timestamp()));
                    obj.insert(
                        "device_auth".to_string(),
                        json!({"account_id": da.account_id, "device_id": da.device_id, "secret": da.secret}),
                    );
                    let mut s2 = load_account_store();
                    let val = Value::Object(obj);
                    s2.accounts.insert(account_id.to_string(), val);
                    let _ = write_dpapi_json(&accounts_file(), &s2);
                    return Ok(ft.to_string());
                }
            }
        }
    }
    if !tok.is_empty() {
        return Ok(tok.to_string());
    }
    Err("No valid token for account".to_string())
}

fn eos_locker_token(account_id: &str) -> Result<String, String> {
    let launcher_tok = account_token(account_id)?;
    let r_ex = http_get_bearer(EXCHANGE_URL, &launcher_tok, 2)?;
    if !r_ex.status().is_success() {
        return Err(format!("Exchange HTTP {}", r_ex.status().as_u16()));
    }
    let ex_code = r_ex
        .json::<Value>()
        .ok()
        .and_then(|j| {
            j.get("code")
                .and_then(|v| v.as_str())
                .map(|s| s.trim().to_string())
        })
        .filter(|s| !s.is_empty())
        .ok_or_else(|| "Empty exchange_code".to_string())?;

    let basic_pc = format!("Basic {FORTNITE_PC_OAUTH_BASIC}");
    let r_pc = http_post_form(
        OAUTH_URL,
        &basic_pc,
        &[
            ("grant_type", "exchange_code"),
            ("exchange_code", &ex_code),
            ("token_type", "eg1"),
        ],
        2,
    )?;
    if !r_pc.status().is_success() {
        return Err(format!("PC token HTTP {}", r_pc.status().as_u16()));
    }
    let pc_tok = r_pc
        .json::<Value>()
        .ok()
        .and_then(|j| {
            j.get("access_token")
                .and_then(|v| v.as_str())
                .map(|s| s.to_string())
        })
        .filter(|s| !s.is_empty())
        .ok_or_else(|| "Empty PC access_token".to_string())?;

    let r_eos = AUTH_CLIENT
        .post(EOS_AUTH_URL)
        .header("Authorization", &basic_pc)
        .header(
            "User-Agent",
            "EOS-SDK/1.16.3000-33300249 (Windows/10.0.19041.4165.64bit) Fortnite/++Fortnite+Release-30.00-CL-33962396",
        )
        .form(&[
            ("grant_type", "external_auth"),
            ("external_auth_type", "epicgames_access_token"),
            ("external_auth_token", &pc_tok),
            ("deployment_id", FORTNITE_DEPLOYMENT_ID),
            ("nonce", "fnupdater1"),
        ])
        .timeout(Duration::from_secs(15))
        .send()
        .map_err(|e| format!("EOS auth error: {e}"))?;
    if !r_eos.status().is_success() {
        return Err(format!("EOS auth HTTP {}", r_eos.status().as_u16()));
    }
    r_eos
        .json::<Value>()
        .ok()
        .and_then(|j| {
            j.get("access_token")
                .and_then(|v| v.as_str())
                .map(|s| s.to_string())
        })
        .filter(|s| !s.is_empty())
        .ok_or_else(|| "Empty EOS access_token".to_string())
}

fn locker_skin_id(locker_json: &Value) -> Option<String> {
    let slots = locker_json
        .get("activeLoadoutGroup")?
        .get("loadouts")?
        .get("CosmeticLoadout:LoadoutSchema_Character")?
        .get("loadoutSlots")?
        .as_array()?;
    for slot in slots {
        let tmpl = slot
            .get("slotTemplate")
            .and_then(|v| v.as_str())
            .unwrap_or("");
        if tmpl == "CosmeticLoadoutSlotTemplate:LoadoutSlot_Character" {
            let raw = slot.get("equippedItemId")?.as_str()?.trim();
            if raw.is_empty() {
                continue;
            }
            let id = match raw.split_once(':') {
                Some((_, rest)) => rest.trim(),
                None => raw,
            };
            if !id.is_empty() {
                return Some(id.to_string());
            }
        }
    }
    None
}

pub fn fetch_account_avatar(account_id: &str, install_dir: &str) -> Value {
    let store = load_account_store();
    let aid = if account_id.trim().is_empty() {
        store.active_id.clone()
    } else {
        account_id.trim().to_string()
    };
    if aid.is_empty() {
        return json!({"ok": false, "error": "No active account"});
    }

    let eos_token = match eos_locker_token(&aid) {
        Ok(t) => t,
        Err(e) => return json!({"ok": false, "account_id": aid, "error": e}),
    };

    let enc_id = urlencoding::encode(&aid);
    let url = format!("{EOS_LOCKER_BASE_URL}/{FORTNITE_DEPLOYMENT_ID}/account/{enc_id}/items");
    let resp = match AUTH_CLIENT
        .get(&url)
        .header("Authorization", format!("Bearer {eos_token}"))
        .timeout(Duration::from_secs(15))
        .send()
    {
        Ok(r) if r.status().is_success() => r,
        Ok(r) => {
            return json!({"ok": false, "account_id": aid, "error": format!("Locker v4 HTTP {}", r.status().as_u16())})
        }
        Err(e) => return json!({"ok": false, "account_id": aid, "error": e.to_string()}),
    };

    let body: Value = match resp.json() {
        Ok(v) => v,
        Err(_) => return json!({"ok": false, "account_id": aid, "error": "Invalid Locker v4 JSON"}),
    };

    let skin_id = match locker_skin_id(&body) {
        Some(s) => s,
        None => {
            return json!({"ok": false, "account_id": aid, "error": "No equipped character found in Locker v4"})
        }
    };

    let safe_aid = sanitize_id(&aid);
    let avatars_dir = std::env::temp_dir().join("fnupdater_avatars");
    let out_path = avatars_dir.join(format!("{safe_aid}.png"));
    let skin_tag_path = avatars_dir.join(format!("{safe_aid}.id"));
    if out_path.is_file()
        && std::fs::metadata(&out_path)
            .map(|m| m.len() > 200)
            .unwrap_or(false)
        && std::fs::read_to_string(&skin_tag_path)
            .map(|s| s.trim() == skin_id)
            .unwrap_or(false)
    {
        return json!({
            "ok": true,
            "account_id": aid,
            "skin_id": skin_id,
            "path": out_path.to_string_lossy(),
            "source": "temp_cache",
            "cached": true,
        });
    }

    match crate::keyart::skin_icon(install_dir, &skin_id, &out_path) {
        Ok(src) => {
            let _ = std::fs::write(&skin_tag_path, &skin_id);
            json!({
                "ok": true,
                "account_id": aid,
                "skin_id": skin_id,
                "path": out_path.to_string_lossy(),
                "source": src,
                "cached": false,
            })
        }
        Err(e) => json!({
            "ok": false,
            "account_id": aid,
            "skin_id": skin_id,
            "error": e,
        }),
    }
}

fn read_device_auth(val: &Value) -> Option<DeviceAuth> {
    let da = val.get("device_auth")?.as_object()?;
    let aid = da.get("account_id")?.as_str()?.trim().to_string();
    let did = da.get("device_id")?.as_str()?.trim().to_string();
    let sec = da.get("secret")?.as_str()?.trim().to_string();
    if aid.is_empty() || did.is_empty() || sec.is_empty() {
        return None;
    }
    Some(DeviceAuth {
        account_id: aid,
        device_id: did,
        secret: sec,
    })
}

fn refresh_candidates() -> Vec<String> {
    let mut out = Vec::new();
    let store = load_account_store();
    if let Some(own) = store.accounts.get(&store.active_id) {
        if let Some(rt) = own.get("refresh_token").and_then(|v| v.as_str()) {
            let s = rt.trim();
            if !s.is_empty() {
                out.push(s.to_string());
            }
        }
    }
    out
}

fn exchange_launcher_token(source_token: &str, fallback_display: &str) -> Option<Value> {
    let r_ex = http_get_bearer(EXCHANGE_URL, source_token, 3).ok()?;
    if !r_ex.status().is_success() {
        return None;
    }
    let ex_json: Value = r_ex.json().ok()?;
    let ex_code = ex_json.get("code")?.as_str()?.trim();
    if ex_code.is_empty() {
        return None;
    }
    let basic = format!("Basic {LAUNCHER_OAUTH_BASIC}");
    let r_tok = http_post_form(
        OAUTH_URL,
        &basic,
        &[
            ("grant_type", "exchange_code"),
            ("exchange_code", ex_code),
            ("token_type", "eg1"),
        ],
        3,
    )
    .ok()?;
    if !r_tok.status().is_success() {
        return None;
    }
    let mut j: Value = r_tok.json().ok()?;
    if let Some(obj) = j.as_object_mut() {
        let has_disp = obj
            .get("displayName")
            .and_then(|v| v.as_str())
            .map(|s| !s.trim().is_empty())
            .unwrap_or(false);
        if !has_disp && !fallback_display.is_empty() {
            obj.insert(
                "displayName".to_string(),
                Value::String(fallback_display.to_string()),
            );
        }
        let expires_in = obj
            .get("expires_in")
            .and_then(|v| v.as_f64())
            .unwrap_or(3600.0);
        obj.insert("expires_epoch".to_string(), json!(now_epoch() + expires_in));
    }
    Some(j)
}

fn create_device_auth(account_id: &str, access_token: &str) -> Option<DeviceAuth> {
    let encoded = urlencoding::encode(account_id);
    let url = format!("{DEVICE_AUTH_PREFIX}{encoded}{DEVICE_AUTH_SUFFIX}");
    let resp = AUTH_CLIENT
        .post(&url)
        .header("Authorization", format!("Bearer {access_token}"))
        .header("Content-Type", "application/json")
        .body("{}")
        .send()
        .ok()?;
    if !resp.status().is_success() {
        return None;
    }
    let j: Value = resp.json().ok()?;
    let did = j.get("deviceId")?.as_str()?.trim().to_string();
    let sec = j.get("secret")?.as_str()?.trim().to_string();
    let aid = j
        .get("accountId")
        .and_then(|v| v.as_str())
        .map(|s| s.trim().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| account_id.to_string());
    if did.is_empty() || sec.is_empty() || aid.is_empty() {
        return None;
    }
    Some(DeviceAuth {
        account_id: aid,
        device_id: did,
        secret: sec,
    })
}

fn token_from_device_auth(da: &DeviceAuth, fallback_display: &str) -> Option<Value> {
    let basic = format!("Basic {DEVICE_OAUTH_BASIC}");
    let resp = http_post_form(
        OAUTH_URL,
        &basic,
        &[
            ("grant_type", "device_auth"),
            ("account_id", &da.account_id),
            ("device_id", &da.device_id),
            ("secret", &da.secret),
        ],
        3,
    )
    .ok()?;
    if !resp.status().is_success() {
        return None;
    }
    let mut sw: Value = resp.json().ok()?;
    let sw_token = sw
        .get("access_token")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let disp = sw
        .get("displayName")
        .and_then(|v| v.as_str())
        .filter(|s| !s.trim().is_empty())
        .unwrap_or(fallback_display)
        .to_string();
    if sw_token.is_empty() {
        return None;
    }
    if let Some(launcher) = exchange_launcher_token(&sw_token, &disp) {
        return Some(launcher);
    }
    if let Some(obj) = sw.as_object_mut() {
        let expires_in = obj
            .get("expires_in")
            .and_then(|v| v.as_f64())
            .unwrap_or(3600.0);
        obj.insert("expires_epoch".to_string(), json!(now_epoch() + expires_in));
        if !disp.is_empty() {
            obj.entry("displayName".to_string())
                .or_insert_with(|| Value::String(disp));
        }
    }
    Some(sw)
}

pub fn get_access_token(force: bool) -> Result<(String, Value), String> {
    let store = load_account_store();
    let own = store.accounts.get(&store.active_id).cloned();
    if !force {
        if let Some(ref o) = own {
            let tok = o.get("access_token").and_then(|v| v.as_str()).unwrap_or("");
            let exp = o
                .get("expires_epoch")
                .and_then(|v| v.as_f64())
                .unwrap_or(0.0);
            if !tok.is_empty() && now_epoch() < exp - 120.0 {
                return Ok((tok.to_string(), o.clone()));
            }
        }
    }

    if let Some(ref o) = own {
        if let Some(da) = read_device_auth(o) {
            let fallback_disp = o.get("displayName").and_then(|v| v.as_str()).unwrap_or("");
            if let Some(tok_json) = token_from_device_auth(&da, fallback_disp) {
                if let Some(tok) = tok_json.get("access_token").and_then(|v| v.as_str()) {
                    if !tok.is_empty() {
                        save_auth_with_device(&tok_json, Some(&da));
                        return Ok((tok.to_string(), tok_json));
                    }
                }
            }
        }
    }

    let cands = refresh_candidates();
    if cands.is_empty() {
        return Err("No active Epic session found. Sign in to continue.".to_string());
    }

    let basic = format!("Basic {LAUNCHER_OAUTH_BASIC}");
    let mut last_http: Option<u16> = None;
    let mut last_net = String::new();
    for rt in cands {
        for i in 0..2 {
            match AUTH_CLIENT
                .post(OAUTH_URL)
                .header("Authorization", &basic)
                .form(&[
                    ("grant_type", "refresh_token"),
                    ("refresh_token", rt.as_str()),
                    ("token_type", "eg1"),
                ])
                .send()
            {
                Ok(resp) => {
                    if resp.status().is_success() {
                        if let Ok(mut j) = resp.json::<Value>() {
                            if let Some(obj) = j.as_object_mut() {
                                let expires_in = obj
                                    .get("expires_in")
                                    .and_then(|v| v.as_f64())
                                    .unwrap_or(3600.0);
                                obj.insert(
                                    "expires_epoch".to_string(),
                                    json!(now_epoch() + expires_in),
                                );
                                obj.insert(
                                    "refreshed_at".to_string(),
                                    Value::String(now_timestamp()),
                                );
                                let has_disp = obj
                                    .get("displayName")
                                    .and_then(|v| v.as_str())
                                    .map(|s| !s.is_empty())
                                    .unwrap_or(false);
                                if !has_disp {
                                    if let Some(d) = own
                                        .as_ref()
                                        .and_then(|o| o.get("displayName"))
                                        .and_then(|v| v.as_str())
                                    {
                                        obj.insert(
                                            "displayName".to_string(),
                                            Value::String(d.to_string()),
                                        );
                                    }
                                }
                            }
                            let keep_dev = own.as_ref().and_then(read_device_auth);
                            save_auth_with_device(&j, keep_dev.as_ref());
                            if let Some(tok) = j.get("access_token").and_then(|v| v.as_str()) {
                                return Ok((tok.to_string(), j));
                            }
                        }
                    } else {
                        let status = resp.status().as_u16();
                        last_http = Some(status);
                        if status < 500 {
                            break;
                        }
                    }
                }
                Err(e) => last_net = e.to_string(),
            }
            if i == 0 {
                thread::sleep(Duration::from_secs(1));
            }
        }
    }
    if let Some(status) = last_http {
        if status == 400 || status == 401 || status == 403 {
            return Err("Your Epic session has expired. Sign in to continue.".to_string());
        }
        return Err(format!(
            "Epic Games authentication failed (HTTP {status}). Please try again."
        ));
    }
    if !last_net.is_empty() {
        return Err("Unable to reach Epic Games authentication service. Check your connection and try again.".to_string());
    }
    Err("Your Epic session has expired. Sign in to continue.".to_string())
}

pub fn get_exchange_code() -> Result<(String, Value), String> {
    let (mut token, mut tj) = get_access_token(false)?;
    let mut resp = http_get_bearer(EXCHANGE_URL, &token, 3)
        .map_err(|e| format!("Unable to reach Epic exchange service: {e}"))?;
    if resp.status().as_u16() == 401 {
        let pair = get_access_token(true)?;
        token = pair.0;
        tj = pair.1;
        resp = http_get_bearer(EXCHANGE_URL, &token, 3).map_err(|e| {
            format!("Unable to reach Epic exchange service after token refresh: {e}")
        })?;
    }
    if !resp.status().is_success() {
        let status = resp.status().as_u16();
        let text = resp.text().unwrap_or_default();
        let msg = serde_json::from_str::<Value>(&text)
            .ok()
            .and_then(|j| {
                j.get("errorMessage")
                    .and_then(|v| v.as_str())
                    .map(|s| s.to_string())
            })
            .unwrap_or_else(|| format!("HTTP {status}"));
        return Err(format!(
            "Failed to obtain Epic exchange code ({msg}). Click Sign In to re-authenticate."
        ));
    }
    let data: Value = resp
        .json()
        .map_err(|_| "Invalid JSON response received from Epic exchange service.".to_string())?;
    let code = data
        .get("code")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    if code.is_empty() {
        return Err("Epic exchange service returned an empty exchange code.".to_string());
    }
    Ok((code, tj))
}

pub fn check_lightswitch() -> Result<Value, String> {
    let (mut token, _) = get_access_token(false)?;
    let mut resp = http_get_bearer(LIGHTSWITCH_URL, &token, 2)
        .map_err(|e| format!("Unable to reach Epic Lightswitch service: {e}"))?;
    if resp.status().as_u16() == 401 {
        token = get_access_token(true)?.0;
        resp = http_get_bearer(LIGHTSWITCH_URL, &token, 2)
            .map_err(|e| format!("Unable to reach Epic Lightswitch service: {e}"))?;
    }
    if !resp.status().is_success() {
        return Err(format!(
            "Lightswitch returned HTTP {}.",
            resp.status().as_u16()
        ));
    }
    let arr: Value = resp
        .json()
        .map_err(|_| "Invalid JSON from Epic Lightswitch service.".to_string())?;
    let entry = arr
        .as_array()
        .and_then(|a| {
            a.iter()
                .find(|x| {
                    x.get("serviceInstanceId")
                        .and_then(|v| v.as_str())
                        .map(|s| s.eq_ignore_ascii_case("fortnite"))
                        .unwrap_or(false)
                })
                .or_else(|| a.first())
        })
        .ok_or_else(|| "Empty response from Epic Lightswitch service.".to_string())?;

    let status = entry
        .get("status")
        .and_then(|v| v.as_str())
        .unwrap_or("UNKNOWN")
        .to_uppercase();
    let message = entry
        .get("message")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let banned = entry
        .get("banned")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);
    let allowed: Vec<String> = entry
        .get("allowedActions")
        .and_then(|v| v.as_array())
        .map(|a| {
            a.iter()
                .filter_map(|x| x.as_str().map(|s| s.to_uppercase()))
                .collect()
        })
        .unwrap_or_default();
    let can_play = status == "UP" && !banned && allowed.iter().any(|a| a == "PLAY");

    Ok(json!({
        "ok": true,
        "source": "lightswitch",
        "status": status,
        "can_play": can_play,
        "banned": banned,
        "allowed_actions": allowed,
        "message": message,
    }))
}

pub fn check_epic_status() -> Result<Value, String> {
    let resp = AUTH_CLIENT
        .get(EPIC_STATUS_URL)
        .timeout(Duration::from_secs(12))
        .send()
        .map_err(|e| format!("Unable to reach status.epicgames.com: {e}"))?;
    if !resp.status().is_success() {
        return Err(format!(
            "Status page returned HTTP {}.",
            resp.status().as_u16()
        ));
    }
    let j: Value = resp
        .json()
        .map_err(|_| "Invalid JSON from status.epicgames.com.".to_string())?;
    let indicator = j
        .get("status")
        .and_then(|s| s.get("indicator"))
        .and_then(|v| v.as_str())
        .unwrap_or("unknown")
        .to_lowercase();
    let description = j
        .get("status")
        .and_then(|s| s.get("description"))
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();

    let mut fn_status = "operational".to_string();
    let mut degraded: Vec<String> = Vec::new();
    if let Some(comps) = j.get("components").and_then(|v| v.as_array()) {
        for c in comps {
            let name = c.get("name").and_then(|v| v.as_str()).unwrap_or("");
            let st = c
                .get("status")
                .and_then(|v| v.as_str())
                .unwrap_or("operational")
                .to_lowercase();
            let low = name.to_lowercase();
            if low == "fortnite" {
                fn_status = st.clone();
            } else if st != "operational"
                && (low.contains("fortnite")
                    || low.contains("login")
                    || low.contains("matchmaking")
                    || low.contains("game services")
                    || low.contains("item shop"))
            {
                degraded.push(format!("{name}: {st}"));
            }
        }
    }

    let status_word = match fn_status.as_str() {
        "operational" => "UP",
        "under_maintenance" => "MAINTENANCE",
        "degraded_performance" | "partial_outage" => "DEGRADED",
        "major_outage" => "DOWN",
        _ => "UNKNOWN",
    };

    let msg = if !degraded.is_empty() {
        degraded.join(" | ")
    } else if !description.is_empty() {
        description.clone()
    } else {
        format!("Fortnite is {status_word}")
    };

    Ok(json!({
        "ok": true,
        "source": "status_page",
        "status": status_word,
        "can_play": status_word == "UP",
        "indicator": indicator,
        "description": description,
        "fortnite_status": fn_status,
        "degraded": degraded,
        "message": msg,
    }))
}

pub fn login_device() -> Result<(), String> {
    phase("auth", "Requesting Epic login link...");
    let basic = format!("Basic {DEVICE_OAUTH_BASIC}");
    let r_cc = http_post_form(
        OAUTH_URL,
        &basic,
        &[("grant_type", "client_credentials")],
        3,
    )
    .map_err(|_| {
        "Unable to reach Epic authentication servers. Check your internet connection.".to_string()
    })?;
    if !r_cc.status().is_success() {
        return Err(format!(
            "Failed to start Epic sign-in (HTTP {}).",
            r_cc.status().as_u16()
        ));
    }
    let cc_json: Value = r_cc.json().unwrap_or(Value::Null);
    let client_token = cc_json
        .get("access_token")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    if client_token.is_empty() {
        return Err("Epic did not return a client token.".to_string());
    }

    let r_da = http_post_form(
        DEVICE_AUTH_URL,
        &format!("Bearer {client_token}"),
        &[("prompt", "login")],
        3,
    )
    .map_err(|_| {
        "Unable to request Epic device login link. Check your internet connection.".to_string()
    })?;
    if !r_da.status().is_success() {
        return Err(format!(
            "Failed to request Epic login link (HTTP {}).",
            r_da.status().as_u16()
        ));
    }
    let da: Value = r_da.json().unwrap_or(Value::Null);
    let verify_url = da
        .get("verification_uri_complete")
        .or_else(|| da.get("verification_uri"))
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    let user_code = da
        .get("user_code")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    let device_code = da
        .get("device_code")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    let expires_in = da
        .get("expires_in")
        .and_then(|v| v.as_i64())
        .unwrap_or(600)
        .max(60);
    let mut interval = da
        .get("interval")
        .and_then(|v| v.as_i64())
        .unwrap_or(5)
        .max(2) as u64;

    if verify_url.is_empty() || device_code.is_empty() {
        return Err("Incomplete device authorization response from Epic.".to_string());
    }

    emit(json!({
        "type": "device_code_ready",
        "url": verify_url,
        "user_code": user_code,
        "expires_in": expires_in,
        "interval": interval,
    }));

    let deadline = now_epoch() + expires_in as f64;
    while now_epoch() < deadline {
        if is_cancelled() {
            return Err("__CANCELLED__".to_string());
        }
        let steps = (interval * 5).max(1);
        for _ in 0..steps {
            if is_cancelled() {
                return Err("__CANCELLED__".to_string());
            }
            thread::sleep(Duration::from_millis(200));
        }

        let r_poll = match AUTH_CLIENT
            .post(OAUTH_URL)
            .header("Authorization", &basic)
            .form(&[
                ("grant_type", "device_code"),
                ("device_code", device_code.as_str()),
            ])
            .send()
        {
            Ok(r) => r,
            Err(_) => continue,
        };

        if r_poll.status().is_success() {
            let mut sw: Value = r_poll.json().unwrap_or(Value::Null);
            let sw_token = sw
                .get("access_token")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim()
                .to_string();
            let account_id = sw
                .get("account_id")
                .and_then(|v| v.as_str())
                .unwrap_or("")
                .trim()
                .to_string();
            let display_name = sw
                .get("displayName")
                .and_then(|v| v.as_str())
                .map(|s| s.trim())
                .filter(|s| !s.is_empty())
                .unwrap_or(&account_id)
                .to_string();
            if sw_token.is_empty() || account_id.is_empty() {
                return Err("Epic returned an incomplete sign-in response.".to_string());
            }

            phase("auth", "Saving permanent device sign-in...");
            let dev_auth = create_device_auth(&account_id, &sw_token);
            let launcher_tok = exchange_launcher_token(&sw_token, &display_name);
            let save_tok = match launcher_tok {
                Some(lt) => lt,
                None => {
                    if let Some(obj) = sw.as_object_mut() {
                        let exp = obj
                            .get("expires_in")
                            .and_then(|v| v.as_f64())
                            .unwrap_or(3600.0);
                        obj.insert("expires_epoch".to_string(), json!(now_epoch() + exp));
                    }
                    sw
                }
            };
            save_auth_with_device(&save_tok, dev_auth.as_ref());
            let suffix = if dev_auth.is_some() {
                " (permanent device auth saved)."
            } else {
                "."
            };
            log(&format!("Signed in as {display_name}{suffix}"));
            emit(json!({
                "type": "login_done",
                "account": display_name,
                "account_id": account_id,
                "device_auth_saved": dev_auth.is_some(),
            }));
            return Ok(());
        }

        let status = r_poll.status().as_u16();
        let err_code = r_poll
            .text()
            .ok()
            .and_then(|t| serde_json::from_str::<Value>(&t).ok())
            .and_then(|j| {
                j.get("errorCode")
                    .and_then(|v| v.as_str())
                    .map(|s| s.to_lowercase())
            })
            .unwrap_or_default();

        if err_code.contains("authorization_pending") || err_code.contains("pending") {
            continue;
        }
        if err_code.contains("slow_down") {
            interval = (interval + 3).min(20);
            continue;
        }
        if err_code.contains("expired")
            || err_code.contains("not_found")
            || err_code.contains("invalid_grant")
        {
            return Err("The login link expired. Click Try Again to get a new link.".to_string());
        }
        if err_code.contains("access_denied")
            || err_code.contains("denied")
            || err_code.contains("canceled")
        {
            return Err("Sign-in was canceled or denied in the browser.".to_string());
        }
        if status >= 500 {
            continue;
        }
        return Err(format!("Epic sign-in failed (HTTP {status})."));
    }

    Err(
        "The login link expired before confirmation. Click Try Again to generate a new link."
            .to_string(),
    )
}

pub fn is_fortnite_running() -> (bool, String) {
    #[cfg(windows)]
    {
        let mut cmd = Command::new("tasklist");
        cmd.args(["/FO", "CSV", "/NH"])
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .stdin(Stdio::null())
            .creation_flags(CREATE_NO_WINDOW);
        if let Ok(output) = cmd.output() {
            let text = String::from_utf8_lossy(&output.stdout);
            for line in text.lines() {
                let l = line.trim();
                if let Some(rest) = l.strip_prefix('"') {
                    if let Some(idx) = rest.find('"') {
                        let name = rest[..idx].trim();
                        if GAME_PROCESSES
                            .iter()
                            .any(|p| name.eq_ignore_ascii_case(p))
                        {
                            return (true, name.to_string());
                        }
                    }
                }
            }
        }
    }
    #[cfg(target_os = "linux")]
    {
        if let Ok(entries) = fs::read_dir("/proc") {
            for entry in entries.flatten() {
                let fname = entry.file_name();
                if !fname.to_string_lossy().chars().all(|c| c.is_ascii_digit()) {
                    continue;
                }
                let pdir = entry.path();
                if let Ok(raw) = fs::read(pdir.join("cmdline")) {
                    for part in raw.split(|&b| b == 0) {
                        if part.is_empty() {
                            continue;
                        }
                        let s = String::from_utf8_lossy(part);
                        let base = s.rsplit(['/', '\\']).next().unwrap_or("");
                        if GAME_PROCESSES
                            .iter()
                            .any(|p| base.eq_ignore_ascii_case(p))
                        {
                            return (true, base.to_string());
                        }
                    }
                }
                if let Ok(comm) = fs::read_to_string(pdir.join("comm")) {
                    let name = comm.trim();
                    if GAME_PROCESSES
                        .iter()
                        .any(|p| p.eq_ignore_ascii_case(name))
                    {
                        return (true, name.to_string());
                    }
                }
            }
        }
    }
    (false, String::new())
}

pub fn resolve_launch_exe(
    install_dir: &Path,
    preferred: &str,
    manifest: Option<&Manifest>,
) -> (Option<PathBuf>, bool, String, String) {
    let shipping = install_dir.join(GAME_SHIPPING_REL);
    let shipping_ok = shipping.is_file();
    let mut launch_cmd = String::new();
    let mut candidates: Vec<String> = Vec::new();
    if let Some(m) = manifest {
        let meta_exe = m.meta.launch_exe.replace('\\', "/").trim().to_string();
        launch_cmd = m.meta.launch_command.trim().to_string();
        if !meta_exe.is_empty() {
            candidates.push(meta_exe);
        }
    }
    for rel in LAUNCH_CANDIDATES {
        if !candidates.iter().any(|c| c == rel) {
            candidates.push((*rel).to_string());
        }
    }
    let pref = preferred.trim();
    if !pref.is_empty() && !pref.eq_ignore_ascii_case("auto") {
        let mut pref_rel = pref.replace('\\', "/");
        if !pref_rel.contains('/') {
            pref_rel = format!("FortniteGame/Binaries/Win64/{pref_rel}");
        }
        let found = safe_join(install_dir, &pref_rel)
            .ok()
            .filter(|p| p.is_file());
        return (found, shipping_ok, launch_cmd, pref_rel);
    }
    for rel in &candidates {
        if let Ok(p) = safe_join(install_dir, rel) {
            if p.is_file() {
                return (Some(p), shipping_ok, launch_cmd, rel.clone());
            }
        }
    }
    let fallback = candidates
        .first()
        .cloned()
        .unwrap_or_else(|| LAUNCH_CANDIDATES[0].to_string());
    (None, shipping_ok, launch_cmd, fallback)
}

fn split_windows_args(cmd: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut in_quotes = false;
    for ch in cmd.chars() {
        match ch {
            '"' => in_quotes = !in_quotes,
            ' ' | '\t' if !in_quotes => {
                if !cur.is_empty() {
                    out.push(std::mem::take(&mut cur));
                }
            }
            _ => cur.push(ch),
        }
    }
    if !cur.is_empty() {
        out.push(cur);
    }
    out
}

pub fn format_cmd_redacted(exe: &Path, args: &[String]) -> String {
    let quote = |s: &str| {
        if s.contains(' ') || s.contains('\t') {
            format!("\"{s}\"")
        } else {
            s.to_string()
        }
    };
    let mut parts = Vec::with_capacity(args.len() + 1);
    parts.push(quote(&exe.to_string_lossy()));
    for a in args {
        if a.len() >= 15 && a[..15].eq_ignore_ascii_case("-AUTH_PASSWORD=") {
            parts.push("-AUTH_PASSWORD=<REDACTED>".to_string());
        } else {
            parts.push(quote(a));
        }
    }
    parts.join(" ")
}

pub fn launch_fortnite(
    install_dir: &Path,
    locale: &str,
    preferred_exe: &str,
    dry_run: bool,
    manifest: Option<&Manifest>,
) -> Result<(), String> {
    phase("check", "Checking game files and active processes...");
    if !install_dir.is_dir() {
        return Err(format!(
            "Install folder does not exist: {}",
            install_dir.display()
        ));
    }
    let (running, proc_name) = is_fortnite_running();
    if running && !dry_run {
        return Err(format!(
            "Fortnite is already running ({proc_name}). Close it before launching another instance."
        ));
    }

    let (exe_opt, shipping_ok, launch_cmd, expected_rel) =
        resolve_launch_exe(install_dir, preferred_exe, manifest);
    if !shipping_ok {
        return Err(format!(
            "Core game binary missing: {GAME_SHIPPING_REL}. Run Update / Verify first."
        ));
    }
    let exe_path = exe_opt.ok_or_else(|| {
        format!(
            "Launch executable not found: {expected_rel}. Run Update / Verify or adjust Launch Executable in Settings."
        )
    })?;

    phase(
        "auth",
        "Checking Fortnite server status and verifying Epic account...",
    );
    let ls_info = check_lightswitch().ok();
    if let Some(ref ls) = ls_info {
        let banned = ls.get("banned").and_then(|v| v.as_bool()).unwrap_or(false);
        let status = ls.get("status").and_then(|v| v.as_str()).unwrap_or("UP");
        let can_play = ls.get("can_play").and_then(|v| v.as_bool()).unwrap_or(true);
        let msg = ls.get("message").and_then(|v| v.as_str()).unwrap_or("");
        if banned {
            return Err("Your Epic account is banned from Fortnite.".to_string());
        }
        if !dry_run && (!can_play || status != "UP") {
            let reason = if msg.is_empty() {
                format!("Fortnite servers are currently {status}.")
            } else {
                msg.to_string()
            };
            return Err(format!("Cannot launch right now: {reason}"));
        }
    }

    let (mut exchange_code, tj) = get_exchange_code()?;
    let account_id = tj
        .get("account_id")
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .trim()
        .to_string();
    if account_id.is_empty() {
        return Err(
            "Epic session is missing account_id. Click Sign In to authenticate again.".to_string(),
        );
    }
    let display_name = tj
        .get("displayName")
        .and_then(|v| v.as_str())
        .map(|s| s.trim())
        .filter(|s| !s.is_empty())
        .unwrap_or(&account_id)
        .to_string();
    let loc = if locale.trim().is_empty() {
        "en"
    } else {
        locale.trim()
    };

    let mut args = Vec::new();
    if !launch_cmd.is_empty() {
        args.extend(split_windows_args(&launch_cmd));
    }
    args.extend([
        "-AUTH_LOGIN=unused".to_string(),
        format!("-AUTH_PASSWORD={exchange_code}"),
        "-AUTH_TYPE=exchangecode".to_string(),
        "-epicapp=Fortnite".to_string(),
        "-epicenv=Prod".to_string(),
        format!("-epiclocale={loc}"),
        "-epicportal".to_string(),
        format!("-epicusername={display_name}"),
        format!("-epicuserid={account_id}"),
        "-epicsandboxid=fn".to_string(),
    ]);

    let redacted_cmd = format_cmd_redacted(&exe_path, &args);
    let exe_name = exe_path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("FortniteLauncher.exe")
        .to_string();
    let cwd = exe_path
        .parent()
        .map(|p| p.to_string_lossy().to_string())
        .unwrap_or_default();

    if dry_run {
        let has_code = !exchange_code.is_empty();
        exchange_code.clear();
        args.clear();
        log(&format!(
            "Dry-run launch verified using {exe_name} (locale={loc}, account={display_name})."
        ));
        log(&format!("Command (redacted): {redacted_cmd}"));
        emit(json!({
            "type": "launch_done",
            "dry_run": true,
            "pid": 0,
            "exe": exe_path.to_string_lossy(),
            "exe_name": exe_name,
            "cwd": cwd,
            "locale": loc,
            "account": display_name,
            "account_id": account_id,
            "already_running": running,
            "running_process": proc_name,
            "has_exchange_code": has_code,
            "command_redacted": redacted_cmd,
        }));
        return Ok(());
    }

    phase("launch", &format!("Starting {exe_name}..."));
    #[cfg(target_os = "linux")]
    let mut cmd = {
        let settings = crate::util::read_json::<Value>(&crate::util::settings_file());
        let cfg_runner = settings
            .as_ref()
            .and_then(|v| v.get("linux_runner"))
            .and_then(|v| v.as_str())
            .unwrap_or("");
        let runner = match crate::linux::find_runner(cfg_runner) {
            Some(p) => p,
            None if cfg_runner.trim().is_empty() => {
                phase("launch", "Installing Proton runner (umu-launcher)...");
                let (installed, ver) = crate::linux::install_runner()?;
                log(&format!(
                    "Installed umu-launcher {ver} at {}",
                    installed.display()
                ));
                installed
            }
            None => {
                return Err(format!(
                    "Configured runner not found: {cfg_runner}. Update Runner in Settings."
                ));
            }
        };
        let prefix = settings
            .as_ref()
            .and_then(|v| v.get("linux_prefix"))
            .and_then(|v| v.as_str())
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .map(PathBuf::from)
            .unwrap_or_else(|| crate::util::local_dir().join("prefix"));
        let _ = fs::create_dir_all(&prefix);
        if !crate::linux::proton_ready() {
            crate::linux::ensure_proton()?;
        }
        let proton = crate::linux::find_proton_dir()
            .map(|p| p.to_string_lossy().to_string())
            .unwrap_or_else(|| "GE-Proton".to_string());
        let mut c = Command::new(runner);
        c.arg(&exe_path)
            .args(&args)
            .env("WINEPREFIX", prefix)
            .env("GAMEID", "umu-fortnite")
            .env("STORE", "egs")
            .env("PROTONPATH", proton)
            .current_dir(exe_path.parent().unwrap_or(install_dir))
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null());
        c
    };
    #[cfg(not(target_os = "linux"))]
    let mut cmd = {
        let mut c = Command::new(&exe_path);
        c.args(&args)
            .current_dir(exe_path.parent().unwrap_or(install_dir))
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null());
        #[cfg(windows)]
        c.creation_flags(DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP);
        c
    };

    let spawn_res = cmd.spawn();
    exchange_code.clear();
    args.clear();

    #[cfg(target_os = "linux")]
    let mut child = spawn_res.map_err(|e| format!("Failed to start {exe_name}: {e}"))?;
    #[cfg(not(target_os = "linux"))]
    let child = spawn_res.map_err(|e| format!("Failed to start {exe_name}: {e}"))?;
    let pid = child.id();
    #[cfg(target_os = "linux")]
    crate::linux::wait_for_proton(&mut child)?;
    log(&format!(
        "Launched {exe_name} (PID {pid}) for account {display_name} [locale={loc}]."
    ));
    emit(json!({
        "type": "launch_done",
        "dry_run": false,
        "pid": pid,
        "exe": exe_path.to_string_lossy(),
        "exe_name": exe_name,
        "cwd": cwd,
        "locale": loc,
        "account": display_name,
        "account_id": account_id,
        "command_redacted": redacted_cmd,
    }));
    Ok(())
}

pub fn fetch_library_items(enabled: bool) -> Result<(), String> {
    if !enabled {
        emit(json!({
            "type": "library",
            "enabled": false,
            "items": [],
        }));
        return Ok(());
    }

    const MAX_LIBRARY_PAGES: usize = 50;
    let (mut bearer, _token_json) = get_access_token(false)?;

    let mut records: Vec<Value> = Vec::new();
    let mut cursor: Option<String> = None;
    for _page in 0..MAX_LIBRARY_PAGES {
        let url = match &cursor {
            Some(c) if !c.is_empty() => {
                format!("{LIBRARY_ITEMS_URL}&cursor={}", urlencoding::encode(c))
            }
            _ => LIBRARY_ITEMS_URL.to_string(),
        };
        let mut resp = http_get_bearer(&url, &bearer, 2)?;
        if resp.status().as_u16() == 401 {
            let (fresh, _) = get_access_token(true)?;
            bearer = fresh;
            resp = http_get_bearer(&url, &bearer, 2)?;
        }
        let status = resp.status();
        let body: Value = resp
            .json()
            .map_err(|e| format!("Invalid Library API JSON response: {e}"))?;
        if !status.is_success() {
            let err_code = body
                .get("errorCode")
                .and_then(|v| v.as_str())
                .unwrap_or("unknown");
            return Err(format!(
                "Library API returned HTTP {} (errorCode={err_code})",
                status.as_u16()
            ));
        }
        if let Some(arr) = body.get("records").and_then(|v| v.as_array()) {
            records.extend(arr.iter().cloned());
        }
        cursor = body
            .get("responseMetadata")
            .and_then(|m| m.get("nextCursor"))
            .and_then(|v| v.as_str())
            .filter(|s| !s.is_empty())
            .map(|s| s.to_string());
        if cursor.is_none() {
            break;
        }
    }

    let mut assets_resp = http_get_bearer(WINDOWS_ASSETS_URL, &bearer, 2)?;
    if assets_resp.status().as_u16() == 401 {
        let (fresh, _) = get_access_token(true)?;
        bearer = fresh;
        assets_resp = http_get_bearer(WINDOWS_ASSETS_URL, &bearer, 2)?;
    }
    let assets_status = assets_resp.status();
    let assets_body: Value = assets_resp
        .json()
        .map_err(|e| format!("Invalid Windows Assets API JSON response: {e}"))?;
    if !assets_status.is_success() {
        let err_code = assets_body
            .get("errorCode")
            .and_then(|v| v.as_str())
            .unwrap_or("unknown");
        return Err(format!(
            "Windows Assets API returned HTTP {} (errorCode={err_code})",
            assets_status.as_u16()
        ));
    }

    let mut windows_apps = std::collections::HashSet::new();
    if let Some(arr) = assets_body.as_array() {
        for item in arr {
            if let Some(app_name) = item.get("appName").and_then(|v| v.as_str()) {
                windows_apps.insert(app_name.to_string());
            }
        }
    }

    let filtered: Vec<Value> = records
        .into_iter()
        .filter(|rec| {
            rec.get("appName")
                .and_then(|v| v.as_str())
                .map(|app| windows_apps.contains(app))
                .unwrap_or(false)
        })
        .collect();

    emit(json!({
        "type": "library",
        "enabled": true,
        "count": filtered.len(),
        "items": filtered,
    }));
    Ok(())
}
