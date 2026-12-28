use anyhow::{anyhow, Context, Result};
use base64::Engine;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;
use std::fs::File;
use std::io::{Cursor, Read, Seek};
use std::path::Path;
use zip::ZipArchive;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PermissionDetail {
    pub name: String,
    pub risk_level: String, // "high" | "medium" | "normal"
    pub description_zh: String,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PackageMetadata {
    pub container_format: String, // "APK" | "APKS" | "APKM" | "XAPK"
    pub package_name: String,
    pub app_label: Option<String>,
    pub version_name: Option<String>,
    pub version_code: Option<u32>,
    pub min_sdk: Option<u32>,
    pub target_sdk: Option<u32>,
    pub supported_abis: Vec<String>,
    pub permissions: Vec<PermissionDetail>,
    pub split_apk_names: Vec<String>,
    pub obb_files: Vec<String>,
    pub signature_sha256: Option<String>,
    pub icon_png_b64: Option<String>,
    pub total_uncompressed_bytes: u64,
}

impl PackageMetadata {
    pub fn is_compatible_with(&self, device_sdk: u32, device_abi: &str) -> (bool, Vec<String>) {
        let mut warnings = Vec::new();
        let mut ok = true;
        if let Some(min_sdk) = self.min_sdk {
            if device_sdk < min_sdk {
                ok = false;
                warnings.push(format!(
                    "设备 Android SDK ({device_sdk}) 低于应用最低要求 minSdkVersion ({min_sdk})"
                ));
            }
        }
        if !self.supported_abis.is_empty()
            && !self.supported_abis.iter().any(|abi| abi == device_abi || (device_abi == "arm64-v8a" && abi == "armeabi-v7a"))
        {
            ok = false;
            warnings.push(format!(
                "原生库架构 {:?} 与当前设备 ({device_abi}) 不兼容",
                self.supported_abis
            ));
        }
        (ok, warnings)
    }
}

pub fn inspect_package_file(path: &Path) -> Result<PackageMetadata> {
    let ext = path
        .extension()
        .and_then(|s| s.to_str())
        .unwrap_or("apk")
        .to_ascii_lowercase();
    let file = File::open(path).with_context(|| format!("failed to open package {:?}", path))?;

    match ext.as_str() {
        "apks" | "apkm" | "xapk" => inspect_bundle_archive(file, &ext.to_ascii_uppercase()),
        _ => inspect_single_apk(file, "APK"),
    }
}

fn inspect_bundle_archive<R: Read + Seek>(reader: R, format_label: &str) -> Result<PackageMetadata> {
    let mut outer = ZipArchive::new(reader).context("invalid bundle zip archive")?;
    let mut split_apk_names = Vec::new();
    let mut obb_files = Vec::new();
    let mut abis = BTreeSet::new();
    let mut base_apk_bytes: Option<Vec<u8>> = None;
    let mut xapk_manifest_json: Option<serde_json::Value> = None;
    let mut total_bytes = 0u64;

    for i in 0..outer.len() {
        let mut entry = outer.by_index(i)?;
        total_bytes += entry.size();
        let name = entry.name().to_string();
        if name.ends_with(".apk") {
            let is_base = name.ends_with("base.apk")
                || name == "base-master.apk"
                || (base_apk_bytes.is_none() && !name.contains("config."));
            for known_abi in ["arm64_v8a", "arm64-v8a", "armeabi_v7a", "armeabi-v7a", "x86_64", "x86"] {
                if name.contains(known_abi) {
                    abis.insert(known_abi.replace('_', "-"));
                }
            }
            if is_base {
                let mut buf = Vec::with_capacity(entry.size() as usize);
                entry.read_to_end(&mut buf)?;
                base_apk_bytes = Some(buf);
            }
            split_apk_names.push(name);
        } else if name.ends_with(".obb") {
            obb_files.push(name);
        } else if name.ends_with("manifest.json") || name.ends_with("info.json") {
            let mut txt = String::new();
            let _ = entry.read_to_string(&mut txt);
            if let Ok(v) = serde_json::from_str::<serde_json::Value>(&txt) {
                xapk_manifest_json = Some(v);
            }
        }
    }

    let base_bytes = base_apk_bytes.ok_or_else(|| anyhow!("bundle contains no base .apk entry"))?;
    let mut meta = inspect_single_apk(Cursor::new(base_bytes), format_label)?;
    meta.split_apk_names = split_apk_names;
    meta.obb_files = obb_files;
    meta.total_uncompressed_bytes = total_bytes;
    for a in abis {
        if !meta.supported_abis.contains(&a) {
            meta.supported_abis.push(a);
        }
    }
    if let Some(json) = xapk_manifest_json {
        if meta.app_label.is_none() {
            meta.app_label = json.get("name").and_then(|v| v.as_str()).map(String::from);
        }
        if meta.package_name.is_empty() {
            if let Some(pkg) = json.get("package_name").and_then(|v| v.as_str()) {
                meta.package_name = pkg.to_string();
            }
        }
    }
    Ok(meta)
}

pub fn inspect_single_apk<R: Read + Seek>(reader: R, format_label: &str) -> Result<PackageMetadata> {
    let mut zip = ZipArchive::new(reader).context("invalid APK zip structure")?;
    let mut abis = BTreeSet::new();
    let mut sig_sha256 = None;
    let mut best_icon: Option<(usize, Vec<u8>)> = None;
    let mut manifest_bytes = None;
    let mut total_bytes = 0u64;

    for i in 0..zip.len() {
        let mut entry = zip.by_index(i)?;
        total_bytes += entry.size();
        let name = entry.name().to_string();
        if name == "AndroidManifest.xml" {
            let mut buf = Vec::with_capacity(entry.size() as usize);
            entry.read_to_end(&mut buf)?;
            manifest_bytes = Some(buf);
        } else if let Some(rest) = name.strip_prefix("lib/") {
            if let Some((abi, _)) = rest.split_once('/') {
                abis.insert(abi.to_string());
            }
        } else if sig_sha256.is_none()
            && name.starts_with("META-INF/")
            && (name.ends_with(".RSA") || name.ends_with(".DSA") || name.ends_with(".EC"))
        {
            let mut cert = Vec::new();
            entry.read_to_end(&mut cert)?;
            let digest = Sha256::digest(&cert);
            sig_sha256 = Some(
                digest
                    .iter()
                    .map(|b| format!("{b:02X}"))
                    .collect::<Vec<_>>()
                    .join(":"),
            );
        } else if (name.contains("ic_launcher") || name.contains("app_icon")) && name.ends_with(".png") {
            let sz = entry.size() as usize;
            if sz > 0 && sz < 512 * 1024 && best_icon.as_ref().map_or(true, |(prev, _)| sz > *prev) {
                let mut png = Vec::with_capacity(sz);
                entry.read_to_end(&mut png)?;
                best_icon = Some((sz, png));
            }
        }
    }

    let manifest = manifest_bytes.ok_or_else(|| anyhow!("AndroidManifest.xml missing in APK"))?;
    let parsed = parse_binary_axml(&manifest)?;

    Ok(PackageMetadata {
        container_format: format_label.to_string(),
        package_name: parsed.package_name,
        app_label: parsed.app_label,
        version_name: parsed.version_name,
        version_code: parsed.version_code,
        min_sdk: parsed.min_sdk,
        target_sdk: parsed.target_sdk,
        supported_abis: abis.into_iter().collect(),
        permissions: parsed
            .permissions
            .into_iter()
            .map(classify_permission)
            .collect(),
        split_apk_names: vec!["base.apk".to_string()],
        obb_files: Vec::new(),
        signature_sha256: sig_sha256,
        icon_png_b64: best_icon.map(|(_, bytes)| base64::engine::general_purpose::STANDARD.encode(bytes)),
        total_uncompressed_bytes: total_bytes,
    })
}

#[derive(Default)]
pub struct AxmlParsed {
    package_name: String,
    app_label: Option<String>,
    version_name: Option<String>,
    version_code: Option<u32>,
    min_sdk: Option<u32>,
    target_sdk: Option<u32>,
    permissions: BTreeSet<String>,
}

fn read_u16_le(data: &[u8], off: usize) -> Option<u16> {
    data.get(off..off + 2).map(|b| u16::from_le_bytes([b[0], b[1]]))
}

fn read_u32_le(data: &[u8], off: usize) -> Option<u32> {
    data.get(off..off + 4)
        .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
}

/// Parses compiled Android Binary XML (`RES_XML_TYPE = 0x0003`) string pool & start-element chunks.
pub fn parse_binary_axml(data: &[u8]) -> Result<AxmlParsed> {
    let magic = read_u16_le(data, 0).ok_or_else(|| anyhow!("truncated AXML"))?;
    if magic != 0x0003 {
        return Err(anyhow!("not a binary AndroidManifest.xml (type=0x{magic:04X})"));
    }
    let header_size = read_u16_le(data, 2).unwrap_or(8) as usize;
    let mut pos = header_size;
    let mut strings: Vec<String> = Vec::new();
    let mut out = AxmlParsed::default();

    while pos + 8 <= data.len() {
        let chunk_type = read_u16_le(data, pos).unwrap_or(0);
        let chunk_header_size = read_u16_le(data, pos + 2).unwrap_or(8) as usize;
        let chunk_size = read_u32_le(data, pos + 4).unwrap_or(0) as usize;
        if chunk_size < 8 || pos + chunk_size > data.len() {
            break;
        }

        match chunk_type {
            0x0001 => {
                // RES_STRING_POOL_TYPE
                let string_count = read_u32_le(data, pos + 8).unwrap_or(0) as usize;
                let flags = read_u32_le(data, pos + 16).unwrap_or(0);
                let strings_start = read_u32_le(data, pos + 20).unwrap_or(0) as usize;
                let is_utf8 = (flags & (1 << 8)) != 0;
                let offsets_base = pos + chunk_header_size;
                let pool_base = pos + strings_start;

                for idx in 0..string_count {
                    let Some(rel) = read_u32_le(data, offsets_base + idx * 4) else {
                        break;
                    };
                    let str_pos = pool_base + rel as usize;
                    if str_pos >= pos + chunk_size {
                        strings.push(String::new());
                        continue;
                    }
                    let s = if is_utf8 {
                        decode_axml_utf8(&data[str_pos..pos + chunk_size])
                    } else {
                        decode_axml_utf16(&data[str_pos..pos + chunk_size])
                    };
                    strings.push(s);
                }
            }
            0x0102 => {
                // RES_XML_START_ELEMENT_TYPE
                let name_idx = read_u32_le(data, pos + 20).unwrap_or(u32::MAX) as usize;
                let attr_start = read_u16_le(data, pos + 24).unwrap_or(20) as usize;
                let attr_size = read_u16_le(data, pos + 26).unwrap_or(20) as usize;
                let attr_count = read_u16_le(data, pos + 28).unwrap_or(0) as usize;
                let elem_name = strings.get(name_idx).map(|s| s.as_str()).unwrap_or("");
                let attrs_base = pos + 16 + attr_start;

                for a in 0..attr_count {
                    let a_pos = attrs_base + a * attr_size;
                    if a_pos + 20 > pos + chunk_size {
                        break;
                    }
                    let attr_name_idx = read_u32_le(data, a_pos + 4).unwrap_or(u32::MAX) as usize;
                    let raw_val_idx = read_u32_le(data, a_pos + 8).unwrap_or(u32::MAX) as usize;
                    let data_type = data.get(a_pos + 15).copied().unwrap_or(0);
                    let data_val = read_u32_le(data, a_pos + 16).unwrap_or(0);
                    let attr_name = strings.get(attr_name_idx).map(|s| s.as_str()).unwrap_or("");
                    let str_val = if raw_val_idx != u32::MAX as usize {
                        strings.get(raw_val_idx).cloned()
                    } else if data_type == 0x03 {
                        strings.get(data_val as usize).cloned()
                    } else {
                        None
                    };

                    match (elem_name, attr_name) {
                        ("manifest", "package") => {
                            if let Some(v) = str_val {
                                out.package_name = v;
                            }
                        }
                        ("manifest", "versionCode") => out.version_code = Some(data_val),
                        ("manifest", "versionName") => out.version_name = str_val,
                        ("uses-sdk", "minSdkVersion") => out.min_sdk = Some(data_val),
                        ("uses-sdk", "targetSdkVersion") => out.target_sdk = Some(data_val),
                        ("uses-permission" | "uses-permission-sdk-23", "name") => {
                            if let Some(v) = str_val {
                                out.permissions.insert(v);
                            }
                        }
                        ("application", "label") => {
                            if let Some(v) = str_val {
                                if !v.is_empty() {
                                    out.app_label = Some(v);
                                }
                            }
                        }
                        _ => {}
                    }
                }
            }
            _ => {}
        }

        pos += chunk_size;
    }

    Ok(out)
}

fn decode_axml_utf8(slice: &[u8]) -> String {
    if slice.is_empty() {
        return String::new();
    }
    let (_, rest) = read_varint_u8(slice);
    let (byte_len, rest) = read_varint_u8(rest);
    let end = byte_len.min(rest.len());
    String::from_utf8_lossy(&rest[..end]).into_owned()
}

fn read_varint_u8(slice: &[u8]) -> (usize, &[u8]) {
    if slice.is_empty() {
        return (0, slice);
    }
    if (slice[0] & 0x80) != 0 && slice.len() >= 2 {
        let len = (((slice[0] & 0x7F) as usize) << 8) | (slice[1] as usize);
        (len, &slice[2..])
    } else {
        (slice[0] as usize, &slice[1..])
    }
}

fn decode_axml_utf16(slice: &[u8]) -> String {
    if slice.len() < 2 {
        return String::new();
    }
    let first = u16::from_le_bytes([slice[0], slice[1]]);
    let (char_len, start) = if (first & 0x8000) != 0 && slice.len() >= 4 {
        let second = u16::from_le_bytes([slice[2], slice[3]]);
        ((((first & 0x7FFF) as usize) << 16) | (second as usize), 4)
    } else {
        (first as usize, 2)
    };
    let mut u16s = Vec::with_capacity(char_len);
    for i in 0..char_len {
        let off = start + i * 2;
        if off + 2 > slice.len() {
            break;
        }
        u16s.push(u16::from_le_bytes([slice[off], slice[off + 1]]));
    }
    String::from_utf16_lossy(&u16s)
}

fn classify_permission(name: String) -> PermissionDetail {
    let short = name.rsplit('.').next().unwrap_or(&name);
    let (risk, desc) = match short {
        "CAMERA" => ("high", "拍摄照片和录制视频"),
        "RECORD_AUDIO" => ("high", "使用麦克风录制音频"),
        "READ_CONTACTS" | "WRITE_CONTACTS" => ("high", "读取或修改通讯录联系人"),
        "ANSWER_PHONE_CALLS" | "CALL_PHONE" | "READ_PHONE_STATE" | "READ_CALL_LOG" => {
            ("high", "拨打/接听电话及读取通话状态")
        }
        "SEND_SMS" | "READ_SMS" | "RECEIVE_SMS" => ("high", "读取或发送短信/验证码"),
        "ACCESS_FINE_LOCATION" | "ACCESS_COARSE_LOCATION" => ("high", "获取设备地理位置"),
        "MANAGE_EXTERNAL_STORAGE" | "WRITE_EXTERNAL_STORAGE" | "READ_EXTERNAL_STORAGE" => {
            ("medium", "读写手机共享存储空间文件")
        }
        "REQUEST_INSTALL_PACKAGES" => ("high", "请求安装其他应用包"),
        "SYSTEM_ALERT_WINDOW" => ("medium", "在其他应用上层显示悬浮窗"),
        "BIND_ACCESSIBILITY_SERVICE" => ("high", "绑定无障碍辅助控制服务"),
        "BIND_NOTIFICATION_LISTENER_SERVICE" => ("high", "读取并交互通知栏消息"),
        "BLUETOOTH_CONNECT" | "BLUETOOTH_SCAN" => ("medium", "扫描并连接附近蓝牙设备"),
        "INTERNET" => ("normal", "访问互联网或局域网数据"),
        _ => ("normal", "常规系统功能访问权限"),
    };
    PermissionDetail {
        name,
        risk_level: risk.to_string(),
        description_zh: desc.to_string(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn permission_classifier_marks_sensitive_capabilities() {
        let p = classify_permission("android.permission.ANSWER_PHONE_CALLS".to_string());
        assert_eq!(p.risk_level, "high");
        assert!(p.description_zh.contains("电话"));
    }
}
