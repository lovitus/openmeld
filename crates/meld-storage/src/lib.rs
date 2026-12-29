use bytes::Bytes;
pub use meld_protocol::{ConnectCode, DecodedConnectCode};
use meld_protocol::FsEntry;
use parking_lot::Mutex;
use std::collections::{HashMap, VecDeque};
use std::time::{Duration, Instant};

/// Filters Windows & macOS desktop metadata junk files from ever polluting Android storage
/// (matching Finder `.DS_Store` and Explorer `desktop.ini` / `Thumbs.db` filtering).
pub fn should_ignore_os_metadata_file(filename: &str) -> bool {
    let lower = filename.to_ascii_lowercase();
    matches!(
        lower.as_str(),
        ".ds_store"
            | "desktop.ini"
            | "thumbs.db"
            | "ehthumbs.db"
            | "ehthumbs_vista.db"
            | ".spotlight-v100"
            | ".trashes"
            | ".fseventsd"
    ) || filename.starts_with("._")
        || lower.starts_with("$recycle.bin")
}

const OTP_KEYWORDS_EXACT: &[&str] = &[
    "验证码",
    "校验码",
    "动态码",
    "确认码",
    "安全码",
    "认证码",
    "授权码",
    "随机码",
    "登录码",
    "短信码",
    "口令",
    "驗證碼",
    "校驗碼",
    "動態碼",
    "確認碼",
    "安全碼",
    "認證碼",
    "授權碼",
    "登入碼",
    "認証コード",
    "確認コード",
    "인증번호",
];

const OTP_KEYWORDS_ASCII_LOWER: &[&str] = &[
    "verification",
    "verify",
    "passcode",
    "one-time",
    "security code",
    "login code",
    "sign-in code",
    "auth code",
    "otp",
    "code",
    "pin",
    "2fa",
    "mfa",
];

fn is_ascii_word_char(b: u8) -> bool {
    b.is_ascii_alphanumeric() || b == b'_'
}

fn find_keyword_positions(text: &str) -> Vec<usize> {
    let mut positions = Vec::new();
    for kw in OTP_KEYWORDS_EXACT {
        let mut search_from = 0;
        while let Some(rel) = text[search_from..].find(kw) {
            let abs = search_from + rel;
            positions.push(abs);
            search_from = abs + kw.len();
        }
    }

    let lower = text.to_ascii_lowercase();
    let lower_bytes = lower.as_bytes();
    for kw in OTP_KEYWORDS_ASCII_LOWER {
        let mut search_from = 0;
        while let Some(rel) = lower[search_from..].find(kw) {
            let abs = search_from + rel;
            let end = abs + kw.len();
            let left_ok = abs == 0 || !is_ascii_word_char(lower_bytes[abs - 1]);
            let right_ok = end >= lower_bytes.len() || !is_ascii_word_char(lower_bytes[end]);
            if left_ok && right_ok {
                positions.push(abs);
            }
            search_from = end;
        }
    }
    positions
}

fn compute_url_spans(text: &str) -> Vec<(usize, usize)> {
    let lower = text.to_ascii_lowercase();
    let bytes = text.as_bytes();
    let mut spans = Vec::new();
    for prefix in ["http://", "https://", "www.", "tel:", "mailto:"] {
        let mut from = 0;
        while let Some(rel) = lower[from..].find(prefix) {
            let start = from + rel;
            let mut end = start + prefix.len();
            while end < bytes.len() && !bytes[end].is_ascii_whitespace() {
                end += 1;
            }
            spans.push((start, end));
            from = end;
        }
    }
    spans
}

fn is_followed_by_percent_or_storage_unit(text: &str, end: usize) -> bool {
    let rest = &text[end..];
    let trimmed = rest.trim_start_matches([' ', '\t']);
    if trimmed.starts_with('%') || trimmed.starts_with('％') {
        return true;
    }
    let bytes = trimmed.as_bytes();
    let upper3: Vec<u8> = bytes.iter().take(4).map(|b| b.to_ascii_uppercase()).collect();
    for unit in [
        &b"KIB"[..],
        &b"MIB"[..],
        &b"GIB"[..],
        &b"TIB"[..],
        &b"KB"[..],
        &b"MB"[..],
        &b"GB"[..],
        &b"TB"[..],
        &b"B"[..],
    ] {
        if upper3.starts_with(unit) {
            let next_b = bytes.get(unit.len()).copied();
            if next_b.map_or(true, |b| !is_ascii_word_char(b)) {
                return true;
            }
        }
    }
    false
}

