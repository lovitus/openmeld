use anyhow::{anyhow, Context, Result};
use base64::Engine;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeSet, HashMap, HashSet};
use std::fs::File;
use std::io::{Cursor, Read, Seek, SeekFrom};
use std::path::Path;
use zip::ZipArchive;

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PermissionDetail {
    pub name: String,
    pub risk_level: String, // "high" | "medium" | "normal"
    pub description_zh: String,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct PackageSignerInfo {
    #[serde(default)]
    pub scheme: String, // "v1" | "v2" | "v3" | "v3.1"
    #[serde(default)]
    pub subject_summary: String,
    #[serde(default)]
    pub sha256_fingerprint: String,
    #[serde(default)]
    pub md5_fingerprint: String,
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
    /// `None` for pure DEX packages (no native `.so` libraries — inherently 16 KB compatible),
    /// `Some(true)` when native `.so` libraries exist and all 64-bit ELF `PT_LOAD` segments align to `>= 16384`,
    /// `Some(false)` when at least one 64-bit ELF `PT_LOAD` segment has `p_align < 16384`.
    pub supports_16kb_pages: Option<bool>,
    pub permissions: Vec<PermissionDetail>,
    pub split_apk_names: Vec<String>,
    pub obb_files: Vec<String>,
    pub signature_sha256: Option<String>,
    pub sha256_fingerprint: Option<String>,
    #[serde(default)]
    pub md5_fingerprint: Option<String>,
    #[serde(default)]
    pub signer_subject: Option<String>,
    #[serde(default)]
    pub signature_scheme: Option<String>,
    #[serde(default)]
    pub signers: Vec<PackageSignerInfo>,
    pub icon_png_b64: Option<String>,
    pub total_uncompressed_bytes: u64,
}

pub type ApkInspectionReport = PackageMetadata;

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
            && !self.supported_abis.iter().any(|abi| {
                abi == device_abi || (device_abi == "arm64-v8a" && abi == "armeabi-v7a")
            })
        {
            ok = false;
            warnings.push(format!(
                "原生库架构 {:?} 与当前设备 ({device_abi}) 不兼容",
                self.supported_abis
            ));
        }
        if self.supports_16kb_pages == Some(false) {
            warnings.push(
                "部分 64 位原生库 (.so) ELF PT_LOAD 段未按 16 KB (0x4000) 对齐，在 16 KB 页大小 Android 15+ 设备上可能无法运行"
                    .to_string(),
            );
        }
        (ok, warnings)
    }
}

pub fn inspect_package_file(path: &Path) -> Result<PackageMetadata> {
    let ext = path
        .extension()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if ext == "aab" {
        return Err(anyhow!(
            "Android App Bundle (.aab) is an authoring format and cannot be installed directly"
        ));
    }
    let mut file = File::open(path).with_context(|| format!("failed to open package {:?}", path))?;

    match ext.as_str() {
        "apks" | "apkm" | "xapk" => inspect_bundle_archive(file, &ext.to_ascii_uppercase()),
        "apk" => inspect_single_apk(file, "APK"),
        _ => {
            // Extensionless or temp path (e.g. Explorer --package-reader temp file): sniff ZIP entries!
            let sniffed = sniff_zip_container_format(&mut file)?;
            file.seek(SeekFrom::Start(0))?;
            if sniffed == "APK" {
                inspect_single_apk(file, "APK")
            } else {
                inspect_bundle_archive(file, &sniffed)
            }
        }
    }
}

fn sniff_zip_container_format<R: Read + Seek>(reader: &mut R) -> Result<String> {
    let mut zip = ZipArchive::new(reader).context("invalid package ZIP archive")?;
    let mut has_root_manifest = false;
    let mut has_nested_apk = false;
    let mut has_xapk_manifest = false;
    let mut has_apkm_info = false;

    for i in 0..zip.len() {
        if let Ok(entry) = zip.by_index_raw(i) {
            let name = entry.name();
            if name.eq_ignore_ascii_case("AndroidManifest.xml") {
                has_root_manifest = true;
            } else if name.to_ascii_lowercase().ends_with(".apk") {
                has_nested_apk = true;
            } else if name.eq_ignore_ascii_case("manifest.json") {
                has_xapk_manifest = true;
            } else if name.eq_ignore_ascii_case("info.json") {
                has_apkm_info = true;
            }
        }
    }

    if has_root_manifest {
        Ok("APK".to_string())
    } else if has_nested_apk {
        if has_xapk_manifest {
            Ok("XAPK".to_string())
        } else if has_apkm_info {
            Ok("APKM".to_string())
        } else {
            Ok("APKS".to_string())
        }
    } else {
        Err(anyhow!("archive contains neither AndroidManifest.xml nor split .apk entries"))
    }
}

/// Checks whether a 64-bit ELF shared object (`arm64-v8a` / `x86_64`) has all `PT_LOAD`
/// program header segments aligned to at least 16 KB (`p_align >= 0x4000`).
pub fn check_elf64_16kb_page_alignment(elf_bytes: &[u8]) -> bool {
    const ELF_MAGIC: &[u8; 4] = b"\x7FELF";
    const ELFCLASS64: u8 = 2;
    const ELFDATA2LSB: u8 = 1;
    const ELFDATA2MSB: u8 = 2;
    const PT_LOAD: u32 = 1;
    const PAGE_16KB: u64 = 0x4000;

    if elf_bytes.len() < 64 || &elf_bytes[0..4] != ELF_MAGIC {
        return true;
    }
    let ei_class = elf_bytes[4];
    if ei_class != ELFCLASS64 {
        // 32-bit ELF (armeabi-v7a / x86) is not subject to 64-bit 16 KB kernel page requirement
        return true;
    }
    let ei_data = elf_bytes[5];
    let read_u16 = |off: usize| -> Option<u16> {
        let b = elf_bytes.get(off..off + 2)?;
        match ei_data {
            ELFDATA2LSB => Some(u16::from_le_bytes([b[0], b[1]])),
            ELFDATA2MSB => Some(u16::from_be_bytes([b[0], b[1]])),
            _ => None,
        }
    };
    let read_u32 = |off: usize| -> Option<u32> {
        let b = elf_bytes.get(off..off + 4)?;
        match ei_data {
            ELFDATA2LSB => Some(u32::from_le_bytes([b[0], b[1], b[2], b[3]])),
            ELFDATA2MSB => Some(u32::from_be_bytes([b[0], b[1], b[2], b[3]])),
            _ => None,
        }
    };
    let read_u64 = |off: usize| -> Option<u64> {
        let b = elf_bytes.get(off..off + 8)?;
        let arr: [u8; 8] = b.try_into().ok()?;
        match ei_data {
            ELFDATA2LSB => Some(u64::from_le_bytes(arr)),
            ELFDATA2MSB => Some(u64::from_be_bytes(arr)),
            _ => None,
        }
    };

    let Some(e_phoff_u64) = read_u64(32) else {
        return false;
    };
    let Some(e_phentsize) = read_u16(54) else {
        return false;
    };
    let Some(e_phnum) = read_u16(56) else {
        return false;
    };

    let Ok(e_phoff) = usize::try_from(e_phoff_u64) else {
        return false;
    };
    let phentsize = e_phentsize as usize;
    let phnum = e_phnum as usize;
    if phentsize < 56 || phnum == 0 {
        return true;
    }

    let mut saw_pt_load = false;
    for idx in 0..phnum {
        let Some(ph_pos) = idx
            .checked_mul(phentsize)
            .and_then(|rel| e_phoff.checked_add(rel))
        else {
            return false;
        };
        let Some(p_type) = read_u32(ph_pos) else {
            return false;
        };
        if p_type == PT_LOAD {
            saw_pt_load = true;
            let Some(p_align) = read_u64(ph_pos + 48) else {
                return false;
            };
            if p_align < PAGE_16KB {
                return false;
            }
        }
    }

    saw_pt_load
}

fn read_so_prefix_for_elf_headers<R: Read>(entry: &mut R) -> Result<Vec<u8>> {
    let mut buf = vec![0u8; 65536];
    let mut filled = 0usize;
    while filled < buf.len() {
        let n = entry.read(&mut buf[filled..])?;
        if n == 0 {
            break;
        }
        filled += n;
    }
    buf.truncate(filled);

    if buf.len() >= 64 && &buf[0..4] == b"\x7FELF" && buf[4] == 2 && matches!(buf[5], 1 | 2) {
        let is_le = buf[5] == 1;
        let phoff = if is_le {
            u64::from_le_bytes(buf[32..40].try_into().unwrap_or([0; 8])) as usize
        } else {
            u64::from_be_bytes(buf[32..40].try_into().unwrap_or([0; 8])) as usize
        };
        let phentsize = if is_le {
            u16::from_le_bytes([buf[54], buf[55]]) as usize
        } else {
            u16::from_be_bytes([buf[54], buf[55]]) as usize
        };
        let phnum = if is_le {
            u16::from_le_bytes([buf[56], buf[57]]) as usize
        } else {
            u16::from_be_bytes([buf[56], buf[57]]) as usize
        };
        if let Some(needed) = phnum
            .checked_mul(phentsize)
            .and_then(|sz| phoff.checked_add(sz))
        {
            if needed > buf.len() && needed <= 16 * 1024 * 1024 {
                let extra_needed = needed - buf.len();
                let mut extra = vec![0u8; extra_needed];
                let mut extra_filled = 0usize;
                while extra_filled < extra_needed {
                    let n = entry.read(&mut extra[extra_filled..])?;
                    if n == 0 {
                        break;
                    }
                    extra_filled += n;
                }
                extra.truncate(extra_filled);
                buf.extend_from_slice(&extra);
            }
        }
    }
    Ok(buf)
}

fn inspect_split_apk_native_libs<R: Read + Seek>(
    reader: R,
    abis: &mut BTreeSet<String>,
) -> Result<(bool, bool)> {
    let mut zip = ZipArchive::new(reader).context("invalid split APK zip")?;
    let mut saw_so = false;
    let mut aligned_16kb = true;
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i)?;
        let name = entry.name().replace('\\', "/");
        if let Some(rest) = name.strip_prefix("lib/") {
            if let Some((abi, file_rest)) = rest.split_once('/') {
                abis.insert(abi.to_string());
                if file_rest.ends_with(".so") {
                    saw_so = true;
                    if abi == "arm64-v8a" || abi == "x86_64" {
                        let prefix = read_so_prefix_for_elf_headers(&mut entry)?;
                        if !check_elf64_16kb_page_alignment(&prefix) {
                            aligned_16kb = false;
                        }
                    }
                }
            }
        }
    }
    Ok((saw_so, aligned_16kb))
}

fn score_split_apk_name(name: &str) -> u8 {
    let lower = name.to_ascii_lowercase();
    if lower == "base.apk" || lower.ends_with("/base.apk") {
        0
    } else if lower.contains("base-") || lower == "base-master.apk" {
        1
    } else if !lower.contains("split") && !lower.contains("config.") {
        2
    } else {
        3
    }
}

