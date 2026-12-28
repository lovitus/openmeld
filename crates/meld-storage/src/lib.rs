use bytes::Bytes;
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

/// Extracts 4–8 digit verification / OTP codes from incoming Android SMS or app notifications.
pub fn extract_otp_verification_code(title: &str, body: &str) -> Option<String> {
    let combined = format!("{title} {body}");
    let keywords = [
        "验证码",
        "校验码",
        "动态码",
        "确认码",
        "code",
        "Code",
        "CODE",
        "OTP",
        "otp",
        "verification",
        "Verification",
        "passcode",
        "PIN",
    ];
    if !keywords.iter().any(|kw| combined.contains(kw)) {
        return None;
    }

    let bytes = combined.as_bytes();
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i].is_ascii_digit() {
            let start = i;
            while i < bytes.len() && bytes[i].is_ascii_digit() {
                i += 1;
            }
            let len = i - start;
            if (4..=8).contains(&len) {
                // Skip obvious 4-digit years like 2026 followed by '-' or '/'
                let next_ch = bytes.get(i).copied().unwrap_or(b' ');
                if !(len == 4 && &combined[start..i] >= "2020" && &combined[start..i] <= "2035" && (next_ch == b'-' || next_ch == b'/')) {
                    return Some(combined[start..i].to_string());
                }
            }
        } else {
            i += 1;
        }
    }
    None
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

impl BoundedVfsCache {
    pub fn new(max_block_bytes: usize, dir_ttl: Duration) -> Self {
        Self {
            max_block_bytes,
            dir_ttl,
            inner: Mutex::new(VfsCacheInner::default()),
        }
    }

    pub fn put_dir(&self, path: String, entries: Vec<FsEntry>) {
        let mut g = self.inner.lock();
        if g.dirs.len() >= 1024 {
            g.dirs.clear();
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
    }

    pub fn put_block(&self, path: String, offset: u64, data: Bytes) {
        if data.len() > self.max_block_bytes {
            return;
        }
        let mut g = self.inner.lock();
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
    fn otp_extractor_finds_verification_codes_accurately() {
        assert_eq!(
            extract_otp_verification_code("短信", "【OpenMeld】您的登录验证码为 839204，5分钟内有效。"),
            Some("839204".to_string())
        );
        assert_eq!(
            extract_otp_verification_code("GitHub", "Your GitHub verification code is 491028"),
            Some("491028".to_string())
        );
        assert_eq!(
            extract_otp_verification_code("天气提醒", "今天最高气温 26 度"),
            None
        );
    }

    #[test]
    fn vfs_cache_strictly_enforces_memory_cap() {
        let cache = BoundedVfsCache::new(1024, Duration::from_secs(10));
        for i in 0..10 {
            cache.put_block("/sdcard/DCIM/a.mp4".into(), i * 256, Bytes::from(vec![1u8; 256]));
        }
        assert!(cache.current_memory_bytes() <= 1024);
    }
}