fn looks_like_date_or_year(text: &str, start: usize, end: usize) -> bool {
    let slice = &text[start..end];
    let bytes = text.as_bytes();
    let prev = if start > 0 { Some(bytes[start - 1]) } else { None };
    let next = bytes.get(end).copied();

    if slice.len() == 4 {
        if let Ok(year) = slice.parse::<u32>() {
            if (1970..=2099).contains(&year) {
                if matches!(next, Some(b'-' | b'/' | b'.'))
                    || matches!(prev, Some(b'-' | b'/' | b'.'))
                    || text[end..].starts_with('年')
                {
                    return true;
                }
            }
        }
    }
    // HH:MM or port after ':'
    if prev == Some(b':') && (slice.len() == 4 || slice.len() == 5) {
        // Distinguish "Code:839204" / "code: 1234" vs "127.0.0.1:8080" or "12:3456"
        if start >= 2 && bytes[start - 2].is_ascii_digit() {
            return true;
        }
    }
    false
}

fn looks_like_phone_number_segment(text: &str, start: usize, end: usize) -> bool {
    let bytes = text.as_bytes();
    let seg_len = end - start;

    // Preceded by `+digits-` / `(digits) ` / `digits-` (e.g., +1-800-555-0199, (415) 555-2671, 010-88886666, 138-1234-5678)
    if start > 0 && matches!(bytes[start - 1], b'-' | b' ') {
        let sep = bytes[start - 1];
        let mut p = start - 1;
        if sep == b' ' && p > 0 && bytes[p - 1] == b')' {
            p -= 1;
            let mut d = 0usize;
            while p > 0 && bytes[p - 1].is_ascii_digit() {
                p -= 1;
                d += 1;
            }
            if d >= 2 && p > 0 && bytes[p - 1] == b'(' {
                return true;
            }
        } else if sep == b'-' {
            let mut d = 0usize;
            while p > 0 && bytes[p - 1].is_ascii_digit() {
                p -= 1;
                d += 1;
            }
            if d >= 2 && (d + seg_len >= 7) {
                return true;
            }
        }
    }

    // Followed by `-digits` forming a phone number (e.g., 800-555-0199 or 555-0199)
    if bytes.get(end) == Some(&b'-') {
        let mut q = end + 1;
        let mut d = 0usize;
        while q < bytes.len() && bytes[q].is_ascii_digit() {
            q += 1;
            d += 1;
        }
        if d >= 3 && (seg_len + d >= 7) {
            return true;
        }
    }

    // Preceded immediately by '+' (international prefix like +8613800 -> if 4..8 digits e.g. +8522345)
    if start > 0 && bytes[start - 1] == b'+' {
        return true;
    }

    false
}

/// Extracts all valid 4–8 digit OTP / verification codes from notification texts following
/// OpenMeld's verification-code extraction rules:
/// - Requires verification keywords in context
/// - Enforces `(?<![A-Za-z_\d])\d{4,8}(?![A-Za-z_\d])` ASCII word boundaries (preserving CJK adjacency like `验证码839204`)
/// - Rejects `%` / `％` and `B` / `KB` / `MB` / `GB` / `TB` / `KiB` / `MiB` / `GiB` / `TiB` units
/// - Rejects URLs, years/dates, hex `#123456`, decimals `3.1415`, and phone numbers.
pub fn extract_otp_codes(texts: &[&str], limit: usize) -> Vec<String> {
    if limit == 0 || texts.is_empty() {
        return Vec::new();
    }
    let combined = texts.join(" ");
    let kw_positions = find_keyword_positions(&combined);
    if kw_positions.is_empty() {
        return Vec::new();
    }

    let url_spans = compute_url_spans(&combined);
    let bytes = combined.as_bytes();
    let mut candidates: Vec<(usize, String)> = Vec::new();

    let mut i = 0usize;
    while i < bytes.len() {
        if bytes[i].is_ascii_digit() {
            let start = i;
            while i < bytes.len() && bytes[i].is_ascii_digit() {
                i += 1;
            }
            let end = i;
            let len = end - start;
            if !(4..=8).contains(&len) {
                continue;
            }

            // (?<![A-Za-z_\d]) and not hex/decimal/handle (`#`, `.`, `@`, `/`)
            if start > 0 {
                let prev = bytes[start - 1];
                if is_ascii_word_char(prev) || matches!(prev, b'#' | b'@' | b'/') {
                    continue;
                }
                if prev == b'.' && start >= 2 && bytes[start - 2].is_ascii_digit() {
                    continue;
                }
            }

            // (?![A-Za-z_\d]) and not decimal fraction
            if end < bytes.len() {
                let next = bytes[end];
                if is_ascii_word_char(next) {
                    continue;
                }
                if next == b'.' && bytes.get(end + 1).map_or(false, |b| b.is_ascii_digit()) {
                    continue;
                }
            }

            // Reject matches inside URLs
            if url_spans.iter().any(|&(u_start, u_end)| start >= u_start && end <= u_end) {
                continue;
            }

            // Reject `%`, `％`, `B`, `KB`, `MB`, `GB`, `TB`, `KiB`, `MiB`, `GiB`, `TiB`
            if is_followed_by_percent_or_storage_unit(&combined, end) {
                continue;
            }

            // Reject years / dates / phone numbers
            if looks_like_date_or_year(&combined, start, end)
                || looks_like_phone_number_segment(&combined, start, end)
            {
                continue;
            }

            let min_dist = kw_positions
                .iter()
                .map(|&kp| start.abs_diff(kp))
                .min()
                .unwrap_or(usize::MAX);
            // Require candidate to be reasonably near a verification keyword (within 160 bytes)
            if min_dist <= 160 {
                let code = combined[start..end].to_string();
                if !candidates.iter().any(|(_, existing)| existing == &code) {
                    candidates.push((min_dist, code));
                }
            }
        } else {
            i += 1;
        }
    }

    candidates.sort_by_key(|(dist, _)| *dist);
    candidates
        .into_iter()
        .take(limit)
        .map(|(_, code)| code)
        .collect()
}