fn inspect_bundle_archive<R: Read + Seek>(
    reader: R,
    format_label: &str,
) -> Result<PackageMetadata> {
    let mut outer = ZipArchive::new(reader).context("invalid bundle zip archive")?;
    let mut apk_entries: Vec<(u8, String, Vec<u8>)> = Vec::new();
    let mut obb_files = Vec::new();
    let mut abis = BTreeSet::new();
    let mut bundle_icon_png: Option<Vec<u8>> = None;
    let mut xapk_manifest_json: Option<serde_json::Value> = None;
    let mut total_bytes = 0u64;

    for i in 0..outer.len() {
        let mut entry = outer.by_index(i)?;
        total_bytes += entry.size();
        let name = entry.name().replace('\\', "/");
        let lower = name.to_ascii_lowercase();
        if lower.ends_with(".apk") {
            for known_abi in [
                "arm64_v8a",
                "arm64-v8a",
                "armeabi_v7a",
                "armeabi-v7a",
                "x86_64",
                "x86",
            ] {
                if lower.contains(known_abi) {
                    abis.insert(known_abi.replace('_', "-"));
                }
            }
            let mut buf = Vec::with_capacity(entry.size() as usize);
            entry.read_to_end(&mut buf)?;
            apk_entries.push((score_split_apk_name(&name), name, buf));
        } else if lower.ends_with(".obb") {
            obb_files.push(name);
        } else if (lower == "icon.png" || lower.ends_with("/icon.png"))
            && entry.size() < 4 * 1024 * 1024
        {
            let mut png = Vec::with_capacity(entry.size() as usize);
            if entry.read_to_end(&mut png).is_ok() && validate_png_bytes(&png) {
                bundle_icon_png = Some(png);
            }
        } else if lower.ends_with("manifest.json") || lower.ends_with("info.json") {
            let mut txt = String::new();
            let _ = entry.read_to_string(&mut txt);
            if let Ok(v) = serde_json::from_str::<serde_json::Value>(&txt) {
                xapk_manifest_json = Some(v);
            }
        }
    }

    if apk_entries.is_empty() {
        return Err(anyhow!("bundle contains no installable .apk entries"));
    }

    apk_entries.sort_by(|a, b| a.0.cmp(&b.0).then_with(|| a.1.cmp(&b.1)));
    let split_apk_names: Vec<String> = apk_entries.iter().map(|(_, n, _)| n.clone()).collect();

    let mut parsed_splits: Vec<(bool, PackageMetadata)> = Vec::new();
    let mut saw_any_so = false;
    let mut all_splits_16kb_ok = true;
    let mut split_icons_archive_fallback: Option<Vec<u8>> = None;

    for (_, _, apk_bytes) in apk_entries {
        if let Ok((is_base_split, split_meta)) =
            inspect_single_apk_detailed(Cursor::new(&apk_bytes), format_label)
        {
            if let Some(opt) = split_meta.supports_16kb_pages {
                saw_any_so = true;
                if !opt {
                    all_splits_16kb_ok = false;
                }
            }
            for a in &split_meta.supported_abis {
                abis.insert(a.clone());
            }
            if split_icons_archive_fallback.is_none() && split_meta.icon_png_b64.is_none() {
                if let Ok(mut z) = ZipArchive::new(Cursor::new(&apk_bytes)) {
                    split_icons_archive_fallback = find_best_fallback_png_in_zip(&mut z);
                }
            }
            parsed_splits.push((is_base_split, split_meta));
            continue;
        }
        if let Ok((split_saw_so, split_ok)) =
            inspect_split_apk_native_libs(Cursor::new(&apk_bytes), &mut abis)
        {
            if split_saw_so {
                saw_any_so = true;
            }
            if !split_ok {
                all_splits_16kb_ok = false;
            }
        }
        if split_icons_archive_fallback.is_none() {
            if let Ok(mut z) = ZipArchive::new(Cursor::new(&apk_bytes)) {
                split_icons_archive_fallback = find_best_fallback_png_in_zip(&mut z);
            }
        }
    }

    if parsed_splits.is_empty() {
        return Err(anyhow!("failed to parse base APK inside bundle"));
    }

    // Prefer the true base APK (`<manifest>` without `split="..."`), matching `PackageArchive.cs`
    let base_idx = parsed_splits
        .iter()
        .position(|(is_base, _)| *is_base)
        .unwrap_or(0);
    let mut meta = parsed_splits[base_idx].1.clone();
    let primary_pkg = meta.package_name.clone();

    let mut seen_perms: HashSet<String> = meta.permissions.iter().map(|p| p.name.clone()).collect();
    let mut seen_signers: HashSet<String> = meta
        .signers
        .iter()
        .map(|s| s.sha256_fingerprint.clone())
        .collect();

    for (idx, (_, split_m)) in parsed_splits.into_iter().enumerate() {
        if idx == base_idx {
            continue;
        }
        if !primary_pkg.is_empty()
            && !split_m.package_name.is_empty()
            && split_m.package_name != primary_pkg
        {
            continue;
        }
        if meta.icon_png_b64.is_none() && split_m.icon_png_b64.is_some() {
            meta.icon_png_b64 = split_m.icon_png_b64;
        }
        for p in split_m.permissions {
            if seen_perms.insert(p.name.clone()) {
                meta.permissions.push(p);
            }
        }
        for s in split_m.signers {
            if seen_signers.insert(s.sha256_fingerprint.clone()) {
                meta.signers.push(s);
            }
        }
    }
    meta.permissions.sort_by(|a, b| a.name.cmp(&b.name));
    if meta.sha256_fingerprint.is_none() {
        if let Some(first_sig) = meta.signers.first() {
            meta.sha256_fingerprint = Some(first_sig.sha256_fingerprint.clone());
            meta.signature_sha256 = Some(first_sig.sha256_fingerprint.clone());
            meta.md5_fingerprint = Some(first_sig.md5_fingerprint.clone());
            meta.signer_subject = Some(first_sig.subject_summary.clone());
            meta.signature_scheme = Some(first_sig.scheme.clone());
        }
    }

    meta.split_apk_names = split_apk_names;
    meta.obb_files = obb_files;
    meta.total_uncompressed_bytes = total_bytes;
    meta.supports_16kb_pages = if saw_any_so {
        Some(all_splits_16kb_ok)
    } else {
        None
    };

    for a in abis {
        if !meta.supported_abis.contains(&a) {
            meta.supported_abis.push(a);
        }
    }
    sort_canonical_abis(&mut meta.supported_abis);

    if let Some(png) = bundle_icon_png {
        meta.icon_png_b64 = Some(base64::engine::general_purpose::STANDARD.encode(png));
    } else if meta.icon_png_b64.is_none() {
        if let Some(png) = split_icons_archive_fallback {
            meta.icon_png_b64 = Some(base64::engine::general_purpose::STANDARD.encode(png));
        }
    }

    if let Some(json) = xapk_manifest_json {
        if meta.app_label.as_deref().unwrap_or("").is_empty()
            || meta
                .app_label
                .as_deref()
                .map_or(false, |l| l.starts_with("@0x"))
        {
            if let Some(name) = json
                .get("name")
                .or_else(|| json.get("app_name"))
                .and_then(|v| v.as_str())
                .filter(|s| !s.trim().is_empty())
            {
                meta.app_label = Some(name.to_string());
            }
        }
        if meta.package_name.is_empty() {
            if let Some(pkg) = json
                .get("package_name")
                .or_else(|| json.get("pname"))
                .and_then(|v| v.as_str())
            {
                meta.package_name = pkg.to_string();
            }
        }
        if meta.version_name.is_none() {
            meta.version_name = json
                .get("version_name")
                .and_then(|v| v.as_str())
                .map(String::from);
        }
        if meta.version_code.is_none() {
            meta.version_code = json
                .get("version_code")
                .and_then(|v| {
                    v.as_u64()
                        .or_else(|| v.as_str().and_then(|s| s.parse::<u64>().ok()))
                })
                .map(|n| n as u32);
        }
        if meta.min_sdk.is_none() {
            meta.min_sdk = json
                .get("min_sdk_version")
                .and_then(|v| {
                    v.as_u64()
                        .or_else(|| v.as_str().and_then(|s| s.parse::<u64>().ok()))
                })
                .map(|n| n as u32);
        }
        if meta.target_sdk.is_none() {
            meta.target_sdk = json
                .get("target_sdk_version")
                .and_then(|v| {
                    v.as_u64()
                        .or_else(|| v.as_str().and_then(|s| s.parse::<u64>().ok()))
                })
                .map(|n| n as u32);
        }
    }

    Ok(meta)
}

fn sort_canonical_abis(abis: &mut [String]) {
    let priority = ["arm64-v8a", "armeabi-v7a", "x86_64", "x86"];
    abis.sort_by(|a, b| {
        let pa = priority
            .iter()
            .position(|&x| x == a.as_str())
            .unwrap_or(usize::MAX);
        let pb = priority
            .iter()
            .position(|&x| x == b.as_str())
            .unwrap_or(usize::MAX);
        pa.cmp(&pb).then_with(|| a.cmp(b))
    });
}

// ==================== Pure Safe Rust RFC 1321 MD5 & SHA-256 Fingerprints ====================

/// Pure safe Rust RFC 1321 MD5 digest (used solely for APK signer certificate fingerprint display,
/// matching `OpenMeld` package signer MD5 fingerprint formatting with zero extra crate deps).
pub fn md5_digest(data: &[u8]) -> [u8; 16] {
    const S: [u32; 64] = [
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 5, 9, 14, 20, 5, 9, 14, 20,
        5, 9, 14, 20, 5, 9, 14, 20, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
    ];
    const K: [u32; 64] = [
        0xd76aa478, 0xe8c7b756, 0x242070db, 0xc1bdceee, 0xf57c0faf, 0x4787c62a, 0xa8304613,
        0xfd469501, 0x698098d8, 0x8b44f7af, 0xffff5bb1, 0x895cd7be, 0x6b901122, 0xfd987193,
        0xa679438e, 0x49b40821, 0xf61e2562, 0xc040b340, 0x265e5a51, 0xe9b6c7aa, 0xd62f105d,
        0x02441453, 0xd8a1e681, 0xe7d3fbc8, 0x21e1cde6, 0xc33707d6, 0xf4d50d87, 0x455a14ed,
        0xa9e3e905, 0xfcefa3f8, 0x676f02d9, 0x8d2a4c8a, 0xfffa3942, 0x8771f681, 0x6d9d6122,
        0xfde5380c, 0xa4beea44, 0x4bdecfa9, 0xf6bb4b60, 0xbebfbc70, 0x289b7ec6, 0xeaa127fa,
        0xd4ef3085, 0x04881d05, 0xd9d4d039, 0xe6db99e5, 0x1fa27cf8, 0xc4ac5665, 0xf4292244,
        0x432aff97, 0xab9423a7, 0xfc93a039, 0x655b59c3, 0x8f0ccc92, 0xffeff47d, 0x85845dd1,
        0x6fa87e4f, 0xfe2ce6e0, 0xa3014314, 0x4e0811a1, 0xf7537e82, 0xbd3af235, 0x2ad7d2bb,
        0xeb86d391,
    ];

    let mut a0: u32 = 0x67452301;
    let mut b0: u32 = 0xefcdab89;
    let mut c0: u32 = 0x98badcfe;
    let mut d0: u32 = 0x10325476;

    let bit_len = (data.len() as u64).wrapping_mul(8);
    let mut msg = Vec::with_capacity(data.len() + 72);
    msg.extend_from_slice(data);
    msg.push(0x80);
    while (msg.len() % 64) != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_le_bytes());

    for chunk in msg.chunks_exact(64) {
        let mut m = [0u32; 16];
        for (i, word) in m.iter_mut().enumerate() {
            let o = i * 4;
            *word = u32::from_le_bytes([chunk[o], chunk[o + 1], chunk[o + 2], chunk[o + 3]]);
        }

        let (mut a, mut b, mut c, mut d) = (a0, b0, c0, d0);
        for i in 0..64 {
            let (f, g) = match i {
                0..=15 => ((b & c) | ((!b) & d), i),
                16..=31 => ((d & b) | ((!d) & c), (5 * i + 1) % 16),
                32..=47 => (b ^ c ^ d, (3 * i + 5) % 16),
                _ => (c ^ (b | (!d)), (7 * i) % 16),
            };
            let temp = d;
            d = c;
            c = b;
            let sum = a.wrapping_add(f).wrapping_add(K[i]).wrapping_add(m[g]);
            b = b.wrapping_add(sum.rotate_left(S[i]));
            a = temp;
        }
        a0 = a0.wrapping_add(a);
        b0 = b0.wrapping_add(b);
        c0 = c0.wrapping_add(c);
        d0 = d0.wrapping_add(d);
    }

    let mut out = [0u8; 16];
    out[0..4].copy_from_slice(&a0.to_le_bytes());
    out[4..8].copy_from_slice(&b0.to_le_bytes());
    out[8..12].copy_from_slice(&c0.to_le_bytes());
    out[12..16].copy_from_slice(&d0.to_le_bytes());
    out
}

fn format_colon_hex(bytes: &[u8]) -> String {
    bytes
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<Vec<_>>()
        .join(":")
}

fn format_sha256_colon_hex(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    format_colon_hex(&digest)
}

fn format_md5_colon_hex(bytes: &[u8]) -> String {
    let digest = md5_digest(bytes);
    format_colon_hex(&digest)
}

// ==================== ASN.1 DER/BER X.509 & PKCS#7 Certificate Inspector ====================

fn asn1_read_tlv(data: &[u8], pos: usize) -> Option<(u8, usize, usize, usize)> {
    let tag = *data.get(pos)?;
    let mut cur = pos + 1;
    let first_len = *data.get(cur)?;
    cur += 1;

    if first_len == 0x80 {
        // Indefinite BER length: scan for EOC (0x00, 0x00)
        let content_start = cur;
        let mut scan = cur;
        while scan + 1 < data.len() {
            if data[scan] == 0 && data[scan + 1] == 0 {
                return Some((tag, content_start, scan - content_start, scan + 2));
            }
            if let Some((_, _, _, next)) = asn1_read_tlv(data, scan) {
                if next > scan {
                    scan = next;
                    continue;
                }
            }
            break;
        }
        return None;
    }

    let content_len = if (first_len & 0x80) == 0 {
        first_len as usize
    } else {
        let num_octets = (first_len & 0x7F) as usize;
        if num_octets == 0 || num_octets > 4 || cur + num_octets > data.len() {
            return None;
        }
        let mut acc = 0usize;
        for i in 0..num_octets {
            acc = (acc << 8) | (data[cur + i] as usize);
        }
        cur += num_octets;
        acc
    };

    let next_pos = cur.checked_add(content_len)?;
    if next_pos > data.len() {
        return None;
    }
    Some((tag, cur, content_len, next_pos))
}

/// Extracts raw X.509 DER `Certificate` slices from a PKCS#7 / CMS `SignedData` blob (`META-INF/*.RSA` / `.DSA` / `.EC`).
pub fn extract_pkcs7_certificates_der(pkcs7_bytes: &[u8]) -> Vec<Vec<u8>> {
    let mut certs = Vec::new();
    let Some((tag0, c0, l0, _)) = asn1_read_tlv(pkcs7_bytes, 0) else {
        return certs;
    };
    if tag0 != 0x30 {
        return certs;
    }
    let content_info = &pkcs7_bytes[c0..c0 + l0];
    // ContentInfo ::= SEQUENCE { contentType OID, content [0] EXPLICIT SignedData }
    let Some((oid_tag, _, _, after_oid)) = asn1_read_tlv(content_info, 0) else {
        return certs;
    };
    if oid_tag != 0x06 {
        // Might already be a raw X.509 Certificate (version [0] or INTEGER serialNumber)
        certs.push(pkcs7_bytes.to_vec());
        return certs;
    }
    let Some((ctx0_tag, ctx0_start, ctx0_len, _)) = asn1_read_tlv(content_info, after_oid) else {
        return certs;
    };
    if (ctx0_tag & 0xE0) != 0xA0 {
        return certs;
    }
    let exp0 = &content_info[ctx0_start..ctx0_start + ctx0_len];
    let Some((sd_tag, sd_start, sd_len, _)) = asn1_read_tlv(exp0, 0) else {
        return certs;
    };
    if sd_tag != 0x30 {
        return certs;
    }
    let signed_data = &exp0[sd_start..sd_start + sd_len];
    // SignedData ::= SEQUENCE { version INTEGER, digestAlgorithms SET, encapContentInfo SEQUENCE, certificates [0] IMPLICIT OPTIONAL, ... }
    let mut pos = 0usize;
    for _ in 0..3 {
        let Some((_, _, _, next)) = asn1_read_tlv(signed_data, pos) else {
            return certs;
        };
        pos = next;
    }
    while pos < signed_data.len() {
        let Some((tag, c_start, c_len, next)) = asn1_read_tlv(signed_data, pos) else {
            break;
        };
        if tag == 0xA0 {
            let cert_set = &signed_data[c_start..c_start + c_len];
            let mut cpos = 0usize;
            while cpos < cert_set.len() {
                let Some((ctag, _, _, cnext)) = asn1_read_tlv(cert_set, cpos) else {
                    break;
                };
                if ctag == 0x30 {
                    certs.push(cert_set[cpos..cnext].to_vec());
                }
                cpos = cnext;
            }
            break;
        }
        pos = next;
    }
    certs
}

