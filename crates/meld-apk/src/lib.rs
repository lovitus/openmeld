use anyhow::{anyhow, Context, Result};
use base64::Engine;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;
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
    pub supports_16kb_pages: bool,
    pub permissions: Vec<PermissionDetail>,
    pub split_apk_names: Vec<String>,
    pub obb_files: Vec<String>,
    pub signature_sha256: Option<String>,
    pub sha256_fingerprint: Option<String>,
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
        if !self.supports_16kb_pages {
            warnings.push(
                "部分 64 位原生库 (.so) ELF PT_LOAD 段未按 16 KB (0x4000) 对齐，在 16 KB 页大小 Android 15+ 设备上可能无法运行".to_string(),
            );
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
    if ext == "aab" {
        return Err(anyhow!(
            "Android App Bundle (.aab) is an authoring format and cannot be installed directly"
        ));
    }
    let file = File::open(path).with_context(|| format!("failed to open package {:?}", path))?;

    match ext.as_str() {
        "apks" | "apkm" | "xapk" => inspect_bundle_archive(file, &ext.to_ascii_uppercase()),
        _ => inspect_single_apk(file, "APK"),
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
    // ELF64 EhDr + PhDr table almost always resides in the first 64 KiB; if e_phoff lies further, extend read dynamically.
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

    if buf.len() >= 64 && &buf[0..4] == b"\x7FELF" && buf[4] == 2 && buf[5] == 1 {
        let phoff = u64::from_le_bytes(buf[32..40].try_into().unwrap_or([0; 8])) as usize;
        let phentsize = u16::from_le_bytes([buf[54], buf[55]]) as usize;
        let phnum = u16::from_le_bytes([buf[56], buf[57]]) as usize;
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
) -> Result<bool> {
    let mut zip = ZipArchive::new(reader).context("invalid split APK zip")?;
    let mut aligned_16kb = true;
    for i in 0..zip.len() {
        let mut entry = zip.by_index(i)?;
        let name = entry.name().to_string();
        if let Some(rest) = name.strip_prefix("lib/") {
            if let Some((abi, file_rest)) = rest.split_once('/') {
                abis.insert(abi.to_string());
                if file_rest.ends_with(".so") && (abi == "arm64-v8a" || abi == "x86_64") {
                    let prefix = read_so_prefix_for_elf_headers(&mut entry)?;
                    if !check_elf64_16kb_page_alignment(&prefix) {
                        aligned_16kb = false;
                    }
                }
            }
        }
    }
    Ok(aligned_16kb)
}

fn inspect_bundle_archive<R: Read + Seek>(
    reader: R,
    format_label: &str,
) -> Result<PackageMetadata> {
    let mut outer = ZipArchive::new(reader).context("invalid bundle zip archive")?;
    let mut split_apk_names = Vec::new();
    let mut obb_files = Vec::new();
    let mut abis = BTreeSet::new();
    let mut base_apk_bytes: Option<Vec<u8>> = None;
    let mut bundle_icon_png: Option<Vec<u8>> = None;
    let mut xapk_manifest_json: Option<serde_json::Value> = None;
    let mut total_bytes = 0u64;
    let mut splits_16kb_ok = true;

    for i in 0..outer.len() {
        let mut entry = outer.by_index(i)?;
        total_bytes += entry.size();
        let name = entry.name().to_string();
        if name.ends_with(".apk") {
            let lower = name.to_ascii_lowercase();
            let is_base = lower == "base.apk"
                || lower.ends_with("/base.apk")
                || lower == "base-master.apk"
                || (base_apk_bytes.is_none()
                    && !lower.contains("config.")
                    && !lower.contains("split_config."));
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
            if is_base {
                base_apk_bytes = Some(buf);
            } else if let Ok(split_ok) = inspect_split_apk_native_libs(Cursor::new(buf), &mut abis)
            {
                if !split_ok {
                    splits_16kb_ok = false;
                }
            }
            split_apk_names.push(name);
        } else if name.ends_with(".obb") {
            obb_files.push(name);
        } else if name.eq_ignore_ascii_case("icon.png") && entry.size() < 2 * 1024 * 1024 {
            let mut png = Vec::with_capacity(entry.size() as usize);
            if entry.read_to_end(&mut png).is_ok() && !png.is_empty() {
                bundle_icon_png = Some(png);
            }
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
    meta.supports_16kb_pages = meta.supports_16kb_pages && splits_16kb_ok;
    for a in abis {
        if !meta.supported_abis.contains(&a) {
            meta.supported_abis.push(a);
        }
    }
    if meta.icon_png_b64.is_none() {
        if let Some(png) = bundle_icon_png {
            meta.icon_png_b64 = Some(base64::engine::general_purpose::STANDARD.encode(png));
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

fn format_sha256_colon_hex(bytes: &[u8]) -> String {
    let digest = Sha256::digest(bytes);
    digest
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<Vec<_>>()
        .join(":")
}

fn read_len_prefixed_slice(data: &[u8], offset: &mut usize) -> Option<Vec<u8>> {
    let len = read_u32_le(data, *offset)? as usize;
    *offset = offset.checked_add(4)?;
    let end = offset.checked_add(len)?;
    let slice = data.get(*offset..end)?;
    *offset = end;
    Some(slice.to_vec())
}

/// Extracts the X.509 signer SHA-256 fingerprint from APK Signature Scheme v2 / v3 / v3.1
/// (`"APK Sig Block 42"`) if present before the ZIP Central Directory.
fn extract_v2_v3_signing_block_sha256<R: Read + Seek>(mut reader: R) -> Option<String> {
    let file_len = reader.seek(SeekFrom::End(0)).ok()?;
    if file_len < 54 {
        return None;
    }
    let tail_len = file_len.min(65557) as usize;
    let tail_start = file_len - (tail_len as u64);
    reader.seek(SeekFrom::Start(tail_start)).ok()?;
    let mut tail = vec![0u8; tail_len];
    reader.read_exact(&mut tail).ok()?;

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
    let cd_offset = cd_offset_u64?;
    if cd_offset < 32 || cd_offset > file_len {
        return None;
    }

    reader.seek(SeekFrom::Start(cd_offset - 24)).ok()?;
    let mut footer = [0u8; 24];
    reader.read_exact(&mut footer).ok()?;
    if &footer[8..24] != b"APK Sig Block 42" {
        return None;
    }
    let block_size = u64::from_le_bytes(footer[0..8].try_into().ok()?);
    if !(24..=16 * 1024 * 1024).contains(&block_size) || cd_offset < block_size + 8 {
        return None;
    }
    let block_start = cd_offset - block_size - 8;
    reader.seek(SeekFrom::Start(block_start)).ok()?;
    let total_read = (block_size as usize) + 8;
    let mut block = vec![0u8; total_read];
    reader.read_exact(&mut block).ok()?;
    let head_size = u64::from_le_bytes(block[0..8].try_into().ok()?);
    if head_size != block_size {
        return None;
    }

    let pairs_end = block.len().saturating_sub(24);
    let mut pos = 8usize;
    while pos + 12 <= pairs_end {
        let pair_len = u64::from_le_bytes(block[pos..pos + 8].try_into().ok()?) as usize;
        pos += 8;
        if pair_len < 4 || pos + pair_len > pairs_end {
            break;
        }
        let scheme_id = read_u32_le(&block, pos)?;
        // APK Signature Scheme v2 (0x7109871a), v3 (0xf05368c0), v3.1 (0x1b93ad61)
        if matches!(scheme_id, 0x7109_871A | 0xF053_68C0 | 0x1B93_AD61) {
            let value = &block[pos + 4..pos + pair_len];
            let mut v_off = 0usize;
            if let Some(signers) = read_len_prefixed_slice(value, &mut v_off) {
                let mut s_off = 0usize;
                if let Some(first_signer) = read_len_prefixed_slice(&signers, &mut s_off) {
                    let mut fs_off = 0usize;
                    if let Some(signed_data) = read_len_prefixed_slice(&first_signer, &mut fs_off) {
                        let mut sd_off = 0usize;
                        // Skip digests prefix, then read certificates sequence
                        if read_len_prefixed_slice(&signed_data, &mut sd_off).is_some() {
                            if let Some(certs) = read_len_prefixed_slice(&signed_data, &mut sd_off)
                            {
                                let mut c_off = 0usize;
                                if let Some(first_cert_der) =
                                    read_len_prefixed_slice(&certs, &mut c_off)
                                {
                                    if !first_cert_der.is_empty() {
                                        return Some(format_sha256_colon_hex(&first_cert_der));
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        pos += pair_len;
    }
    None
}

pub fn inspect_single_apk<R: Read + Seek>(
    mut reader: R,
    format_label: &str,
) -> Result<PackageMetadata> {
    let mut sig_sha256 = extract_v2_v3_signing_block_sha256(&mut reader);
    reader.seek(SeekFrom::Start(0))?;

    let mut zip = ZipArchive::new(reader).context("invalid APK zip structure")?;
    let mut abis = BTreeSet::new();
    let mut supports_16kb_pages = true;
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
            if let Some((abi, file_rest)) = rest.split_once('/') {
                abis.insert(abi.to_string());
                if file_rest.ends_with(".so") && (abi == "arm64-v8a" || abi == "x86_64") {
                    let prefix = read_so_prefix_for_elf_headers(&mut entry)?;
                    if !check_elf64_16kb_page_alignment(&prefix) {
                        supports_16kb_pages = false;
                    }
                }
            }
        } else if sig_sha256.is_none()
            && name.starts_with("META-INF/")
            && (name.ends_with(".RSA") || name.ends_with(".DSA") || name.ends_with(".EC"))
        {
            let mut cert = Vec::new();
            entry.read_to_end(&mut cert)?;
            sig_sha256 = Some(format_sha256_colon_hex(&cert));
        } else if (name.contains("ic_launcher") || name.contains("app_icon"))
            && name.ends_with(".png")
        {
            let sz = entry.size() as usize;
            if sz > 0
                && sz < 512 * 1024
                && best_icon.as_ref().map_or(true, |(prev, _)| sz > *prev)
            {
                let mut png = Vec::with_capacity(sz);
                entry.read_to_end(&mut png)?;
                best_icon = Some((sz, png));
            }
        }
    }

    let manifest = manifest_bytes.ok_or_else(|| anyhow!("AndroidManifest.xml missing in APK"))?;
    let parsed = parse_binary_axml(&manifest)?;

    // Sort ABIs following canonical priority order: arm64-v8a, armeabi-v7a, x86_64, x86
    let priority = ["arm64-v8a", "armeabi-v7a", "x86_64", "x86"];
    let mut sorted_abis: Vec<String> = abis.into_iter().collect();
    sorted_abis.sort_by(|a, b| {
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

    Ok(PackageMetadata {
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
        split_apk_names: vec!["base.apk".to_string()],
        obb_files: Vec::new(),
        sha256_fingerprint: sig_sha256.clone(),
        signature_sha256: sig_sha256,
        icon_png_b64: best_icon
            .map(|(_, bytes)| base64::engine::general_purpose::STANDARD.encode(bytes)),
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
    data.get(off..off + 2)
        .map(|b| u16::from_le_bytes([b[0], b[1]]))
}

fn read_u32_le(data: &[u8], off: usize) -> Option<u32> {
    data.get(off..off + 4)
        .map(|b| u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
}

/// Parses compiled Android Binary XML (`RES_XML_TYPE = 0x0003`) string pool & start-element chunks.
pub fn parse_binary_axml(data: &[u8]) -> Result<AxmlParsed> {
    let magic = read_u16_le(data, 0).ok_or_else(|| anyhow!("truncated AXML"))?;
    if magic != 0x0003 {
        return Err(anyhow!(
            "not a binary AndroidManifest.xml (type=0x{magic:04X})"
        ));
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
}