/// Extracts the primary 4–8 digit verification / OTP code from incoming Android SMS or app notifications.
pub fn extract_otp_verification_code(title: &str, body: &str) -> Option<String> {
    extract_otp_codes(&[title, body], 1).into_iter().next()
}

struct CachedDir {
    entries: Vec<FsEntry>,
    inserted_at: Instant,
}

struct CachedBlock {
    key: (String, u64),
    data: Bytes,
}

/// Strictly bounded virtual filesystem cache for 24/7 operation without unbounded memory growth.
pub struct BoundedVfsCache {
    max_block_bytes: usize,
    dir_ttl: Duration,
    inner: Mutex<VfsCacheInner>,
}

#[derive(Default)]
struct VfsCacheInner {
    dirs: HashMap<String, CachedDir>,
    blocks: VecDeque<CachedBlock>,
    current_block_bytes: usize,
}

impl VfsCacheInner {
    fn shrink_if_oversized(&mut self) {
        if self.dirs.is_empty() {
            if self.dirs.capacity() > 0 {
                self.dirs.shrink_to(0);
            }
        } else if self.dirs.capacity() > 64 && self.dirs.len() * 4 < self.dirs.capacity() {
            self.dirs.shrink_to(self.dirs.len().max(16));
        }

        if self.blocks.is_empty() {
            if self.blocks.capacity() > 0 {
                self.blocks.shrink_to(0);
            }
        } else if self.blocks.capacity() > 64 && self.blocks.len() * 4 < self.blocks.capacity() {
            self.blocks.shrink_to(self.blocks.len().max(16));
        }
    }
}

impl BoundedVfsCache {
    /// Creates an empty bounded VFS cache with zero eager heap allocation at idle.
    pub fn new(max_block_bytes: usize, dir_ttl: Duration) -> Self {
        Self {
            max_block_bytes,
            dir_ttl,
            inner: Mutex::new(VfsCacheInner::default()),
        }
    }

    pub fn clear(&self) {
        let mut g = self.inner.lock();
        g.dirs.clear();
        g.blocks.clear();
        g.current_block_bytes = 0;
        g.shrink_if_oversized();
    }

    pub fn put_dir(&self, path: String, entries: Vec<FsEntry>) {
        let mut g = self.inner.lock();
        if g.dirs.len() >= 1024 && !g.dirs.contains_key(&path) {
            let ttl = self.dir_ttl;
            g.dirs.retain(|_, v| v.inserted_at.elapsed() <= ttl);
            if g.dirs.len() >= 1024 {
                if let Some(oldest_key) = g
                    .dirs
                    .iter()
                    .min_by_key(|(_, v)| v.inserted_at)
                    .map(|(k, _)| k.clone())
                {
                    g.dirs.remove(&oldest_key);
                }
            }
        }
        g.dirs.insert(
            path,
            CachedDir {
                entries,
                inserted_at: Instant::now(),
            },
        );
    }

    pub fn get_dir(&self, path: &str) -> Option<Vec<FsEntry>> {
        let mut g = self.inner.lock();
        if let Some(item) = g.dirs.get(path) {
            if item.inserted_at.elapsed() <= self.dir_ttl {
                return Some(item.entries.clone());
            }
        }
        g.dirs.remove(path);
        g.shrink_if_oversized();
        None
    }

    pub fn invalidate_path(&self, path: &str) {
        let mut g = self.inner.lock();
        g.dirs.remove(path);
        if let Some((parent, _)) = path.rsplit_once('/') {
            let parent_norm = if parent.is_empty() { "/" } else { parent };
            g.dirs.remove(parent_norm);
        }
        let mut freed = 0usize;
        g.blocks.retain(|b| {
            if b.key.0 == path {
                freed += b.data.len();
                false
            } else {
                true
            }
        });
        g.current_block_bytes = g.current_block_bytes.saturating_sub(freed);
        g.shrink_if_oversized();
    }