/// Parses the X.509 Certificate Subject Distinguished Name (`CN`, `OU`, `O`, `L`, `ST`, `C`) into a human-readable summary.
pub fn parse_x509_subject_summary(cert_der: &[u8]) -> String {
    let inner = || -> Option<String> {
        let (t0, c0, l0, _) = asn1_read_tlv(cert_der, 0)?;
        if t0 != 0x30 {
            return None;
        }
        let cert_seq = &cert_der[c0..c0 + l0];
        let (t_tbs, c_tbs, l_tbs, _) = asn1_read_tlv(cert_seq, 0)?;
        if t_tbs != 0x30 {
            return None;
        }
        let tbs = &cert_seq[c_tbs..c_tbs + l_tbs];

        // TBSCertificate: optional [0] version, serialNumber, signature, issuer, validity, subject
        let mut pos = 0usize;
        let (first_tag, _, _, after_first) = asn1_read_tlv(tbs, pos)?;
        if first_tag == 0xA0 {
            pos = after_first;
        }
        // Skip serialNumber (0), signature (1), issuer (2), validity (3) -> land on subject (4)
        for _ in 0..4 {
            let (_, _, _, next) = asn1_read_tlv(tbs, pos)?;
            pos = next;
        }
        let (subj_tag, subj_start, subj_len, _) = asn1_read_tlv(tbs, pos)?;
        if subj_tag != 0x30 {
            return None;
        }
        let subject_bytes = &tbs[subj_start..subj_start + subj_len];

        let mut parts = Vec::new();
        let mut cn_only: Option<String> = None;
        let mut rdn_pos = 0usize;
        while rdn_pos < subject_bytes.len() {
            let (set_tag, set_start, set_len, next_rdn) = asn1_read_tlv(subject_bytes, rdn_pos)?;
            rdn_pos = next_rdn;
            if set_tag != 0x31 {
                continue;
            }
            let rdn_set = &subject_bytes[set_start..set_start + set_len];
            let mut ava_pos = 0usize;
            while ava_pos < rdn_set.len() {
                let Some((ava_tag, ava_start, ava_len, next_ava)) = asn1_read_tlv(rdn_set, ava_pos)
                else {
                    break;
                };
                ava_pos = next_ava;
                if ava_tag != 0x30 {
                    continue;
                }
                let ava = &rdn_set[ava_start..ava_start + ava_len];
                let Some((oid_tag, oid_start, oid_len, val_pos)) = asn1_read_tlv(ava, 0) else {
                    continue;
                };
                if oid_tag != 0x06 {
                    continue;
                }
                let oid = &ava[oid_start..oid_start + oid_len];
                let Some((val_tag, val_start, val_len, _)) = asn1_read_tlv(ava, val_pos) else {
                    continue;
                };
                let raw_val = &ava[val_start..val_start + val_len];
                let val_str = if val_tag == 0x1E {
                    // BMPString (UTF-16BE)
                    let u16s: Vec<u16> = raw_val
                        .chunks_exact(2)
                        .map(|b| u16::from_be_bytes([b[0], b[1]]))
                        .collect();
                    String::from_utf16_lossy(&u16s)
                } else if val_tag == 0x1C {
                    // UniversalString (UTF-32BE)
                    raw_val
                        .chunks_exact(4)
                        .filter_map(|b| char::from_u32(u32::from_be_bytes([b[0], b[1], b[2], b[3]])))
                        .collect()
                } else {
                    String::from_utf8_lossy(raw_val).into_owned()
                };
                let val_trimmed = val_str.trim();
                if val_trimmed.is_empty() {
                    continue;
                }

                // Standard X.520 attribute OIDs: 2.5.4.x -> [0x55, 0x04, x]
                let attr_label = match oid {
                    [0x55, 0x04, 0x03] => {
                        if cn_only.is_none() {
                            cn_only = Some(val_trimmed.to_string());
                        }
                        Some("CN")
                    }
                    [0x55, 0x04, 0x0B] => Some("OU"),
                    [0x55, 0x04, 0x0A] => Some("O"),
                    [0x55, 0x04, 0x07] => Some("L"),
                    [0x55, 0x04, 0x08] => Some("ST"),
                    [0x55, 0x04, 0x06] => Some("C"),
                    _ => None,
                };
                if let Some(lbl) = attr_label {
                    parts.push(format!("{lbl}={val_trimmed}"));
                }
            }
        }

        if !parts.is_empty() {
            Some(parts.join(", "))
        } else {
            cn_only
        }
    };

    inner().unwrap_or_else(|| "Android Package Signer".to_string())
}

fn build_signer_from_cert_der(scheme: &str, cert_der: &[u8]) -> PackageSignerInfo {
    PackageSignerInfo {
        scheme: scheme.to_string(),
        subject_summary: parse_x509_subject_summary(cert_der),
        sha256_fingerprint: format_sha256_colon_hex(cert_der),
        md5_fingerprint: format_md5_colon_hex(cert_der),
    }
}

fn read_len_prefixed_slice(data: &[u8], offset: &mut usize) -> Option<Vec<u8>> {
    let len = read_u32_le(data, *offset)? as usize;
    *offset = offset.checked_add(4)?;
    let end = offset.checked_add(len)?;
    let slice = data.get(*offset..end)?;
    *offset = end;
    Some(slice.to_vec())
}

/// Extracts X.509 signers (Subject DN, SHA-256, MD5, and scheme label) from APK Signature Scheme v2 / v3 / v3.1
/// (`"APK Sig Block 42"`) if present before the ZIP Central Directory.
fn extract_v2_v3_signers<R: Read + Seek>(mut reader: R) -> Vec<PackageSignerInfo> {
    let mut out = Vec::new();
    let Some(file_len) = reader.seek(SeekFrom::End(0)).ok() else {
        return out;
    };
    if file_len < 54 {
        return out;
    }
    let tail_len = file_len.min(65557) as usize;
    let tail_start = file_len - (tail_len as u64);
    if reader.seek(SeekFrom::Start(tail_start)).is_err() {
        return out;
    }
    let mut tail = vec![0u8; tail_len];
    if reader.read_exact(&mut tail).is_err() {
        return out;
    }

    let mut cd_offset_u64 = None;
    for i in (0..=tail.len().saturating_sub(22)).rev() {
        if read_u32_le(&tail, i) == Some(0x0605_4B50) {
            let comment_len = read_u16_le(&tail, i + 20).unwrap_or(0) as usize;
            if i + 22 + comment_len == tail.len() {
                cd_offset_u64 = read_u32_le(&tail, i + 16).map(|v| v as u64);
                break;
            }
        }
    }
    let Some(cd_offset) = cd_offset_u64 else {
        return out;
    };
    if cd_offset < 32 || cd_offset > file_len {
        return out;
    }

    if reader.seek(SeekFrom::Start(cd_offset - 24)).is_err() {
        return out;
    }
    let mut footer = [0u8; 24];
    if reader.read_exact(&mut footer).is_err() || &footer[8..24] != b"APK Sig Block 42" {
        return out;
    }
    let Ok(footer_sz_bytes) = footer[0..8].try_into() else {
        return out;
    };
    let block_size = u64::from_le_bytes(footer_sz_bytes);
    if !(24..=16 * 1024 * 1024).contains(&block_size) || cd_offset < block_size + 8 {
        return out;
    }
    let block_start = cd_offset - block_size - 8;
    if reader.seek(SeekFrom::Start(block_start)).is_err() {
        return out;
    }
    let total_read = (block_size as usize) + 8;
    let mut block = vec![0u8; total_read];
    if reader.read_exact(&mut block).is_err() {
        return out;
    }
    let Ok(head_sz_bytes) = block[0..8].try_into() else {
        return out;
    };
    if u64::from_le_bytes(head_sz_bytes) != block_size {
        return out;
    }

    let pairs_end = block.len().saturating_sub(24);
    let mut pos = 8usize;
    let mut seen_sha = HashSet::new();

    // Collect scheme blocks, prioritizing highest scheme (v3.1 > v3 > v2)
    let mut scheme_blocks: Vec<(u8, &'static str, &[u8])> = Vec::new();
    while pos + 12 <= pairs_end {
        let Ok(plen_bytes) = block[pos..pos + 8].try_into() else {
            break;
        };
        let pair_len = u64::from_le_bytes(plen_bytes) as usize;
        pos += 8;
        if pair_len < 4 || pos + pair_len > pairs_end {
            break;
        }
        if let Some(scheme_id) = read_u32_le(&block, pos) {
            let tag = match scheme_id {
                0x1B93_AD61 => Some((0u8, "v3.1")),
                0xF053_68C0 => Some((1u8, "v3")),
                0x7109_871A => Some((2u8, "v2")),
                _ => None,
            };
            if let Some((prio, label)) = tag {
                scheme_blocks.push((prio, label, &block[pos + 4..pos + pair_len]));
            }
        }
        pos += pair_len;
    }

    scheme_blocks.sort_by_key(|(prio, _, _)| *prio);
    for (_, scheme_label, value) in scheme_blocks {
        let mut v_off = 0usize;
        if let Some(signers) = read_len_prefixed_slice(value, &mut v_off) {
            let mut s_off = 0usize;
            while s_off < signers.len() {
                let Some(signer) = read_len_prefixed_slice(&signers, &mut s_off) else {
                    break;
                };
                let mut fs_off = 0usize;
                let Some(signed_data) = read_len_prefixed_slice(&signer, &mut fs_off) else {
                    continue;
                };
                let mut sd_off = 0usize;
                // Skip digests sequence, then read certificates sequence
                if read_len_prefixed_slice(&signed_data, &mut sd_off).is_none() {
                    continue;
                }
                let Some(certs) = read_len_prefixed_slice(&signed_data, &mut sd_off) else {
                    continue;
                };
                let mut c_off = 0usize;
                while c_off < certs.len() {
                    let Some(cert_der) = read_len_prefixed_slice(&certs, &mut c_off) else {
                        break;
                    };
                    if !cert_der.is_empty() {
                        let info = build_signer_from_cert_der(scheme_label, &cert_der);
                        if seen_sha.insert(info.sha256_fingerprint.clone()) {
                            out.push(info);
                        }
                    }
                }
            }
        }
    }

    out
}

// ==================== PNG Validation, Adaptive/Vector Icon Rendering & Resources.arsc ====================

fn png_crc32(data: &[u8]) -> u32 {
    let mut crc = 0xFFFF_FFFFu32;
    for &b in data {
        crc ^= b as u32;
        for _ in 0..8 {
            let mask = if (crc & 1) != 0 { 0xEDB8_8320 } else { 0 };
            crc = (crc >> 1) ^ mask;
        }
    }
    !crc
}

/// Validates PNG signature, `IHDR` header, per-chunk CRC-32 integrity, non-empty `IDAT`, and `IEND`
/// (matching decompiled `PackageIcon.Png` 1:1).
fn validate_png_bytes(bytes: &[u8]) -> bool {
    const PNG_SIG: &[u8; 8] = &[137, 80, 78, 71, 13, 10, 26, 10];
    if bytes.len() < 33 || &bytes[0..8] != PNG_SIG || &bytes[12..16] != b"IHDR" {
        return false;
    }
    let mut saw_idat = false;
    let mut pos = 8usize;
    while pos + 12 <= bytes.len() {
        let len = u32::from_be_bytes([bytes[pos], bytes[pos + 1], bytes[pos + 2], bytes[pos + 3]])
            as usize;
        let Some(chunk_data_end) = pos.checked_add(8).and_then(|p| p.checked_add(len)) else {
            return false;
        };
        let Some(chunk_end) = chunk_data_end.checked_add(4) else {
            return false;
        };
        if chunk_end > bytes.len() {
            return false;
        }
        let type_and_data = &bytes[pos + 4..chunk_data_end];
        let expected_crc = u32::from_be_bytes([
            bytes[chunk_data_end],
            bytes[chunk_data_end + 1],
            bytes[chunk_data_end + 2],
            bytes[chunk_data_end + 3],
        ]);
        if png_crc32(type_and_data) != expected_crc {
            return false;
        }
        let ctype = &type_and_data[0..4];
        if ctype == b"IDAT" && len > 0 {
            saw_idat = true;
        }
        if ctype == b"IEND" {
            return saw_idat && len == 0;
        }
        pos = chunk_end;
    }
    false
}

fn encode_rgba_png(width: u32, height: u32, rgba: &[u8]) -> Vec<u8> {
    let w = width as usize;
    let h = height as usize;
    if rgba.len() != w * h * 4 {
        return Vec::new();
    }

    // Raw PNG scanlines: filter_byte(0) + w * 4 RGBA bytes
    let mut raw = Vec::with_capacity(h * (1 + w * 4));
    for y in 0..h {
        raw.push(0);
        let row_start = y * w * 4;
        raw.extend_from_slice(&rgba[row_start..row_start + w * 4]);
    }

    // Valid zlib stream using uncompressed DEFLATE stored blocks (zero external crate needed!)
    let mut zlib = Vec::with_capacity(raw.len() + 64);
    zlib.push(0x78);
    zlib.push(0x01);

    let chunks: Vec<&[u8]> = if raw.is_empty() {
        vec![&[]]
    } else {
        raw.chunks(65535).collect()
    };
    for (idx, chunk) in chunks.iter().enumerate() {
        let is_last = idx + 1 == chunks.len();
        zlib.push(if is_last { 0x01 } else { 0x00 });
        let len = chunk.len() as u16;
        let nlen = !len;
        zlib.extend_from_slice(&len.to_le_bytes());
        zlib.extend_from_slice(&nlen.to_le_bytes());
        zlib.extend_from_slice(chunk);
    }

    // Adler-32 checksum (Big-Endian)
    let mut s1: u32 = 1;
    let mut s2: u32 = 0;
    for &b in &raw {
        s1 = (s1 + (b as u32)) % 65521;
        s2 = (s2 + s1) % 65521;
    }
    let adler = (s2 << 16) | s1;
    zlib.extend_from_slice(&adler.to_be_bytes());

    let mut out = Vec::with_capacity(zlib.len() + 64);
    out.extend_from_slice(&[137, 80, 78, 71, 13, 10, 26, 10]);

    let write_chunk = |out: &mut Vec<u8>, chunk_type: &[u8; 4], payload: &[u8]| {
        out.extend_from_slice(&(payload.len() as u32).to_be_bytes());
        let crc_start = out.len();
        out.extend_from_slice(chunk_type);
        out.extend_from_slice(payload);
        let crc = png_crc32(&out[crc_start..]);
        out.extend_from_slice(&crc.to_be_bytes());
    };

    let mut ihdr = [0u8; 13];
    ihdr[0..4].copy_from_slice(&width.to_be_bytes());
    ihdr[4..8].copy_from_slice(&height.to_be_bytes());
    ihdr[8] = 8; // 8-bit depth
    ihdr[9] = 6; // RGBA color type
    write_chunk(&mut out, b"IHDR", &ihdr);
    write_chunk(&mut out, b"IDAT", &zlib);
    write_chunk(&mut out, b"IEND", &[]);
    out
}

const ICON_RASTER_DIM: usize = 128;

fn render_solid_color_rgba(argb: u32) -> Vec<u8> {
    let a = ((argb >> 24) & 0xFF) as u8;
    let r = ((argb >> 16) & 0xFF) as u8;
    let g = ((argb >> 8) & 0xFF) as u8;
    let b = (argb & 0xFF) as u8;
    let eff_a = if a == 0 && argb != 0 { 0xFF } else { a };
    let mut pixels = vec![0u8; ICON_RASTER_DIM * ICON_RASTER_DIM * 4];
    for px in pixels.chunks_exact_mut(4) {
        px[0] = r;
        px[1] = g;
        px[2] = b;
        px[3] = eff_a;
    }
    pixels
}

#[allow(dead_code)]
fn render_solid_color_icon_png(argb: u32) -> Vec<u8> {
    let pixels = render_solid_color_rgba(argb);
    encode_rgba_png(ICON_RASTER_DIM as u32, ICON_RASTER_DIM as u32, &pixels)
}

#[inline]
fn blend_argb_over_rgba(dst: &mut [u8], offset: usize, argb: u32) {
    let sa = ((argb >> 24) & 0xFF) as u32;
    if sa == 0 {
        return;
    }
    let sr = ((argb >> 16) & 0xFF) as u32;
    let sg = ((argb >> 8) & 0xFF) as u32;
    let sb = (argb & 0xFF) as u32;
    if sa == 255 {
        dst[offset] = sr as u8;
        dst[offset + 1] = sg as u8;
        dst[offset + 2] = sb as u8;
        dst[offset + 3] = 255;
        return;
    }
    let da = dst[offset + 3] as u32;
    let out_a = sa + da * (255 - sa) / 255;
    if out_a != 0 {
        dst[offset] = ((sr * sa + (dst[offset] as u32) * da * (255 - sa) / 255) / out_a) as u8;
        dst[offset + 1] =
            ((sg * sa + (dst[offset + 1] as u32) * da * (255 - sa) / 255) / out_a) as u8;
        dst[offset + 2] =
            ((sb * sa + (dst[offset + 2] as u32) * da * (255 - sa) / 255) / out_a) as u8;
        dst[offset + 3] = out_a as u8;
    }
}

fn composite_rgba_over(dst_bg: &mut [u8], src_fg: &[u8]) {
    let n = dst_bg.len().min(src_fg.len()) & !3usize;
    for off in (0..n).step_by(4) {
        let a = src_fg[off + 3] as u32;
        if a == 0 {
            continue;
        }
        let argb = (a << 24)
            | ((src_fg[off] as u32) << 16)
            | ((src_fg[off + 1] as u32) << 8)
            | (src_fg[off + 2] as u32);
        blend_argb_over_rgba(dst_bg, off, argb);
    }
}

#[derive(Debug, Clone, Copy)]
enum SvgToken {
    Cmd(char),
    Num(f32),
}

/// Tokenizes SVG/Android `<vector>` `pathData` strings matching decompiled `PackageIcon.Tokens()`
/// (`[a-zA-Z]|[-+]?(?:\d*\.\d+|\d+\.?\d*)(?:[eE][-+]?\d+)?`).
fn tokenize_svg_path(path: &str) -> Vec<SvgToken> {
    let bytes = path.as_bytes();
    let mut out = Vec::new();
    let mut i = 0usize;
    while i < bytes.len() {
        let b = bytes[i];
        if b.is_ascii_alphabetic() {
            out.push(SvgToken::Cmd(b as char));
            i += 1;
            continue;
        }
        if b == b'+' || b == b'-' || b == b'.' || b.is_ascii_digit() {
            let start = i;
            if b == b'+' || b == b'-' {
                i += 1;
            }
            let mut saw_digit = false;
            while i < bytes.len() && bytes[i].is_ascii_digit() {
                saw_digit = true;
                i += 1;
            }
            if i < bytes.len() && bytes[i] == b'.' {
                i += 1;
                while i < bytes.len() && bytes[i].is_ascii_digit() {
                    saw_digit = true;
                    i += 1;
                }
            }
            if !saw_digit {
                i = start + 1;
                continue;
            }
            if i < bytes.len() && (bytes[i] == b'e' || bytes[i] == b'E') {
                let exp_pos = i;
                i += 1;
                if i < bytes.len() && (bytes[i] == b'+' || bytes[i] == b'-') {
                    i += 1;
                }
                let exp_digits_start = i;
                while i < bytes.len() && bytes[i].is_ascii_digit() {
                    i += 1;
                }
                if i == exp_digits_start {
                    i = exp_pos;
                }
            }
            if let Ok(val) = path[start..i].parse::<f32>() {
                if val.is_finite() {
                    out.push(SvgToken::Num(val));
                }
            }
            continue;
        }
        i += 1;
    }
    out
}

#[allow(clippy::too_many_arguments)]
fn tessellate_svg_arc(
    pts: &mut Vec<(f32, f32)>,
    x0: f32,
    y0: f32,
    mut rx: f32,
    mut ry: f32,
    x_axis_rot_deg: f32,
    large_arc: bool,
    sweep: bool,
    x: f32,
    y: f32,
) {
    rx = rx.abs();
    ry = ry.abs();
    if rx < 1e-5 || ry < 1e-5 || ((x - x0).abs() < 1e-5 && (y - y0).abs() < 1e-5) {
        pts.push((x, y));
        return;
    }
    let phi = x_axis_rot_deg.to_radians();
    let (sin_phi, cos_phi) = phi.sin_cos();
    let dx2 = (x0 - x) * 0.5;
    let dy2 = (y0 - y) * 0.5;
    let x1p = cos_phi * dx2 + sin_phi * dy2;
    let y1p = -sin_phi * dx2 + cos_phi * dy2;

    let rx_sq = rx * rx;
    let ry_sq = ry * ry;
    let x1p_sq = x1p * x1p;
    let y1p_sq = y1p * y1p;
    let lambda = x1p_sq / rx_sq + y1p_sq / ry_sq;
    if lambda > 1.0 {
        let s = lambda.sqrt();
        rx *= s;
        ry *= s;
    }
    let rx_sq = rx * rx;
    let ry_sq = ry * ry;
    let num = (rx_sq * ry_sq - rx_sq * y1p_sq - ry_sq * x1p_sq).max(0.0);
    let den = (rx_sq * y1p_sq + ry_sq * x1p_sq).max(1e-12);
    let sign = if large_arc == sweep { -1.0 } else { 1.0 };
    let coef = sign * (num / den).sqrt();
    let cxp = coef * (rx * y1p / ry);
    let cyp = coef * (-ry * x1p / rx);

    let cx = cos_phi * cxp - sin_phi * cyp + (x0 + x) * 0.5;
    let cy = sin_phi * cxp + cos_phi * cyp + (y0 + y) * 0.5;

    let vec_angle = |ux: f32, uy: f32, vx: f32, vy: f32| -> f32 {
        let dot = ux * vx + uy * vy;
        let det = ux * vy - uy * vx;
        det.atan2(dot)
    };
    let ux = (x1p - cxp) / rx;
    let uy = (y1p - cyp) / ry;
    let vx = (-x1p - cxp) / rx;
    let vy = (-y1p - cyp) / ry;
    let theta1 = vec_angle(1.0, 0.0, ux, uy);
    let mut dtheta = vec_angle(ux, uy, vx, vy);
    if !sweep && dtheta > 0.0 {
        dtheta -= std::f32::consts::TAU;
    } else if sweep && dtheta < 0.0 {
        dtheta += std::f32::consts::TAU;
    }

    let steps = 20usize;
    for step in 1..=steps {
        let angle = theta1 + dtheta * (step as f32 / steps as f32);
        let (sa, ca) = angle.sin_cos();
        let px = cos_phi * rx * ca - sin_phi * ry * sa + cx;
        let py = sin_phi * rx * ca + cos_phi * ry * sa + cy;
        if px.is_finite() && py.is_finite() {
            pts.push((px, py));
        }
    }
}

fn parse_svg_subpaths(path: &str) -> Vec<Vec<(f32, f32)>> {
    let tokens = tokenize_svg_path(path);
    let mut subpaths: Vec<Vec<(f32, f32)>> = Vec::new();
    let mut cur_pts: Vec<(f32, f32)> = Vec::new();
    let (mut cx, mut cy) = (0.0f32, 0.0f32);
    let (mut sx, mut sy) = (0.0f32, 0.0f32);
    let mut prev_cubic_ctrl: Option<(f32, f32)> = None;
    let mut prev_quad_ctrl: Option<(f32, f32)> = None;
    let mut cmd = ' ';
    let mut idx = 0usize;

    let next_num = |idx: &mut usize| -> Option<f32> {
        match tokens.get(*idx) {
            Some(SvgToken::Num(v)) => {
                *idx += 1;
                Some(*v)
            }
            _ => None,
        }
    };

    while idx < tokens.len() {
        if let SvgToken::Cmd(c) = tokens[idx] {
            cmd = c;
            idx += 1;
        }
        let rel = cmd.is_ascii_lowercase();
        let upper = cmd.to_ascii_uppercase();
        if upper == 'Z' {
            if !cur_pts.is_empty() {
                cur_pts.push((sx, sy));
            }
            cx = sx;
            cy = sy;
            cmd = ' ';
            prev_cubic_ctrl = None;
            prev_quad_ctrl = None;
            continue;
        }

        let ox = if rel { cx } else { 0.0 };
        let oy = if rel { cy } else { 0.0 };

        match upper {
            'M' => {
                let (Some(x), Some(y)) = (next_num(&mut idx), next_num(&mut idx)) else {
                    break;
                };
                if !cur_pts.is_empty() {
                    subpaths.push(std::mem::take(&mut cur_pts));
                }
                cx = ox + x;
                cy = oy + y;
                sx = cx;
                sy = cy;
                cur_pts.push((cx, cy));
                cmd = if rel { 'l' } else { 'L' };
                prev_cubic_ctrl = None;
                prev_quad_ctrl = None;
            }
            'L' => {
                let (Some(x), Some(y)) = (next_num(&mut idx), next_num(&mut idx)) else {
                    break;
                };
                cx = ox + x;
                cy = oy + y;
                cur_pts.push((cx, cy));
                prev_cubic_ctrl = None;
                prev_quad_ctrl = None;
            }
            'H' => {
                let Some(x) = next_num(&mut idx) else {
                    break;
                };
                cx = ox + x;
                cur_pts.push((cx, cy));
                prev_cubic_ctrl = None;
                prev_quad_ctrl = None;
            }
            'V' => {
                let Some(y) = next_num(&mut idx) else {
                    break;
                };
                cy = oy + y;
                cur_pts.push((cx, cy));
                prev_cubic_ctrl = None;
                prev_quad_ctrl = None;
            }
            'C' | 'S' => {
                let (c1x, c1y) = if upper == 'C' {
                    let (Some(x1), Some(y1)) = (next_num(&mut idx), next_num(&mut idx)) else {
                        break;
                    };
                    (ox + x1, oy + y1)
                } else if let Some((px, py)) = prev_cubic_ctrl {
                    (2.0 * cx - px, 2.0 * cy - py)
                } else {
                    (cx, cy)
                };
                let (Some(x2), Some(y2), Some(x), Some(y)) = (
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                ) else {
                    break;
                };
                let (c2x, c2y) = (ox + x2, oy + y2);
                let (ex, ey) = (ox + x, oy + y);
                let (p0x, p0y) = (cx, cy);
                for s in 1..=24 {
                    let t = s as f32 / 24.0;
                    let mt = 1.0 - t;
                    let bx = mt * mt * mt * p0x
                        + 3.0 * mt * mt * t * c1x
                        + 3.0 * mt * t * t * c2x
                        + t * t * t * ex;
                    let by = mt * mt * mt * p0y
                        + 3.0 * mt * mt * t * c1y
                        + 3.0 * mt * t * t * c2y
                        + t * t * t * ey;
                    cur_pts.push((bx, by));
                }
                cx = ex;
                cy = ey;
                prev_cubic_ctrl = Some((c2x, c2y));
                prev_quad_ctrl = None;
            }
            'Q' | 'T' => {
                let (qx, qy) = if upper == 'Q' {
                    let (Some(x1), Some(y1)) = (next_num(&mut idx), next_num(&mut idx)) else {
                        break;
                    };
                    (ox + x1, oy + y1)
                } else if let Some((px, py)) = prev_quad_ctrl {
                    (2.0 * cx - px, 2.0 * cy - py)
                } else {
                    (cx, cy)
                };
                let (Some(x), Some(y)) = (next_num(&mut idx), next_num(&mut idx)) else {
                    break;
                };
                let (ex, ey) = (ox + x, oy + y);
                let (p0x, p0y) = (cx, cy);
                for s in 1..=24 {
                    let t = s as f32 / 24.0;
                    let mt = 1.0 - t;
                    let bx = mt * mt * p0x + 2.0 * mt * t * qx + t * t * ex;
                    let by = mt * mt * p0y + 2.0 * mt * t * qy + t * t * ey;
                    cur_pts.push((bx, by));
                }
                cx = ex;
                cy = ey;
                prev_quad_ctrl = Some((qx, qy));
                prev_cubic_ctrl = None;
            }
            'A' => {
                let (
                    Some(rx),
                    Some(ry),
                    Some(rot),
                    Some(large_f),
                    Some(sweep_f),
                    Some(x),
                    Some(y),
                ) = (
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                    next_num(&mut idx),
                )
                else {
                    break;
                };
                let (ex, ey) = (ox + x, oy + y);
                tessellate_svg_arc(
                    &mut cur_pts,
                    cx,
                    cy,
                    rx,
                    ry,
                    rot,
                    large_f != 0.0,
                    sweep_f != 0.0,
                    ex,
                    ey,
                );
                cx = ex;
                cy = ey;
                prev_cubic_ctrl = None;
                prev_quad_ctrl = None;
            }
            _ => {
                idx += 1;
            }
        }
    }
    if !cur_pts.is_empty() {
        subpaths.push(cur_pts);
    }
    subpaths
}

/// Rasterizes an Android `<vector>` drawable (`<path android:pathData="..." android:fillColor="..."/>`)
/// onto a `128x128` RGBA buffer using non-zero winding / even-odd scanline fill (matching `PackageIcon.Vector`).
fn rasterize_vector_drawable_rgba(
    nodes: &[AndroidXmlNode],
    resources: Option<&AndroidResourceTable>,
) -> Option<Vec<u8>> {
    let vector_node = nodes.iter().find(|n| n.name == "vector")?;
    let resolve = |v: &AndroidAttrValue| -> AndroidAttrValue {
        resources.map(|r| r.resolve(v)).unwrap_or_else(|| v.clone())
    };
    let vw = vector_node
        .attrs
        .get("viewportWidth")
        .and_then(|v| resolve(v).as_f32())
        .unwrap_or(0.0);
    let vh = vector_node
        .attrs
        .get("viewportHeight")
        .and_then(|v| resolve(v).as_f32())
        .unwrap_or(0.0);
    if !(vw > 0.0) || !(vh > 0.0) || !(vw + vh).is_finite() {
        return None;
    }

    let dim_f = ICON_RASTER_DIM as f32;
    let scale = dim_f / vw.max(vh);
    let orig_x = (dim_f - vw * scale) * 0.5;
    let orig_y = (dim_f - vh * scale) * 0.5;
    let mut pixels = vec![0u8; ICON_RASTER_DIM * ICON_RASTER_DIM * 4];
    let mut drew_any = false;

    for node in nodes.iter().filter(|n| n.name == "path") {
        let Some(pd_attr) = node.attrs.get("pathData") else {
            continue;
        };
        let pd_resolved = resolve(pd_attr);
        let Some(path_str) = pd_resolved.text.as_deref().filter(|s| !s.is_empty()) else {
            continue;
        };

        let mut argb: u32 = match node.attrs.get("fillColor").map(&resolve) {
            Some(fc) if (0x1C..=0x1F).contains(&fc.data_type) => fc.data,
            Some(_) => continue,
            None => {
                if node.attrs.contains_key("strokeColor") {
                    continue;
                }
                0xFF00_0000
            }
        };
        if let Some(fa) = node
            .attrs
            .get("fillAlpha")
            .and_then(|v| resolve(v).as_f32())
        {
            let cur_a = ((argb >> 24) & 0xFF) as f32;
            let new_a = (cur_a * fa.clamp(0.0, 1.0)).round() as u32;
            argb = (argb & 0x00FF_FFFF) | ((new_a & 0xFF) << 24);
        }
        if (argb >> 24) == 0 {
            continue;
        }

        let even_odd = node
            .attrs
            .get("fillType")
            .and_then(|v| resolve(v).as_u32())
            .unwrap_or(0)
            == 1;

        let subpaths = parse_svg_subpaths(path_str);
        let mut edges: Vec<(f32, f32, f32, f32)> = Vec::new();
        for sp in subpaths {
            if sp.len() < 2 {
                continue;
            }
            for i in 0..sp.len() {
                let p0 = sp[i];
                let p1 = sp[(i + 1) % sp.len()];
                let x0 = p0.0 * scale + orig_x;
                let y0 = p0.1 * scale + orig_y;
                let x1 = p1.0 * scale + orig_x;
                let y1 = p1.1 * scale + orig_y;
                if (y1 - y0).abs() > 1e-5 {
                    edges.push((x0, y0, x1, y1));
                }
            }
        }
        if edges.is_empty() {
            continue;
        }

        drew_any = true;
        let mut crossings: Vec<(f32, i32)> = Vec::with_capacity(16);
        for row in 0..ICON_RASTER_DIM {
            let y_scan = row as f32 + 0.5;
            crossings.clear();
            for &(x0, y0, x1, y1) in &edges {
                if (y0 <= y_scan && y1 > y_scan) || (y1 <= y_scan && y0 > y_scan) {
                    let x_int = x0 + (y_scan - y0) * (x1 - x0) / (y1 - y0);
                    let winding = if y1 > y0 { 1 } else { -1 };
                    crossings.push((x_int, winding));
                }
            }
            if crossings.len() < 2 {
                continue;
            }
            crossings.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
            let mut acc = 0i32;
            for i in 0..crossings.len() - 1 {
                acc += crossings[i].1;
                let inside = if even_odd { (acc & 1) != 0 } else { acc != 0 };
                if inside {
                    let x_start = ((crossings[i].0 - 0.5).ceil() as isize)
                        .clamp(0, ICON_RASTER_DIM as isize) as usize;
                    let x_end = ((crossings[i + 1].0 - 0.5).ceil() as isize)
                        .clamp(0, ICON_RASTER_DIM as isize) as usize;
                    for col in x_start..x_end {
                        blend_argb_over_rgba(&mut pixels, (row * ICON_RASTER_DIM + col) * 4, argb);
                    }
                }
            }
        }
    }

    if drew_any {
        Some(pixels)
    } else {
        None
    }
}

#[derive(Debug, Clone)]
pub struct AndroidAttrValue {
    pub data_type: u8,
    pub data: u32,
    pub text: Option<String>,
}

impl AndroidAttrValue {
    pub fn display_string(&self) -> Option<String> {
        match self.data_type {
            0x00 => self.text.clone(),
            0x01 | 0x07 => Some(format!("@0x{:08x}", self.data)),
            0x03 => self.text.clone(),
            0x04 => Some(f32::from_bits(self.data).to_string()),
            0x12 => Some(if self.data == 0 { "false" } else { "true" }.to_string()),
            0x1C..=0x1F => Some(format!("#{:08x}", self.data)),
            _ => self
                .text
                .clone()
                .or_else(|| Some((self.data as i32).to_string())),
        }
    }

    pub fn as_u32(&self) -> Option<u32> {
        match self.data_type {
            0x10..=0x12 => Some(self.data),
            0x03 => self.text.as_deref()?.parse::<u32>().ok(),
            _ => Some(self.data),
        }
    }

    pub fn as_f32(&self) -> Option<f32> {
        match self.data_type {
            0x04 => Some(f32::from_bits(self.data)),
            0x05 | 0x06 => {
                // Android complex dimension / fraction encoding
                let radix = (self.data >> 4) & 0x3;
                let mantissa = ((self.data as i32) >> 8) as f32;
                let mult = match radix {
                    0 => 1.0,
                    1 => 1.0 / 128.0,
                    2 => 1.0 / 32768.0,
                    _ => 1.0 / 8_388_608.0,
                };
                Some(mantissa * mult)
            }
            0x10..=0x11 => Some((self.data as i32) as f32),
            0x03 => self
                .text
                .as_deref()?
                .trim_end_matches(|c: char| c.is_ascii_alphabetic())
                .parse::<f32>()
                .ok(),
            _ => self.display_string()?.parse::<f32>().ok(),
        }
    }
}

#[derive(Debug, Clone)]
pub struct AndroidXmlNode {
    pub name: String,
    pub attrs: HashMap<String, AndroidAttrValue>,
}

#[derive(Default)]
pub struct AndroidResourceTable {
    entries: HashMap<u32, (AndroidAttrValue, i32, i32)>, // res_id -> (value, locale_score, density_score)
}

impl AndroidResourceTable {
    pub fn parse(bytes: &[u8]) -> Result<Self> {
        if bytes.len() < 12 || read_u16_le(bytes, 0) != Some(0x0002) {
            return Err(anyhow!("invalid resources.arsc header"));
        }
        let top_header = read_u16_le(bytes, 2).unwrap_or(12) as usize;
        let top_size = (read_u32_le(bytes, 4).unwrap_or(bytes.len() as u32) as usize).min(bytes.len());

        let mut global_strings: Vec<String> = Vec::new();
        let mut table = Self::default();
        let mut pos = top_header;

        while pos + 8 <= top_size {
            let ctype = read_u16_le(bytes, pos).unwrap_or(0);
            let cheader = read_u16_le(bytes, pos + 2).unwrap_or(8) as usize;
            let csize = read_u32_le(bytes, pos + 4).unwrap_or(0) as usize;
            if cheader < 8 || csize < cheader || pos + csize > top_size {
                break;
            }
            let cend = pos + csize;

            match ctype {
                0x0001 => {
                    global_strings = parse_res_string_pool(&bytes[pos..cend]);
                }
                0x0200 => {
                    // RES_TABLE_PACKAGE_TYPE
                    let pkg_id = read_u32_le(bytes, pos + 8).unwrap_or(0x7F);
                    let type_id_offset = if cheader >= 288 {
                        read_u32_le(bytes, pos + 284).unwrap_or(0)
                    } else {
                        0
                    };
                    let mut sub = pos + cheader;
                    while sub + 8 <= cend {
                        let stype = read_u16_le(bytes, sub).unwrap_or(0);
                        let sheader = read_u16_le(bytes, sub + 2).unwrap_or(8) as usize;
                        let ssize = read_u32_le(bytes, sub + 4).unwrap_or(0) as usize;
                        if sheader < 8 || ssize < sheader || sub + ssize > cend {
                            break;
                        }
                        if stype == 0x0201 {
                            table.read_type_chunk(
                                bytes,
                                sub,
                                sheader,
                                sub + ssize,
                                pkg_id,
                                type_id_offset,
                                &global_strings,
                            );
                        }
                        sub += ssize;
                    }
                }
                _ => {}
            }
            pos = cend;
        }

        Ok(table)
    }

    fn read_type_chunk(
        &mut self,
        bytes: &[u8],
        pos: usize,
        header: usize,
        end: usize,
        pkg_id: u32,
        type_id_offset: u32,
        strings: &[String],
    ) {
        if header < 24 || pos + header > end {
            return;
        }
        let raw_type_id = bytes.get(pos + 8).copied().unwrap_or(0) as u32;
        let type_id = raw_type_id + type_id_offset;
        let flags = bytes.get(pos + 9).copied().unwrap_or(0);
        let entry_count = read_u32_le(bytes, pos + 12).unwrap_or(0) as usize;
        let entries_rel = read_u32_le(bytes, pos + 16).unwrap_or(0) as usize;
        let Some(entries_start) = pos.checked_add(entries_rel) else {
            return;
        };
        let config_size = read_u32_le(bytes, pos + 20).unwrap_or(0) as usize;
        if config_size < 16 || entries_start > end {
            return;
        }

        let locale_score = compute_arsc_locale_score(bytes, pos + 20, config_size);
        let raw_density = if config_size >= 16 {
            read_u16_le(bytes, pos + 34).unwrap_or(0)
        } else {
            0
        };
        let density_score: i32 = match raw_density {
            0 => 160,
            0xFFFF => 2,
            other => other as i32,
        };

        let offset_stride = if (flags & 0x02) != 0 && (flags & 0x01) == 0 {
            2usize
        } else {
            4usize
        };
        let max_entries = entries_start.saturating_sub(pos + header) / offset_stride;
        let count = entry_count.min(max_entries);

        for i in 0..count {
            let off_pos = pos + header + i * offset_stride;
            let (entry_idx, rel_byte_off) = if (flags & 0x01) != 0 {
                // FLAG_SPARSE: (idx: u16, offset_div4: u16)
                let Some(idx) = read_u16_le(bytes, off_pos) else {
                    continue;
                };
                let Some(div4) = read_u16_le(bytes, off_pos + 2) else {
                    continue;
                };
                (idx as u32, (div4 as usize) * 4)
            } else if (flags & 0x02) != 0 {
                // FLAG_OFFSET16
                let Some(off16) = read_u16_le(bytes, off_pos) else {
                    continue;
                };
                if off16 == 0xFFFF {
                    continue;
                }
                (i as u32, (off16 as usize) * 4)
            } else {
                let Some(off32) = read_u32_le(bytes, off_pos) else {
                    continue;
                };
                if off32 == 0xFFFF_FFFF {
                    continue;
                }
                (i as u32, off32 as usize)
            };

            let Some(entry_pos) = entries_start.checked_add(rel_byte_off) else {
                continue;
            };
            if entry_pos + 8 > end {
                continue;
            }
            let entry_flags = read_u16_le(bytes, entry_pos + 2).unwrap_or(0);
            if (entry_flags & 0x01) != 0 {
                // FLAG_COMPLEX (bag/style/map)
                continue;
            }

            let (val_type, val_data) = if (entry_flags & 0x08) != 0 {
                // FLAG_COMPACT
                let dt = (entry_flags >> 8) as u8;
                let dv = read_u32_le(bytes, entry_pos + 4).unwrap_or(0);
                (dt, dv)
            } else {
                let entry_hdr_sz = read_u16_le(bytes, entry_pos).unwrap_or(8) as usize;
                let Some(vpos) = entry_pos.checked_add(entry_hdr_sz) else {
                    continue;
                };
                if vpos + 8 > end {
                    continue;
                }
                let dt = bytes.get(vpos + 3).copied().unwrap_or(0);
                let dv = read_u32_le(bytes, vpos + 4).unwrap_or(0);
                (dt, dv)
            };

            let text = if val_type == 0x03 {
                strings.get(val_data as usize).cloned()
            } else {
                None
            };
            let res_id = (pkg_id << 24) | ((type_id & 0xFF) << 16) | (entry_idx & 0xFFFF);
            let should_replace = match self.entries.get(&res_id) {
                None => true,
                Some((_, prev_loc, prev_den)) => {
                    locale_score > *prev_loc
                        || (locale_score == *prev_loc && density_score >= *prev_den)
                }
            };
            if should_replace {
                self.entries.insert(
                    res_id,
                    (
                        AndroidAttrValue {
                            data_type: val_type,
                            data: val_data,
                            text,
                        },
                        locale_score,
                        density_score,
                    ),
                );
            }
        }
    }

    pub fn resolve(&self, value: &AndroidAttrValue) -> AndroidAttrValue {
        let mut cur = value.clone();
        let mut visited = HashSet::new();
        while matches!(cur.data_type, 0x01 | 0x07) {
            if !visited.insert(cur.data) || visited.len() > 16 {
                break;
            }
            if let Some((next_val, _, _)) = self.entries.get(&cur.data) {
                cur = next_val.clone();
            } else {
                break;
            }
        }
        cur
    }
}

fn unpack_arsc_lang_or_region(b0: u8, b1: u8, base: u8) -> String {
    if b0 == 0 {
        return String::new();
    }
    if (b0 & 0x80) == 0 {
        let mut s = String::with_capacity(2);
        s.push(b0 as char);
        if b1 != 0 {
            s.push(b1 as char);
        }
        s
    } else {
        let c0 = (base + (b1 & 0x1F)) as char;
        let c1 = (base + (((b1 & 0xE0) >> 5) | ((b0 & 0x03) << 3))) as char;
        let c2 = (base + ((b0 & 0x7C) >> 2)) as char;
        format!("{c0}{c1}{c2}")
    }
}

fn compute_arsc_locale_score(bytes: &[u8], config_pos: usize, config_size: usize) -> i32 {
    if config_pos + 12 > bytes.len() || config_size < 12 {
        return 5;
    }
    let lang = unpack_arsc_lang_or_region(bytes[config_pos + 8], bytes[config_pos + 9], b'a')
        .to_ascii_lowercase();
    if lang.is_empty() {
        return 10; // Default invariant resource config
    }
    let region = unpack_arsc_lang_or_region(bytes[config_pos + 10], bytes[config_pos + 11], b'0')
        .to_ascii_uppercase();
    match (lang.as_str(), region.as_str()) {
        ("zh", "CN" | "") => 30,
        ("zh", _) => 22,
        ("en", "US" | "") => 18,
        ("en", _) => 15,
        _ => 1, // Keep non-preferred locales only if no invariant/zh/en entry exists
    }
}

enum ResolvedDrawableLayer {
    PngBytes(Vec<u8>),
    Rgba128(Vec<u8>),
}

impl ResolvedDrawableLayer {
    fn into_png(self) -> Option<Vec<u8>> {
        match self {
            Self::PngBytes(png) => Some(png),
            Self::Rgba128(rgba) => {
                let png = encode_rgba_png(ICON_RASTER_DIM as u32, ICON_RASTER_DIM as u32, &rgba);
                if png.is_empty() {
                    None
                } else {
                    Some(png)
                }
            }
        }
    }
}

fn read_zip_entry_case_insensitive<R: Read + Seek>(
    zip: &mut ZipArchive<R>,
    target_path: &str,
    max_bytes: u64,
) -> Option<Vec<u8>> {
    if let Ok(mut exact) = zip.by_name(target_path) {
        if exact.size() > max_bytes {
            return None;
        }
        let mut out = Vec::with_capacity(exact.size() as usize);
        exact.read_to_end(&mut out).ok()?;
        return Some(out);
    }
    let norm = target_path.replace('\\', "/");
    let mut found_idx = None;
    for i in 0..zip.len() {
        if let Ok(entry) = zip.by_index_raw(i) {
            if entry.name().replace('\\', "/").eq_ignore_ascii_case(&norm) {
                if entry.size() > max_bytes {
                    return None;
                }
                found_idx = Some(i);
                break;
            }
        }
    }
    let mut entry = zip.by_index(found_idx?).ok()?;
    let mut out = Vec::with_capacity(entry.size() as usize);
    entry.read_to_end(&mut out).ok()?;
    Some(out)
}

fn resolve_package_icon_png<R: Read + Seek>(
    icon_attr: Option<&AndroidAttrValue>,
    round_icon_attr: Option<&AndroidAttrValue>,
    zip: &mut ZipArchive<R>,
    resources: Option<&AndroidResourceTable>,
) -> Option<Vec<u8>> {
    for candidate in [icon_attr, round_icon_attr].into_iter().flatten() {
        let mut visited = HashSet::new();
        if let Some(layer) = resolve_drawable_layer(candidate, zip, resources, &mut visited) {
            if let Some(png) = layer.into_png() {
                return Some(png);
            }
        }
    }
    find_best_fallback_png_in_zip(zip)
}

fn resolve_drawable_layer<R: Read + Seek>(
    val: &AndroidAttrValue,
    zip: &mut ZipArchive<R>,
    resources: Option<&AndroidResourceTable>,
    visited: &mut HashSet<String>,
) -> Option<ResolvedDrawableLayer> {
    let resolved = match resources {
        Some(res) => res.resolve(val),
        None => val.clone(),
    };

    if (0x1C..=0x1F).contains(&resolved.data_type) {
        return Some(ResolvedDrawableLayer::Rgba128(render_solid_color_rgba(
            resolved.data,
        )));
    }

    let path = resolved.text.as_deref()?;
    if path.is_empty() || visited.len() >= 32 || !visited.insert(path.to_string()) {
        return None;
    }

    let file_bytes = read_zip_entry_case_insensitive(zip, path, 4 * 1024 * 1024)?;

    if !path.to_ascii_lowercase().ends_with(".xml") {
        if validate_png_bytes(&file_bytes) {
            return Some(ResolvedDrawableLayer::PngBytes(file_bytes));
        }
        return None;
    }

    // Parse binary AXML drawable (<vector>, <adaptive-icon>, <layer-list>, or <selector>)
    let nodes = parse_axml_nodes(&file_bytes).ok()?;
    if nodes.iter().any(|n| n.name == "vector") {
        if let Some(rgba) = rasterize_vector_drawable_rgba(&nodes, resources) {
            return Some(ResolvedDrawableLayer::Rgba128(rgba));
        }
    }

    if nodes.iter().any(|n| n.name == "adaptive-icon") {
        let bg_layer = nodes
            .iter()
            .filter(|n| n.name == "background")
            .find_map(|n| n.attrs.get("drawable"))
            .and_then(|attr| resolve_drawable_layer(attr, zip, resources, visited));
        let fg_layer = nodes
            .iter()
            .filter(|n| n.name == "foreground")
            .find_map(|n| n.attrs.get("drawable"))
            .and_then(|attr| resolve_drawable_layer(attr, zip, resources, visited));

        match (bg_layer, fg_layer) {
            (Some(ResolvedDrawableLayer::Rgba128(mut bg)), Some(ResolvedDrawableLayer::Rgba128(fg))) => {
                composite_rgba_over(&mut bg, &fg);
                return Some(ResolvedDrawableLayer::Rgba128(bg));
            }
            (_, Some(fg)) => return Some(fg),
            (Some(bg), None) => return Some(bg),
            (None, None) => {
                for node in nodes.iter().filter(|n| n.name == "monochrome") {
                    if let Some(attr) = node.attrs.get("drawable") {
                        if let Some(mono) = resolve_drawable_layer(attr, zip, resources, visited) {
                            return Some(mono);
                        }
                    }
                }
            }
        }
        return None;
    }

    for node in nodes.iter().filter(|n| n.name == "item") {
        if let Some(drawable_attr) = node.attrs.get("drawable") {
            if let Some(layer) = resolve_drawable_layer(drawable_attr, zip, resources, visited) {
                return Some(layer);
            }
        }
    }

    None
}

fn find_best_fallback_png_in_zip<R: Read + Seek>(zip: &mut ZipArchive<R>) -> Option<Vec<u8>> {
    let mut best_icon: Option<(usize, Vec<u8>)> = None;
    for i in 0..zip.len() {
        let Ok(mut entry) = zip.by_index(i) else {
            continue;
        };
        let lower = entry.name().to_ascii_lowercase();
        if (lower.contains("ic_launcher") || lower.contains("app_icon") || lower.ends_with("/icon.png"))
            && !lower.contains("_background")
            && lower.ends_with(".png")
        {
            let sz = entry.size() as usize;
            if sz > 64
                && sz < 2 * 1024 * 1024
                && best_icon.as_ref().map_or(true, |(prev, _)| sz > *prev)
            {
                let mut buf = Vec::with_capacity(sz);
                if entry.read_to_end(&mut buf).is_ok() && validate_png_bytes(&buf) {
                    best_icon = Some((sz, buf));
                }
            }
        }
    }
    best_icon.map(|(_, b)| b)
}

pub fn inspect_single_apk<R: Read + Seek>(
    reader: R,
    format_label: &str,
) -> Result<PackageMetadata> {
    Ok(inspect_single_apk_detailed(reader, format_label)?.1)
}

fn inspect_single_apk_detailed<R: Read + Seek>(
    mut reader: R,
    format_label: &str,
) -> Result<(bool, PackageMetadata)> {
    let mut signers = extract_v2_v3_signers(&mut reader);
    reader.seek(SeekFrom::Start(0))?;

    let mut zip = ZipArchive::new(reader).context("invalid APK zip structure")?;
    let mut abis = BTreeSet::new();
    let mut saw_any_so = false;
    let mut all_so_16kb_aligned = true;
    let mut manifest_bytes = None;
    let mut arsc_bytes = None;
    let mut v1_cert_blobs = Vec::new();
    let mut total_bytes = 0u64;

    for i in 0..zip.len() {
        let mut entry = zip.by_index(i)?;
        total_bytes += entry.size();
        let name = entry.name().replace('\\', "/");
        if name.eq_ignore_ascii_case("AndroidManifest.xml") {
            let mut buf = Vec::with_capacity(entry.size() as usize);
            entry.read_to_end(&mut buf)?;
            manifest_bytes = Some(buf);
        } else if name.eq_ignore_ascii_case("resources.arsc") && entry.size() <= 64 * 1024 * 1024 {
            let mut buf = Vec::with_capacity(entry.size() as usize);
            if entry.read_to_end(&mut buf).is_ok() {
                arsc_bytes = Some(buf);
            }
        } else if let Some(rest) = name.strip_prefix("lib/") {
            if let Some((abi, file_rest)) = rest.split_once('/') {
                abis.insert(abi.to_string());
                if file_rest.ends_with(".so") {
                    saw_any_so = true;
                    if abi == "arm64-v8a" || abi == "x86_64" {
                        let prefix = read_so_prefix_for_elf_headers(&mut entry)?;
                        if !check_elf64_16kb_page_alignment(&prefix) {
                            all_so_16kb_aligned = false;
                        }
                    }
                }
            }
        } else if signers.is_empty() {
            let upper = name.to_ascii_uppercase();
            if upper.starts_with("META-INF/")
                && (upper.ends_with(".RSA") || upper.ends_with(".DSA") || upper.ends_with(".EC"))
                && entry.size() <= 2 * 1024 * 1024
            {
                let mut blob = Vec::with_capacity(entry.size() as usize);
                if entry.read_to_end(&mut blob).is_ok() && !blob.is_empty() {
                    v1_cert_blobs.push(blob);
                }
            }
        }
    }

    if signers.is_empty() {
        let mut seen = HashSet::new();
        for blob in v1_cert_blobs {
            let extracted = extract_pkcs7_certificates_der(&blob);
            if extracted.is_empty() {
                let info = build_signer_from_cert_der("v1", &blob);
                if seen.insert(info.sha256_fingerprint.clone()) {
                    signers.push(info);
                }
            } else {
                for cert_der in extracted {
                    let info = build_signer_from_cert_der("v1", &cert_der);
                    if seen.insert(info.sha256_fingerprint.clone()) {
                        signers.push(info);
                    }
                }
            }
        }
    }

    let resources = arsc_bytes
        .as_deref()
        .and_then(|b| AndroidResourceTable::parse(b).ok());

    let manifest = manifest_bytes.ok_or_else(|| anyhow!("AndroidManifest.xml missing in APK"))?;
    let parsed = parse_binary_axml_with_resources(&manifest, resources.as_ref())?;
    let is_base_split = parsed.split_name.is_none();

    let icon_png = resolve_package_icon_png(
        parsed.icon_attr.as_ref(),
        parsed.round_icon_attr.as_ref(),
        &mut zip,
        resources.as_ref(),
    );

    let mut sorted_abis: Vec<String> = abis.into_iter().collect();
    sort_canonical_abis(&mut sorted_abis);

    let primary_signer = signers.first();
    let sig_sha256 = primary_signer.map(|s| s.sha256_fingerprint.clone());
    let sig_md5 = primary_signer.map(|s| s.md5_fingerprint.clone());
    let sig_subj = primary_signer.map(|s| s.subject_summary.clone());
    let sig_scheme = primary_signer.map(|s| s.scheme.clone());

    let supports_16kb_pages = if saw_any_so {
        Some(all_so_16kb_aligned)
    } else {
        None
    };

    Ok((
        is_base_split,
        PackageMetadata {
            container_format: format_label.to_string(),
            package_name: parsed.package_name,
            app_label: parsed.app_label,
            version_name: parsed.version_name,
            version_code: parsed.version_code,
            min_sdk: parsed.min_sdk,
            target_sdk: parsed.target_sdk,
            supported_abis: sorted_abis,
            supports_16kb_pages,
            permissions: parsed
                .permissions
                .into_iter()
                .map(classify_permission)
                .collect(),
            split_apk_names: vec![parsed
                .split_name
                .map(|s| format!("split_{s}.apk"))
                .unwrap_or_else(|| "base.apk".to_string())],
            obb_files: Vec::new(),
            sha256_fingerprint: sig_sha256.clone(),
            signature_sha256: sig_sha256,
            md5_fingerprint: sig_md5,
            signer_subject: sig_subj,
            signature_scheme: sig_scheme,
            signers,
            icon_png_b64: icon_png
                .map(|bytes| base64::engine::general_purpose::STANDARD.encode(bytes)),
            total_uncompressed_bytes: total_bytes,
        },
    ))
}

#[derive(Default)]
pub struct AxmlParsed {
    pub package_name: String,
    pub split_name: Option<String>,
    pub app_label: Option<String>,
    pub version_name: Option<String>,
    pub version_code: Option<u32>,
    pub min_sdk: Option<u32>,
    pub target_sdk: Option<u32>,
    pub permissions: BTreeSet<String>,
    pub icon_attr: Option<AndroidAttrValue>,
    pub round_icon_attr: Option<AndroidAttrValue>,
}

fn read_u16_le(data: &[u8], off: usize) -> Option<u16> {
    data.get(off..off + 2)
        .map(|b| u16::from_le_bytes([b[0], b[1]]))
}

fn read_u32_le(data: &[u8], off: usize) -> Option<u32> {
    data.get(off..off + 4)
        .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
}

fn framework_attr_name(res_id: u32) -> Option<&'static str> {
    match res_id {
        0x0101_0001 => Some("label"),
        0x0101_0002 => Some("icon"),
        0x0101_0003 => Some("name"),
        0x0101_021B => Some("versionCode"),
        0x0101_021C => Some("versionName"),
        0x0101_020C => Some("minSdkVersion"),
        0x0101_0270 => Some("targetSdkVersion"),
        0x0101_052C => Some("roundIcon"),
        0x0101_0199 => Some("drawable"),
        0x0101_0402 => Some("viewportWidth"),
        0x0101_0403 => Some("viewportHeight"),
        0x0101_0404 => Some("fillColor"),
        0x0101_0405 => Some("pathData"),
        0x0101_0406 => Some("strokeColor"),
        0x0101_04CC => Some("fillAlpha"),
        0x0101_051E => Some("fillType"),
        _ => None,
    }
}