    pub fn put_block(&self, path: String, offset: u64, data: Bytes) {
        if data.len() > self.max_block_bytes {
            return;
        }
        let mut g = self.inner.lock();
        let mut replaced_bytes = 0usize;
        g.blocks.retain(|b| {
            if b.key.0 == path && b.key.1 == offset {
                replaced_bytes += b.data.len();
                false
            } else {
                true
            }
        });
        g.current_block_bytes = g.current_block_bytes.saturating_sub(replaced_bytes);

        while g.current_block_bytes + data.len() > self.max_block_bytes {
            if let Some(evicted) = g.blocks.pop_front() {
                g.current_block_bytes = g.current_block_bytes.saturating_sub(evicted.data.len());
            } else {
                break;
            }
        }
        g.current_block_bytes += data.len();
        g.blocks.push_back(CachedBlock {
            key: (path, offset),
            data,
        });
        g.shrink_if_oversized();
    }

    pub fn get_block(&self, path: &str, offset: u64) -> Option<Bytes> {
        let g = self.inner.lock();
        g.blocks
            .iter()
            .find(|b| b.key.0 == path && b.key.1 == offset)
            .map(|b| b.data.clone())
    }

    pub fn current_memory_bytes(&self) -> usize {
        self.inner.lock().current_block_bytes
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn metadata_junk_filter_catches_windows_and_macos_files() {
        assert!(should_ignore_os_metadata_file("desktop.ini"));
        assert!(should_ignore_os_metadata_file("Thumbs.db"));
        assert!(should_ignore_os_metadata_file(".DS_Store"));
        assert!(should_ignore_os_metadata_file("._IMG_0001.JPG"));
        assert!(!should_ignore_os_metadata_file("IMG_0001.JPG"));
    }

    #[test]
    fn otp_extractor_matches_verification_codes_and_rejects_units_urls_years_phones() {
        assert_eq!(
            extract_otp_verification_code("短信", "【OpenMeld】您的登录验证码839204，5分钟内有效。"),
            Some("839204".to_string())
        );
        assert_eq!(
            extract_otp_verification_code("GitHub", "Your GitHub verification code is 491028"),
            Some("491028".to_string())
        );
        // Reject %, storage units (KB/MB/GB/KiB/B), URLs, years, and phone numbers
        assert_eq!(
            extract_otp_verification_code(
                "Security alert",
                "Verification progress 1000% downloaded 2048 MB (4096 KiB) on 2026-12-28 via https://example.com/code/738291 or call 415-555-2671. Your OTP is 918273."
            ),
            Some("918273".to_string())
        );
        assert_eq!(
            extract_otp_verification_code("Download", "Code package 4096KB (1000%)"),
            None
        );
        assert_eq!(
            extract_otp_verification_code("天气提醒", "今天最高气温 26 度"),
            None
        );
    }

    #[test]
    fn connect_code_base32_luhn_mod_32_roundtrip_and_tamper_detection() {
        let generated = ConnectCode::encode(0x9A_BCDE_F012, 132);
        assert_eq!(generated.normalized.len(), 12);
        assert_eq!(generated.grouped.len(), 14);
        assert_eq!(generated.encoded_ticket.len(), 8);

        // Input with lowercase, hyphens, spaces, and ambiguous 'i'/'l' for '1'
        let messy = generated.grouped.to_ascii_lowercase().replace('1', "l");
        let decoded = ConnectCode::decode(&format!("  {messy} ")).expect("valid connect code");
        assert_eq!(decoded.ticket, 0x9A_BCDE_F012);
        assert_eq!(decoded.version_code, 132);
        assert_eq!(decoded.encoded_ticket, generated.encoded_ticket);

        // Flip last check character -> Luhn-mod-32 must reject
        let mut bad = generated.normalized.into_bytes();
        bad[11] = if bad[11] == b'A' { b'B' } else { b'A' };
        let bad_str = String::from_utf8(bad).unwrap();
        assert!(ConnectCode::decode(&bad_str).is_none());

        let rand_code = ConnectCode::generate(300);
        assert!(ConnectCode::is_valid(&rand_code.grouped));
    }

    #[test]
    fn vfs_cache_strictly_enforces_memory_cap() {
        let cache = BoundedVfsCache::new(1024, Duration::from_secs(10));
        assert_eq!(cache.current_memory_bytes(), 0);
        for i in 0..10 {
            cache.put_block("/sdcard/DCIM/a.mp4".into(), i * 256, Bytes::from(vec![1u8; 256]));
        }
        assert!(cache.current_memory_bytes() <= 1024);
        cache.clear();
        assert_eq!(cache.current_memory_bytes(), 0);
    }
}