fn parse_res_string_pool(chunk: &[u8]) -> Vec<String> {
    let chunk_header_size = read_u16_le(chunk, 2).unwrap_or(8) as usize;
    let chunk_size = chunk.len();
    let string_count = read_u32_le(chunk, 8).unwrap_or(0) as usize;
    let style_count = read_u32_le(chunk, 12).unwrap_or(0) as usize;
    let flags = read_u32_le(chunk, 16).unwrap_or(0);
    let strings_start = read_u32_le(chunk, 20).unwrap_or(0) as usize;
    let styles_start = read_u32_le(chunk, 24).unwrap_or(0) as usize;
    let is_utf8 = (flags & (1 << 8)) != 0;
    let offsets_base = chunk_header_size;
    let pool_base = strings_start;
    let pool_end = if style_count > 0 && styles_start > strings_start && styles_start <= chunk_size {
        styles_start
    } else {
        chunk_size
    };

    let max_count = chunk_size.saturating_sub(offsets_base) / 4;
    let count = string_count.min(max_count);
    let mut strings = Vec::with_capacity(count);

    for idx in 0..count {
        let Some(rel) = read_u32_le(chunk, offsets_base + idx * 4) else {
            break;
        };
        let Some(str_pos) = pool_base.checked_add(rel as usize) else {
            strings.push(String::new());
            continue;
        };
        if str_pos >= pool_end {
            strings.push(String::new());
            continue;
        }
        let s = if is_utf8 {
            decode_axml_utf8(&chunk[str_pos..pool_end])
        } else {
            decode_axml_utf16(&chunk[str_pos..pool_end])
        };
        strings.push(s);
    }
    strings
}

pub fn parse_axml_nodes(data: &[u8]) -> Result<Vec<AndroidXmlNode>> {
    let magic = read_u16_le(data, 0).ok_or_else(|| anyhow!("truncated AXML"))?;
    if magic != 0x0003 {
        return Err(anyhow!(
            "not a binary Android XML chunk (type=0x{magic:04X})"
        ));
    }
    let header_size = read_u16_le(data, 2).unwrap_or(8) as usize;
    let file_size = (read_u32_le(data, 4).unwrap_or(data.len() as u32) as usize).min(data.len());
    let mut pos = header_size;
    let mut strings: Vec<String> = Vec::new();
    let mut res_map: Vec<u32> = Vec::new();
    let mut nodes: Vec<AndroidXmlNode> = Vec::new();

    while pos + 8 <= file_size {
        let chunk_type = read_u16_le(data, pos).unwrap_or(0);
        let chunk_header_size = read_u16_le(data, pos + 2).unwrap_or(8) as usize;
        let chunk_size = read_u32_le(data, pos + 4).unwrap_or(0) as usize;
        if chunk_header_size < 8 || chunk_size < chunk_header_size || pos + chunk_size > file_size {
            break;
        }
        let chunk_end = pos + chunk_size;

        match chunk_type {
            0x0001 => {
                strings = parse_res_string_pool(&data[pos..chunk_end]);
            }
            0x0180 => {
                // RES_XML_RESOURCE_MAP_TYPE
                let count = (chunk_end - (pos + chunk_header_size)) / 4;
                res_map.clear();
                res_map.reserve(count);
                for idx in 0..count {
                    if let Some(rid) = read_u32_le(data, pos + chunk_header_size + idx * 4) {
                        res_map.push(rid);
                    }
                }
            }
            0x0102 => {
                // RES_XML_START_ELEMENT_TYPE
                let name_idx = read_u32_le(data, pos + 20).unwrap_or(u32::MAX) as usize;
                let attr_start = read_u16_le(data, pos + 24).unwrap_or(20) as usize;
                let attr_size = read_u16_le(data, pos + 26).unwrap_or(20) as usize;
                let attr_count = read_u16_le(data, pos + 28).unwrap_or(0) as usize;
                let elem_name = strings.get(name_idx).cloned().unwrap_or_default();
                let attrs_base = pos + 16 + attr_start;

                if attr_size >= 20 {
                    let mut attrs = HashMap::with_capacity(attr_count);
                    for a in 0..attr_count {
                        let Some(a_pos) = attrs_base.checked_add(a * attr_size) else {
                            break;
                        };
                        if a_pos + 20 > chunk_end {
                            break;
                        }
                        let attr_name_idx = read_u32_le(data, a_pos + 4).unwrap_or(u32::MAX) as usize;
                        let raw_val_idx = read_u32_le(data, a_pos + 8).unwrap_or(u32::MAX) as usize;
                        let data_type = data.get(a_pos + 15).copied().unwrap_or(0);
                        let data_val = read_u32_le(data, a_pos + 16).unwrap_or(0);

                        let mapped_name = res_map
                            .get(attr_name_idx)
                            .copied()
                            .and_then(framework_attr_name);
                        let attr_name = mapped_name
                            .map(String::from)
                            .or_else(|| strings.get(attr_name_idx).filter(|s| !s.is_empty()).cloned());

                        let Some(key) = attr_name else {
                            continue;
                        };
                        let text = if raw_val_idx != u32::MAX as usize {
                            strings.get(raw_val_idx).cloned()
                        } else if data_type == 0x03 {
                            strings.get(data_val as usize).cloned()
                        } else {
                            None
                        };
                        attrs.insert(
                            key,
                            AndroidAttrValue {
                                data_type,
                                data: data_val,
                                text,
                            },
                        );
                    }
                    nodes.push(AndroidXmlNode {
                        name: elem_name,
                        attrs,
                    });
                }
            }
            _ => {}
        }
        pos = chunk_end;
    }

    Ok(nodes)
}

/// Parses compiled Android Binary XML (`RES_XML_TYPE = 0x0003`) string pool, resource map & start-element chunks.
pub fn parse_binary_axml(data: &[u8]) -> Result<AxmlParsed> {
    parse_binary_axml_with_resources(data, None)
}

pub fn parse_binary_axml_with_resources(
    data: &[u8],
    resources: Option<&AndroidResourceTable>,
) -> Result<AxmlParsed> {
    let nodes = parse_axml_nodes(data)?;
    let mut out = AxmlParsed::default();

    let resolve_opt = |attr: &AndroidAttrValue| -> AndroidAttrValue {
        match resources {
            Some(res) => res.resolve(attr),
            None => attr.clone(),
        }
    };

    for node in nodes {
        match node.name.as_str() {
            "manifest" => {
                if let Some(pkg) = node.attrs.get("package").and_then(|v| v.display_string()) {
                    out.package_name = pkg;
                }
                if let Some(sp) = node.attrs.get("split").and_then(|v| v.display_string()) {
                    if !sp.is_empty() {
                        out.split_name = Some(sp);
                    }
                }
                if let Some(vc) = node.attrs.get("versionCode") {
                    out.version_code = resolve_opt(vc).as_u32();
                }
                if let Some(vn) = node.attrs.get("versionName") {
                    out.version_name = resolve_opt(vn).display_string();
                }
            }
            "uses-sdk" => {
                if let Some(ms) = node.attrs.get("minSdkVersion") {
                    out.min_sdk = resolve_opt(ms).as_u32();
                }
                if let Some(ts) = node.attrs.get("targetSdkVersion") {
                    out.target_sdk = resolve_opt(ts).as_u32();
                }
            }
            "uses-permission" | "uses-permission-sdk-23" => {
                if let Some(p) = node.attrs.get("name").and_then(|v| v.display_string()) {
                    if !p.is_empty() {
                        out.permissions.insert(p);
                    }
                }
            }
            "application" => {
                if let Some(lbl) = node.attrs.get("label") {
                    let resolved = resolve_opt(lbl);
                    if let Some(s) = resolved.display_string() {
                        if !s.is_empty() {
                            out.app_label = Some(s);
                        }
                    }
                }
                if let Some(ic) = node.attrs.get("icon") {
                    out.icon_attr = Some(ic.clone());
                }
                if let Some(ric) = node.attrs.get("roundIcon") {
                    out.round_icon_attr = Some(ric.clone());
                }
            }
            _ => {}
        }
    }

    Ok(out)
}

fn decode_cesu8_or_mutf8(bytes: &[u8]) -> String {
    if let Ok(valid) = std::str::from_utf8(bytes) {
        return valid.to_string();
    }
    let mut out = String::with_capacity(bytes.len());
    let mut i = 0usize;
    while i < bytes.len() {
        // MUTF-8 encoded U+0000 (`0xC0 0x80`)
        if i + 1 < bytes.len() && bytes[i] == 0xC0 && bytes[i + 1] == 0x80 {
            out.push('\0');
            i += 2;
            continue;
        }
        // CESU-8 6-byte surrogate pair (`0xED 0xA0..=0xAF 0x80..=0xBF` + `0xED 0xB0..=0xBF 0x80..=0xBF`)
        if i + 5 < bytes.len()
            && bytes[i] == 0xED
            && (0xA0..=0xAF).contains(&bytes[i + 1])
            && (0x80..=0xBF).contains(&bytes[i + 2])
            && bytes[i + 3] == 0xED
            && (0xB0..=0xBF).contains(&bytes[i + 4])
            && (0x80..=0xBF).contains(&bytes[i + 5])
        {
            let hi = 0xD800u32
                | (((bytes[i + 1] & 0x0F) as u32) << 6)
                | ((bytes[i + 2] & 0x3F) as u32);
            let lo = 0xDC00u32
                | (((bytes[i + 4] & 0x0F) as u32) << 6)
                | ((bytes[i + 5] & 0x3F) as u32);
            let cp = 0x10000 + ((hi - 0xD800) << 10) + (lo - 0xDC00);
            if let Some(ch) = char::from_u32(cp) {
                out.push(ch);
                i += 6;
                continue;
            }
        }
        match std::str::from_utf8(&bytes[i..]) {
            Ok(tail) => {
                out.push_str(tail);
                break;
            }
            Err(err) => {
                let valid_up_to = err.valid_up_to();
                if valid_up_to > 0 {
                    if let Ok(prefix) = std::str::from_utf8(&bytes[i..i + valid_up_to]) {
                        out.push_str(prefix);
                    }
                    i += valid_up_to;
                } else {
                    out.push('\u{FFFD}');
                    i += err.error_len().unwrap_or(1).max(1);
                }
            }
        }
    }
    out
}

fn decode_axml_utf8(slice: &[u8]) -> String {
    if slice.is_empty() {
        return String::new();
    }
    let (_, rest) = read_varint_u8(slice);
    let (byte_len, rest) = read_varint_u8(rest);
    let end = byte_len.min(rest.len());
    decode_cesu8_or_mutf8(&rest[..end])
}

fn read_varint_u8(slice: &[u8]) -> (usize, &[u8]) {
    if slice.is_empty() {
        return (0, slice);
    }
    if (slice[0] & 0x80) != 0 {
        if slice.len() < 2 {
            return (0, &[]);
        }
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
    let mut u16s = Vec::with_capacity(char_len.min((slice.len().saturating_sub(start)) / 2));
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
        "ACCESS_FINE_LOCATION" | "ACCESS_COARSE_LOCATION" | "ACCESS_BACKGROUND_LOCATION" => {
            ("high", "获取设备地理位置")
        }
        "MANAGE_EXTERNAL_STORAGE"
        | "WRITE_EXTERNAL_STORAGE"
        | "READ_EXTERNAL_STORAGE"
        | "READ_MEDIA_IMAGES"
        | "READ_MEDIA_VIDEO"
        | "READ_MEDIA_AUDIO" => ("medium", "读写手机共享存储空间或媒体文件"),
        "REQUEST_INSTALL_PACKAGES" => ("high", "请求安装其他应用包"),
        "SYSTEM_ALERT_WINDOW" => ("medium", "在其他应用上层显示悬浮窗"),
        "BIND_ACCESSIBILITY_SERVICE" => ("high", "绑定无障碍辅助控制服务"),
        "BIND_NOTIFICATION_LISTENER_SERVICE" => ("high", "读取并交互通知栏消息"),
        "POST_NOTIFICATIONS" => ("normal", "发送应用通知提醒"),
        "BLUETOOTH_CONNECT" | "BLUETOOTH_SCAN" | "BLUETOOTH_ADVERTISE" => {
            ("medium", "扫描并连接附近蓝牙设备")
        }
        "NFC" => ("medium", "访问近场通信 (NFC)"),
        "INTERNET" | "ACCESS_NETWORK_STATE" | "ACCESS_WIFI_STATE" => {
            ("normal", "访问互联网或局域网数据")
        }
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
    use std::io::Write;
    use zip::write::SimpleFileOptions;
    use zip::ZipWriter;

    fn build_synthetic_elf64_with_p_align(p_align: u64) -> Vec<u8> {
        let mut elf = vec![0u8; 64 + 56];
        elf[0..4].copy_from_slice(b"\x7FELF");
        elf[4] = 2; // ELFCLASS64
        elf[5] = 1; // ELFDATA2LSB
        elf[6] = 1; // EV_CURRENT
        elf[32..40].copy_from_slice(&64u64.to_le_bytes()); // e_phoff = 64
        elf[54..56].copy_from_slice(&56u16.to_le_bytes()); // e_phentsize = 56
        elf[56..58].copy_from_slice(&1u16.to_le_bytes()); // e_phnum = 1
        // Phdr[0]: PT_LOAD = 1
        elf[64..68].copy_from_slice(&1u32.to_le_bytes());
        elf[64 + 48..64 + 56].copy_from_slice(&p_align.to_le_bytes());
        elf
    }

    fn der_tlv(tag: u8, body: &[u8]) -> Vec<u8> {
        let mut v = Vec::with_capacity(4 + body.len());
        v.push(tag);
        if body.len() < 128 {
            v.push(body.len() as u8);
        } else if body.len() < 256 {
            v.push(0x81);
            v.push(body.len() as u8);
        } else {
            assert!(body.len() <= u16::MAX as usize);
            v.push(0x82);
            v.extend_from_slice(&(body.len() as u16).to_be_bytes());
        }
        v.extend_from_slice(body);
        v
    }

    fn build_synthetic_x509_der(cn: &str, org: &str, country: &str) -> Vec<u8> {
        let make_rdn = |oid_last: u8, val: &str| -> Vec<u8> {
            let oid = der_tlv(0x06, &[0x55, 0x04, oid_last]);
            let utf8 = der_tlv(0x0C, val.as_bytes());
            let mut ava_body = oid;
            ava_body.extend_from_slice(&utf8);
            let ava = der_tlv(0x30, &ava_body);
            der_tlv(0x31, &ava)
        };

        let mut subject_body = Vec::new();
        subject_body.extend_from_slice(&make_rdn(0x03, cn));
        subject_body.extend_from_slice(&make_rdn(0x0A, org));
        subject_body.extend_from_slice(&make_rdn(0x06, country));
        let subject = der_tlv(0x30, &subject_body);

        let mut tbs_body = Vec::new();
        tbs_body.extend_from_slice(&der_tlv(0xA0, &der_tlv(0x02, &[0x02]))); // v3
        tbs_body.extend_from_slice(&der_tlv(0x02, &[0x01])); // serial
        tbs_body.extend_from_slice(&der_tlv(0x30, &[])); // sigAlg
        tbs_body.extend_from_slice(&subject); // issuer
        tbs_body.extend_from_slice(&der_tlv(0x30, &[])); // validity
        tbs_body.extend_from_slice(&subject); // subject
        tbs_body.extend_from_slice(&der_tlv(0x30, &[])); // spki

        let tbs = der_tlv(0x30, &tbs_body);
        let mut cert_body = tbs;
        cert_body.extend_from_slice(&der_tlv(0x30, &[]));
        cert_body.extend_from_slice(&der_tlv(0x03, &[0x00, 0xAA]));
        der_tlv(0x30, &cert_body)
    }

    fn build_minimal_utf8_string_pool(strings: &[&str]) -> Vec<u8> {
        let mut pool_data = Vec::new();
        let mut offsets = Vec::with_capacity(strings.len());
        for s in strings {
            offsets.push(pool_data.len() as u32);
            let b = s.as_bytes();
            assert!(b.len() < 128);
            pool_data.push(s.chars().count() as u8);
            pool_data.push(b.len() as u8);
            pool_data.extend_from_slice(b);
            pool_data.push(0);
        }
        while pool_data.len() % 4 != 0 {
            pool_data.push(0);
        }

        let header_size = 28u16;
        let strings_start = (header_size as usize) + offsets.len() * 4;
        let chunk_size = strings_start + pool_data.len();

        let mut chunk = Vec::with_capacity(chunk_size);
        chunk.extend_from_slice(&0x0001u16.to_le_bytes());
        chunk.extend_from_slice(&header_size.to_le_bytes());
        chunk.extend_from_slice(&(chunk_size as u32).to_le_bytes());
        chunk.extend_from_slice(&(strings.len() as u32).to_le_bytes());
        chunk.extend_from_slice(&0u32.to_le_bytes()); // styleCount
        chunk.extend_from_slice(&(1u32 << 8).to_le_bytes()); // UTF8_FLAG
        chunk.extend_from_slice(&(strings_start as u32).to_le_bytes());
        chunk.extend_from_slice(&0u32.to_le_bytes()); // stylesStart
        for off in offsets {
            chunk.extend_from_slice(&off.to_le_bytes());
        }
        chunk.extend_from_slice(&pool_data);
        chunk
    }

    fn build_synthetic_axml_manifest() -> Vec<u8> {
        // Note: attribute names at indices 0..4 are intentionally EMPTY ("") to verify 0x0180 resource map resolution!
        let sp = build_minimal_utf8_string_pool(&[
            "",                  // 0 -> 0x0101021b (versionCode)
            "",                  // 1 -> 0x0101021c (versionName)
            "",                  // 2 -> 0x0101020c (minSdkVersion)
            "",                  // 3 -> 0x01010001 (label)
            "",                  // 4 -> 0x01010002 (icon)
            "package",           // 5
            "manifest",          // 6
            "uses-sdk",          // 7
            "application",       // 8
            "org.openmeld.demo", // 9
            "2.4.0",             // 10
        ]);

        // 0x0180 RES_XML_RESOURCE_MAP_TYPE for indices 0..4
        let res_ids: [u32; 5] = [
            0x0101_021B, // versionCode
            0x0101_021C, // versionName
            0x0101_020C, // minSdkVersion
            0x0101_0001, // label
            0x0101_0002, // icon
        ];
        let mut res_map = Vec::new();
        res_map.extend_from_slice(&0x0180u16.to_le_bytes());
        res_map.extend_from_slice(&8u16.to_le_bytes());
        res_map.extend_from_slice(&((8 + res_ids.len() * 4) as u32).to_le_bytes());
        for rid in res_ids {
            res_map.extend_from_slice(&rid.to_le_bytes());
        }

        let make_start_elem = |elem_idx: u32, attrs: &[(u32, u32, u8, u32)]| -> Vec<u8> {
            let chunk_size = 36 + attrs.len() * 20;
            let mut c = Vec::with_capacity(chunk_size);
            c.extend_from_slice(&0x0102u16.to_le_bytes());
            c.extend_from_slice(&16u16.to_le_bytes());
            c.extend_from_slice(&(chunk_size as u32).to_le_bytes());
            c.extend_from_slice(&1u32.to_le_bytes()); // lineNumber
            c.extend_from_slice(&u32::MAX.to_le_bytes()); // comment
            c.extend_from_slice(&u32::MAX.to_le_bytes()); // ns
            c.extend_from_slice(&elem_idx.to_le_bytes()); // name
            c.extend_from_slice(&20u16.to_le_bytes()); // attributeStart
            c.extend_from_slice(&20u16.to_le_bytes()); // attributeSize
            c.extend_from_slice(&(attrs.len() as u16).to_le_bytes()); // attributeCount
            c.extend_from_slice(&0u16.to_le_bytes());
            c.extend_from_slice(&0u16.to_le_bytes());
            c.extend_from_slice(&0u16.to_le_bytes());
            for &(name_idx, raw_str, dtype, dval) in attrs {
                c.extend_from_slice(&u32::MAX.to_le_bytes()); // ns
                c.extend_from_slice(&name_idx.to_le_bytes());
                c.extend_from_slice(&raw_str.to_le_bytes());
                c.extend_from_slice(&8u16.to_le_bytes()); // size
                c.push(0);
                c.push(dtype);
                c.extend_from_slice(&dval.to_le_bytes());
            }
            c
        };

        let elem_manifest = make_start_elem(
            6,
            &[
                (5, 9, 0x03, 9),          // package="org.openmeld.demo"
                (0, u32::MAX, 0x10, 42),  // versionCode=42
                (1, 10, 0x03, 10),        // versionName="2.4.0"
            ],
        );
        let elem_sdk = make_start_elem(7, &[(2, u32::MAX, 0x10, 31)]); // minSdkVersion=31
        // label -> @0x7f010000, icon -> @0x7f020000
        let elem_app = make_start_elem(
            8,
            &[
                (3, u32::MAX, 0x01, 0x7F01_0000),
                (4, u32::MAX, 0x01, 0x7F02_0000),
            ],
        );

        let total = 8 + sp.len() + res_map.len() + elem_manifest.len() + elem_sdk.len() + elem_app.len();
        let mut axml = Vec::with_capacity(total);
        axml.extend_from_slice(&0x0003u16.to_le_bytes());
        axml.extend_from_slice(&8u16.to_le_bytes());
        axml.extend_from_slice(&(total as u32).to_le_bytes());
        axml.extend_from_slice(&sp);
        axml.extend_from_slice(&res_map);
        axml.extend_from_slice(&elem_manifest);
        axml.extend_from_slice(&elem_sdk);
        axml.extend_from_slice(&elem_app);
        axml
    }

    fn build_synthetic_arsc() -> Vec<u8> {
        let sp = build_minimal_utf8_string_pool(&["OpenMeld 演示应用", "res/drawable/icon.png"]);

        let make_type_chunk = |type_id: u8, str_pool_idx: u32| -> Vec<u8> {
            // Header = 20 + 28 (config) = 48; 1 offset (4B) -> entriesStart = 52; 1 entry (8 + 8 = 16B) -> total = 68
            let mut tc = vec![0u8; 68];
            tc[0..2].copy_from_slice(&0x0201u16.to_le_bytes());
            tc[2..4].copy_from_slice(&48u16.to_le_bytes());
            tc[4..8].copy_from_slice(&68u32.to_le_bytes());
            tc[8] = type_id;
            tc[12..16].copy_from_slice(&1u32.to_le_bytes()); // entryCount = 1
            tc[16..20].copy_from_slice(&52u32.to_le_bytes()); // entriesStart = 52
            tc[20..24].copy_from_slice(&28u32.to_le_bytes()); // config.size = 28
            // offset[0] at 48 = 0
            tc[52..54].copy_from_slice(&8u16.to_le_bytes()); // ResTable_entry.size = 8
            tc[60..62].copy_from_slice(&8u16.to_le_bytes()); // Res_value.size = 8
            tc[63] = 0x03; // TYPE_STRING
            tc[64..68].copy_from_slice(&str_pool_idx.to_le_bytes());
            tc
        };

        let t1 = make_type_chunk(1, 0); // 0x7f010000 -> "OpenMeld 演示应用"
        let t2 = make_type_chunk(2, 1); // 0x7f020000 -> "res/drawable/icon.png"

        let pkg_hdr = 288usize;
        let pkg_sz = pkg_hdr + t1.len() + t2.len();
        let mut pkg = vec![0u8; pkg_hdr];
        pkg[0..2].copy_from_slice(&0x0200u16.to_le_bytes());
        pkg[2..4].copy_from_slice(&(pkg_hdr as u16).to_le_bytes());
        pkg[4..8].copy_from_slice(&(pkg_sz as u32).to_le_bytes());
        pkg[8..12].copy_from_slice(&0x7Fu32.to_le_bytes());
        pkg.extend_from_slice(&t1);
        pkg.extend_from_slice(&t2);

        let total = 12 + sp.len() + pkg.len();
        let mut arsc = Vec::with_capacity(total);
        arsc.extend_from_slice(&0x0002u16.to_le_bytes());
        arsc.extend_from_slice(&12u16.to_le_bytes());
        arsc.extend_from_slice(&(total as u32).to_le_bytes());
        arsc.extend_from_slice(&1u32.to_le_bytes());
        arsc.extend_from_slice(&sp);
        arsc.extend_from_slice(&pkg);
        arsc
    }

    #[test]
    fn md5_matches_rfc1321_official_test_vectors() {
        assert_eq!(
            format_md5_colon_hex(b"").replace(':', "").to_ascii_lowercase(),
            "d41d8cd98f00b204e9800998ecf8427e"
        );
        assert_eq!(
            format_md5_colon_hex(b"abc").replace(':', "").to_ascii_lowercase(),
            "900150983cd24fb0d6963f7d28e17f72"
        );
        assert_eq!(
            format_md5_colon_hex(b"message digest")
                .replace(':', "")
                .to_ascii_lowercase(),
            "f96b697d7cb7938d525a2f31aaf161d0"
        );
    }

    #[test]
    fn x509_subject_dn_parser_extracts_cn_org_and_country() {
        let cert = build_synthetic_x509_der("OpenMeld Release", "OpenMeld Project", "US");
        let subj = parse_x509_subject_summary(&cert);
        assert_eq!(subj, "CN=OpenMeld Release, O=OpenMeld Project, C=US");
    }

    #[test]
    fn full_apk_inspection_resolves_axml_resource_map_arsc_icon_elf_16kb_and_signers() {
        let axml = build_synthetic_axml_manifest();
        let arsc = build_synthetic_arsc();
        let icon_png = render_solid_color_icon_png(0xFF3B_82F6);
        assert!(validate_png_bytes(&icon_png));
        let cert_der = build_synthetic_x509_der("OpenMeld Signer", "OpenMeld", "CN");

        // 1) Pure DEX APK -> supports_16kb_pages == None
        let mut pure_dex_buf = Cursor::new(Vec::new());
        {
            let mut zw = ZipWriter::new(&mut pure_dex_buf);
            let opts = SimpleFileOptions::default();
            zw.start_file("AndroidManifest.xml", opts).unwrap();
            zw.write_all(&axml).unwrap();
            zw.start_file("resources.arsc", opts).unwrap();
            zw.write_all(&arsc).unwrap();
            zw.start_file("res/drawable/icon.png", opts).unwrap();
            zw.write_all(&icon_png).unwrap();
            zw.start_file("META-INF/CERT.RSA", opts).unwrap();
            zw.write_all(&cert_der).unwrap();
            zw.finish().unwrap();
        }
        let pure_meta = inspect_single_apk(Cursor::new(pure_dex_buf.into_inner()), "APK").unwrap();
        assert_eq!(pure_meta.package_name, "org.openmeld.demo");
        assert_eq!(pure_meta.app_label.as_deref(), Some("OpenMeld 演示应用"));
        assert_eq!(pure_meta.version_code, Some(42));
        assert_eq!(pure_meta.version_name.as_deref(), Some("2.4.0"));
        assert_eq!(pure_meta.min_sdk, Some(31));
        assert_eq!(pure_meta.supports_16kb_pages, None);
        assert!(pure_meta.icon_png_b64.is_some());
        assert_eq!(pure_meta.signers.len(), 1);
        assert_eq!(
            pure_meta.signer_subject.as_deref(),
            Some("CN=OpenMeld Signer, O=OpenMeld, C=CN")
        );
        assert!(pure_meta.md5_fingerprint.is_some());
        assert!(pure_meta.sha256_fingerprint.is_some());

        // 2) Native 16 KB aligned arm64-v8a APK -> supports_16kb_pages == Some(true)
        let mut native_16k_buf = Cursor::new(Vec::new());
        {
            let mut zw = ZipWriter::new(&mut native_16k_buf);
            let opts = SimpleFileOptions::default();
            zw.start_file("AndroidManifest.xml", opts).unwrap();
            zw.write_all(&axml).unwrap();
            zw.start_file("lib/arm64-v8a/libengine.so", opts).unwrap();
            zw.write_all(&build_synthetic_elf64_with_p_align(0x4000))
                .unwrap();
            zw.finish().unwrap();
        }
        let meta_16k =
            inspect_single_apk(Cursor::new(native_16k_buf.into_inner()), "APK").unwrap();
        assert_eq!(meta_16k.supports_16kb_pages, Some(true));
        assert_eq!(meta_16k.supported_abis, vec!["arm64-v8a".to_string()]);

        // 3) Legacy 4 KB aligned arm64-v8a APK -> supports_16kb_pages == Some(false)
        let mut native_4k_buf = Cursor::new(Vec::new());
        {
            let mut zw = ZipWriter::new(&mut native_4k_buf);
            let opts = SimpleFileOptions::default();
            zw.start_file("AndroidManifest.xml", opts).unwrap();
            zw.write_all(&axml).unwrap();
            zw.start_file("lib/arm64-v8a/liblegacy.so", opts).unwrap();
            zw.write_all(&build_synthetic_elf64_with_p_align(0x1000))
                .unwrap();
            zw.finish().unwrap();
        }
        let meta_4k = inspect_single_apk(Cursor::new(native_4k_buf.into_inner()), "APK").unwrap();
        assert_eq!(meta_4k.supports_16kb_pages, Some(false));
        let (_, warnings) = meta_4k.is_compatible_with(35, "arm64-v8a");
        assert!(!warnings.is_empty());
    }

    #[test]
    fn permission_classifier_marks_sensitive_capabilities() {
        let p = classify_permission("android.permission.ANSWER_PHONE_CALLS".to_string());
        assert_eq!(p.risk_level, "high");
        assert!(p.description_zh.contains("电话"));
    }

    #[test]
    fn elf64_16kb_page_alignment_detector_distinguishes_4kb_and_16kb_pt_load() {
        let elf_4kb = build_synthetic_elf64_with_p_align(0x1000);
        assert!(!check_elf64_16kb_page_alignment(&elf_4kb));

        let elf_16kb = build_synthetic_elf64_with_p_align(0x4000);
        assert!(check_elf64_16kb_page_alignment(&elf_16kb));

        let elf_64kb = build_synthetic_elf64_with_p_align(0x10000);
        assert!(check_elf64_16kb_page_alignment(&elf_64kb));
    }

    #[test]
    fn vector_drawable_svg_bezier_rasterizer_and_cesu8_string_pool_parity() {
        // 1) CESU-8 surrogate pair for U+1F680 (Rocket: D83D DE80 -> ED A0 BD ED B2 80? Wait:
        //    D83D = 110110_0000111101 -> 0xED 0xA0 0xBD; DE80 = 110111_1010000000 -> 0xED 0xBA 0x80)
        let cesu8_rocket = [0xED, 0xA0, 0xBD, 0xED, 0xBA, 0x80];
        let mut axml_utf8_entry = vec![2u8, 6u8];
        axml_utf8_entry.extend_from_slice(&cesu8_rocket);
        axml_utf8_entry.push(0);
        assert_eq!(decode_axml_utf8(&axml_utf8_entry), "\u{1F680}");

        // 2) Vector drawable rasterizer renders filled centered glyph + passes full PNG CRC validation
        let mut vec_attrs = HashMap::new();
        vec_attrs.insert(
            "viewportWidth".into(),
            AndroidAttrValue {
                data_type: 0x04,
                data: 24.0f32.to_bits(),
                text: None,
            },
        );
        vec_attrs.insert(
            "viewportHeight".into(),
            AndroidAttrValue {
                data_type: 0x04,
                data: 24.0f32.to_bits(),
                text: None,
            },
        );
        let mut path_attrs = HashMap::new();
        path_attrs.insert(
            "pathData".into(),
            AndroidAttrValue {
                data_type: 0x03,
                data: 0,
                text: Some("M4,4 L20,4 C21,4 21,20 20,20 L4,20 Z".into()),
            },
        );
        path_attrs.insert(
            "fillColor".into(),
            AndroidAttrValue {
                data_type: 0x1D,
                data: 0xFF3B_82F6,
                text: None,
            },
        );
        let nodes = vec![
            AndroidXmlNode {
                name: "vector".into(),
                attrs: vec_attrs,
            },
            AndroidXmlNode {
                name: "path".into(),
                attrs: path_attrs,
            },
        ];
        let rgba = rasterize_vector_drawable_rgba(&nodes, None).expect("vector must rasterize");
        assert_eq!(rgba.len(), ICON_RASTER_DIM * ICON_RASTER_DIM * 4);
        // Corner (0,0) must remain transparent, center (64,64) must be filled (#3B82F6)!
        assert_eq!(rgba[3], 0);
        let center_off = (64 * ICON_RASTER_DIM + 64) * 4;
        assert_eq!(
            &rgba[center_off..center_off + 4],
            &[0x3B, 0x82, 0xF6, 0xFF]
        );
        let png = encode_rgba_png(ICON_RASTER_DIM as u32, ICON_RASTER_DIM as u32, &rgba);
        assert!(validate_png_bytes(&png));
    }
}
