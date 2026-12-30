use bytes::{Buf, BufMut, Bytes, BytesMut};
use rand::Rng;
use serde::{Deserialize, Serialize};
use thiserror::Error;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

pub const WIRE_MAGIC: u16 = 0x4F4D; // "OM"
pub const MAX_FRAME_SIZE: usize = 32 * 1024 * 1024; // 32 MiB hard safety cap

fn default_true() -> bool {
    true
}

fn default_neg_one() -> i32 {
    -1
}

fn deserialize_null_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    T: Default + Deserialize<'de>,
    D: serde::Deserializer<'de>,
{
    let opt = Option::<T>::deserialize(deserializer)?;
    Ok(opt.unwrap_or_default())
}

#[derive(Debug, Error)]
pub enum ProtocolError {
    #[error("invalid wire magic: 0x{0:04X}")]
    InvalidMagic(u16),
    #[error("unknown frame type: 0x{0:02X}")]
    UnknownFrameType(u8),
    #[error("frame size {0} exceeds max {MAX_FRAME_SIZE}")]
    FrameTooLarge(usize),
    #[error("truncated binary header")]
    TruncatedHeader,
    #[error("I/O error: {0}")]
    Io(#[from] std::io::Error),
    #[error("JSON serialization error: {0}")]
    Json(#[from] serde_json::Error),
}

#[repr(u8)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FrameType {
    ControlJson = 0x01,
    VideoH264 = 0x02,
    AudioPcm = 0x03,
    InputFast = 0x04,
    FileChunk = 0x05,
    CameraH264 = 0x06,
    WidgetFrame = 0x07,
    Ping = 0x08,
    Pong = 0x09,
    CallAudioPcm = 0x0A,
}

impl TryFrom<u8> for FrameType {
    type Error = ProtocolError;

    fn try_from(value: u8) -> Result<Self, Self::Error> {
        match value {
            0x01 => Ok(Self::ControlJson),
            0x02 => Ok(Self::VideoH264),
            0x03 => Ok(Self::AudioPcm),
            0x04 => Ok(Self::InputFast),
            0x05 => Ok(Self::FileChunk),
            0x06 => Ok(Self::CameraH264),
            0x07 => Ok(Self::WidgetFrame),
            0x08 => Ok(Self::Ping),
            0x09 => Ok(Self::Pong),
            0x0A => Ok(Self::CallAudioPcm),
            other => Err(ProtocolError::UnknownFrameType(other)),
        }
    }
}

#[derive(Debug, Clone)]
pub struct WireFrame {
    pub frame_type: FrameType,
    pub payload: Bytes,
}

impl WireFrame {
    pub fn control(msg: &ControlMessage) -> Result<Self, ProtocolError> {
        let json = serde_json::to_vec(msg)?;
        Ok(Self {
            frame_type: FrameType::ControlJson,
            payload: Bytes::from(json),
        })
    }

    pub fn raw_control_json(raw_json: impl Into<Bytes>) -> Self {
        Self {
            frame_type: FrameType::ControlJson,
            payload: raw_json.into(),
        }
    }

    pub fn encode(&self) -> Bytes {
        let mut buf = BytesMut::with_capacity(7 + self.payload.len());
        self.encode_into(&mut buf);
        buf.freeze()
    }

    /// Appends the 7-byte `0x4F4D` outer header and payload contiguously into `dst`
    /// so callers can flush single or batched frames in a single atomic `write_all` syscall.
    #[inline]
    pub fn encode_into(&self, dst: &mut BytesMut) {
        dst.reserve(7 + self.payload.len());
        dst.put_u16(WIRE_MAGIC);
        dst.put_u8(self.frame_type as u8);
        dst.put_u32(self.payload.len() as u32);
        dst.extend_from_slice(&self.payload);
    }

    pub async fn read_from<R: AsyncRead + Unpin>(reader: &mut R) -> Result<Self, ProtocolError> {
        let mut header = [0u8; 7];
        reader.read_exact(&mut header).await?;
        let magic = u16::from_be_bytes([header[0], header[1]]);
        if magic != WIRE_MAGIC {
            return Err(ProtocolError::InvalidMagic(magic));
        }
        let frame_type = FrameType::try_from(header[2])?;
        let len = u32::from_be_bytes([header[3], header[4], header[5], header[6]]) as usize;
        if len > MAX_FRAME_SIZE {
            return Err(ProtocolError::FrameTooLarge(len));
        }
        let mut payload = vec![0u8; len];
        if len > 0 {
            reader.read_exact(&mut payload).await?;
        }
        Ok(Self {
            frame_type,
            payload: Bytes::from(payload),
        })
    }

    pub async fn write_to<W: AsyncWrite + Unpin>(&self, writer: &mut W) -> Result<(), ProtocolError> {
        let encoded = self.encode();
        writer.write_all(&encoded).await?;
        Ok(())
    }
}

/// Binary Video Frame Header: [display_id: i32][pts_us: i64][flags: u8][width: u16][height: u16][nal...]
#[derive(Debug, Clone)]
pub struct VideoFrameHeader {
    pub display_id: i32,
    pub pts_us: i64,
    pub is_keyframe: bool,
    pub is_config: bool,
    pub width: u16,
    pub height: u16,
}

impl VideoFrameHeader {
    pub const LEN: usize = 17;

    pub fn parse(mut payload: Bytes) -> Result<(Self, Bytes), ProtocolError> {
        if payload.len() < Self::LEN {
            return Err(ProtocolError::TruncatedHeader);
        }
        let display_id = payload.get_i32();
        let pts_us = payload.get_i64();
        let flags = payload.get_u8();
        let width = payload.get_u16();
        let height = payload.get_u16();
        Ok((
            Self {
                display_id,
                pts_us,
                is_keyframe: (flags & 0x01) != 0,
                is_config: (flags & 0x02) != 0,
                width,
                height,
            },
            payload,
        ))
    }
}

/// Binary Audio Frame Header: [sample_rate: u32][channels: u8][encoding: u8][pts_us: i64][pcm...]
#[derive(Debug, Clone)]
pub struct AudioFrameHeader {
    pub sample_rate: u32,
    pub channels: u8,
    pub encoding: u8, // 0 = PCM16LE, 1 = Opus
    pub pts_us: i64,
}

impl AudioFrameHeader {
    pub const LEN: usize = 14;

    pub fn parse(mut payload: Bytes) -> Result<(Self, Bytes), ProtocolError> {
        if payload.len() < Self::LEN {
            return Err(ProtocolError::TruncatedHeader);
        }
        let sample_rate = payload.get_u32();
        let channels = payload.get_u8();
        let encoding = payload.get_u8();
        let pts_us = payload.get_i64();
        Ok((
            Self {
                sample_rate,
                channels,
                encoding,
                pts_us,
            },
            payload,
        ))
    }
}

/// Bidirectional 16 kHz Mono PCM16LE Call Audio Frame Header (`FrameType::CallAudioPcm = 0x0A`):
/// `[direction: u8 (0 = Downlink Phone->PC, 1 = Uplink PC->Phone)][pts_us: i64_be][pcm16le...]`
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CallAudioFrameHeader {
    pub direction: u8, // 0 = Downlink (Phone -> PC), 1 = Uplink (PC -> Phone)
    pub pts_us: i64,
}

impl CallAudioFrameHeader {
    pub const LEN: usize = 9;
    pub const DIRECTION_DOWNLINK: u8 = 0;
    pub const DIRECTION_UPLINK: u8 = 1;

    pub fn parse(mut payload: Bytes) -> Result<(Self, Bytes), ProtocolError> {
        if payload.len() < Self::LEN {
            return Err(ProtocolError::TruncatedHeader);
        }
        let direction = payload.get_u8();
        let pts_us = payload.get_i64();
        Ok((Self { direction, pts_us }, payload))
    }

    pub fn encode_frame(&self, pcm16le: &[u8]) -> WireFrame {
        let mut buf = BytesMut::with_capacity(Self::LEN + pcm16le.len());
        buf.put_u8(self.direction);
        buf.put_i64(self.pts_us);
        buf.extend_from_slice(pcm16le);
        WireFrame {
            frame_type: FrameType::CallAudioPcm,
            payload: buf.freeze(),
        }
    }
}

/// Binary Fast Input Packet (43 bytes) for zero-allocation touch, pinch, scroll, key, system edge gesture, and hover.
#[derive(Debug, Clone, Copy, Default, Serialize, Deserialize)]
pub struct FastInputEvent {
    #[serde(default)]
    pub kind: u8, // 0 = Touch, 1 = Scroll, 2 = Key, 3 = Pinch, 4 = SystemEdgeGesture, 5 = Hover
    #[serde(default)]
    pub display_id: i32,
    #[serde(default)]
    pub action: u8, // 0 = Down/Begin, 1 = Up/End, 2 = Move/Change, 3 = Cancel
    #[serde(default)]
    pub pointer_count: u8,
    #[serde(default)]
    pub x1: f32,
    #[serde(default)]
    pub y1: f32,
    #[serde(default)]
    pub x2: f32,
    #[serde(default)]
    pub y2: f32,
    #[serde(default)]
    pub scroll_x: f32,
    #[serde(default)]
    pub scroll_y: f32,
    #[serde(default)]
    pub keycode: i32,
    #[serde(default)]
    pub meta_state: i32,
    #[serde(default)]
    pub timing_us: u32,
}

impl FastInputEvent {
    pub const LEGACY_PAYLOAD_LEN: usize = 39;
    pub const PAYLOAD_LEN: usize = 43;
    pub const WIRE_FRAME_LEN: usize = 7 + Self::PAYLOAD_LEN; // 50-byte atomic wire packet

    /// Returns true ONLY when this fast-input packet is an in-place coalesceable pointer/gesture
    /// Move (`kind` in Touch=0, Pinch=3, SystemEdgeGesture=4 with `action == 2`) or Hover (`kind == 5`).
    /// `Down` (`action == 0`), `Up` (`action == 1`), `Cancel` (`action == 3`), `Scroll` (`kind == 1`),
    /// and `Key` (`kind == 2`) are NEVER coalesced or dropped.
    #[inline]
    pub fn is_coalesceable_move_or_hover(&self) -> bool {
        (matches!(self.kind, 0 | 3 | 4) && self.action == 2) || self.kind == 5
    }

    /// Encodes the 43-byte Big-Endian `InputFast` payload directly onto the stack with zero heap allocation.
    #[inline]
    pub fn to_payload_bytes(&self) -> [u8; Self::PAYLOAD_LEN] {
        let mut out = [0u8; Self::PAYLOAD_LEN];
        out[0] = self.kind;
        out[1..5].copy_from_slice(&self.display_id.to_be_bytes());
        out[5] = self.action;
        out[6] = self.pointer_count;
        out[7..11].copy_from_slice(&self.x1.to_be_bytes());
        out[11..15].copy_from_slice(&self.y1.to_be_bytes());
        out[15..19].copy_from_slice(&self.x2.to_be_bytes());
        out[19..23].copy_from_slice(&self.y2.to_be_bytes());
        out[23..27].copy_from_slice(&self.scroll_x.to_be_bytes());
        out[27..31].copy_from_slice(&self.scroll_y.to_be_bytes());
        out[31..35].copy_from_slice(&self.keycode.to_be_bytes());
        out[35..39].copy_from_slice(&self.meta_state.to_be_bytes());
        out[39..43].copy_from_slice(&self.timing_us.to_be_bytes());
        out
    }

    /// Encodes the complete 50-byte `0x4F4D` outer header + 43-byte `InputFast` payload into a single
    /// stack array (`[u8; 50]`) for zero-allocation, single-syscall socket transmission.
    #[inline]
    pub fn to_wire_bytes(&self) -> [u8; Self::WIRE_FRAME_LEN] {
        let mut out = [0u8; Self::WIRE_FRAME_LEN];
        out[0..2].copy_from_slice(&WIRE_MAGIC.to_be_bytes());
        out[2] = FrameType::InputFast as u8;
        out[3..7].copy_from_slice(&(Self::PAYLOAD_LEN as u32).to_be_bytes());
        out[7..Self::WIRE_FRAME_LEN].copy_from_slice(&self.to_payload_bytes());
        out
    }

    /// Appends the 50-byte atomic `InputFast` wire frame directly into `dst` without intermediate heap buffers.
    #[inline]
    pub fn encode_wire_into(&self, dst: &mut BytesMut) {
        dst.extend_from_slice(&self.to_wire_bytes());
    }

    pub fn to_wire_frame(&self) -> WireFrame {
        WireFrame {
            frame_type: FrameType::InputFast,
            payload: Bytes::copy_from_slice(&self.to_payload_bytes()),
        }
    }

    pub fn parse(mut payload: Bytes) -> Result<Self, ProtocolError> {
        if payload.len() < Self::LEGACY_PAYLOAD_LEN {
            return Err(ProtocolError::TruncatedHeader);
        }
        let kind = payload.get_u8();
        let display_id = payload.get_i32();
        let action = payload.get_u8();
        let pointer_count = payload.get_u8();
        let x1 = payload.get_f32();
        let y1 = payload.get_f32();
        let x2 = payload.get_f32();
        let y2 = payload.get_f32();
        let scroll_x = payload.get_f32();
        let scroll_y = payload.get_f32();
        let keycode = payload.get_i32();
        let meta_state = payload.get_i32();
        let timing_us = if payload.remaining() >= 4 {
            payload.get_u32()
        } else {
            0
        };
        Ok(Self {
            kind,
            display_id,
            action,
            pointer_count,
            x1,
            y1,
            x2,
            y2,
            scroll_x,
            scroll_y,
            keycode,
            meta_state,
            timing_us,
        })
    }
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CallState {
    #[default]
    Idle,
    Ringing,
    Dialing,
    Active,
    Holding,
    Ended,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CallAction {
    #[default]
    Answer,
    Decline,
    Hangup,
    Dial,
    OpenDialer,
    SendDtmf,
    SetMute,
    SetSpeaker,
    RouteToBluetooth,
    RouteToPhone,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct AppEntry {
    #[serde(default)]
    pub package_name: String,
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub launch_activity: String,
    #[serde(default)]
    pub version_name: String,
    #[serde(default)]
    pub is_system: bool,
    #[serde(default)]
    pub is_game: bool,
    #[serde(default)]
    pub icon_png_b64: Option<String>,
    #[serde(default)]
    pub user_id: i32,
    #[serde(default)]
    pub is_work_profile: bool,
    #[serde(default)]
    pub profile_name: String,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct FsEntry {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub path: String,
    #[serde(default)]
    pub is_dir: bool,
    #[serde(default)]
    pub size: u64,
    #[serde(default)]
    pub modified_ms: i64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct StorageCategory {
    #[serde(default)]
    pub category: String,
    #[serde(default)]
    pub bytes: u64,
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct LargeFileItem {
    #[serde(default)]
    pub path: String,
    #[serde(default)]
    pub bytes: u64,
    #[serde(default)]
    pub modified_ms: i64,
}

#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct StorageAppStat {
    #[serde(default)]
    pub package_name: String,
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub app_bytes: u64,
    #[serde(default)]
    pub data_bytes: u64,
    #[serde(default)]
    pub cache_bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UiNodeSummary {
    #[serde(default)]
    pub index: usize,
    #[serde(default)]
    pub class_name: String,
    #[serde(default)]
    pub resource_id: String,
    #[serde(default)]
    pub text: String,
    #[serde(default)]
    pub content_desc: String,
    #[serde(default)]
    pub clickable: bool,
    #[serde(default)]
    pub editable: bool,
    #[serde(default)]
    pub scrollable: bool,
    #[serde(default)]
    pub bounds: [i32; 4], // [left, top, right, bottom]
    #[serde(default)]
    pub long_clickable: bool,
    #[serde(default)]
    pub checkable: bool,
    #[serde(default)]
    pub checked: bool,
    #[serde(default)]
    pub focused: bool,
    #[serde(default)]
    pub selected: bool,
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default)]
    pub password: bool,
}

impl Default for UiNodeSummary {
    fn default() -> Self {
        Self {
            index: 0,
            class_name: String::new(),
            resource_id: String::new(),
            text: String::new(),
            content_desc: String::new(),
            clickable: false,
            editable: false,
            scrollable: false,
            bounds: [0, 0, 0, 0],
            long_clickable: false,
            checkable: false,
            checked: false,
            focused: false,
            selected: false,
            enabled: true,
            password: false,
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct WidgetProviderSummary {
    #[serde(default)]
    pub provider: String, // "pkg/cls"
    #[serde(default)]
    pub label: String,
    #[serde(default)]
    pub min_width_dp: i32,
    #[serde(default)]
    pub min_height_dp: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum ControlMessage {
    DesktopHello {
        #[serde(default)]
        client_name: String,
        #[serde(default)]
        platform: String,
        #[serde(default)]
        protocol_version: u32,
        #[serde(default)]
        auth_token: Option<String>,
    },
    DeviceHello {
        #[serde(default)]
        serial: String,
        #[serde(default)]
        manufacturer: String,
        #[serde(default)]
        model: String,
        #[serde(default)]
        android_release: String,
        #[serde(default)]
        sdk_int: i32,
        #[serde(default)]
        rom_flavor: String,
        #[serde(default)]
        physical_width: i32,
        #[serde(default)]
        physical_height: i32,
        #[serde(default)]
        physical_dpi: i32,
        #[serde(default)]
        supports_multi_display: bool,
        #[serde(default)]
        supports_telephony: bool,
        #[serde(default)]
        bluetooth_mac: Option<String>,
        #[serde(default)]
        phone_density_dpi: i32,
        #[serde(default)]
        corner_radius_px: i32,
        #[serde(default)]
        supports_pstn_call_audio: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        battery_level: Option<i32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        battery_charging: Option<bool>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        screen_on: Option<bool>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        keyguard_locked: Option<bool>,
    },
    // Multi-Window, Display & Flow Control
    OpenMainDisplay {
        #[serde(default)]
        max_size: i32,
        #[serde(default)]
        bitrate_bps: i32,
        #[serde(default)]
        max_fps: i32,
    },
    RotateMainDisplay,
    OpenMeldAppDisplay {
        #[serde(default, deserialize_with = "deserialize_null_default")]
        package_name: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        activity: Option<String>,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        dpi: i32,
        #[serde(default)]
        bitrate_bps: i32,
        #[serde(default)]
        pins_density: bool,
        #[serde(default)]
        user_id: i32,
    },
    ResizeVirtualDisplay {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        dpi: i32,
        #[serde(default)]
        pins_density: bool,
    },
    CloseDisplay {
        #[serde(default)]
        display_id: i32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        close_mode: Option<String>,
    },
    DisplayOpened {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        package_name: Option<String>,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        dpi: i32,
        #[serde(default)]
        is_virtual: bool,
        #[serde(default)]
        user_id: i32,
    },
    DisplayClosed {
        #[serde(default)]
        display_id: i32,
    },
    DisplayOpenFailed {
        #[serde(default, deserialize_with = "deserialize_null_default")]
        package_name: String,
        #[serde(default)]
        user_id: i32,
        #[serde(default)]
        is_virtual: bool,
        #[serde(default, deserialize_with = "deserialize_null_default")]
        error: String,
    },
    ForegroundAppChanged {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        package_name: String,
        #[serde(default)]
        label: String,
        #[serde(default)]
        user_id: i32,
    },
    FrameAck {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        cumulative_bytes: u64,
    },
    RequestSyncFrame {
        #[serde(default)]
        display_id: i32,
    },
    SetDisplayPower {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        power_on: bool,
    },
    DisplayPowerChanged {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        power_on: bool,
    },
    DeviceTelemetryChanged {
        #[serde(default = "default_neg_one")]
        battery_level: i32,
        #[serde(default)]
        battery_charging: bool,
        #[serde(default)]
        screen_on: bool,
        #[serde(default)]
        keyguard_locked: bool,
    },
    SetPhysicalScreenAwake {
        #[serde(default = "default_true")]
        awake: bool,
    },
    UnlockMainDisplay,
    SetForwardedInsets {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        top_px: i32,
    },
    SetDisplayNightMode {
        #[serde(default)]
        display_id: i32,
        #[serde(default, alias = "enabled")]
        dark_mode: bool,
    },
    SecureWindowChanged {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        is_secure: bool,
    },
    CompatibilityIssue {
        #[serde(default)]
        code: u8,
        #[serde(default)]
        message: String,
    },
    DisplayTaskChanged {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        state: String,
        #[serde(default)]
        package_name: String,
        #[serde(default)]
        task_id: i32,
        #[serde(default)]
        user_id: i32,
    },
    OpenUrlOnHost {
        #[serde(default)]
        request_id: u64,
        #[serde(default)]
        url: String,
    },
    OpenUrlResult {
        #[serde(default)]
        request_id: u64,
        #[serde(default)]
        opened: bool,
    },
    // Audio Forwarding & Headphone Yield
    SetAudioEnabled {
        #[serde(default)]
        enabled: bool,
    },
    AudioRouteChanged {
        #[serde(default)]
        external_headphones: bool,
        #[serde(default)]
        forwarding_paused: bool,
    },
    SetAudioHeadphoneException {
        #[serde(default)]
        enabled: bool,
    },
    // Native Cursor-Following IME & Editor Bridge
    ImeCaretUpdated {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        active: bool,
        #[serde(default)]
        caret_x: f32,
        #[serde(default)]
        caret_y: f32,
        #[serde(default)]
        caret_height: f32,
        #[serde(default)]
        dark_appearance: bool,
        #[serde(default)]
        editor_left: f32,
        #[serde(default)]
        editor_top: f32,
        #[serde(default)]
        editor_right: f32,
        #[serde(default)]
        editor_bottom: f32,
    },
    ImeSetComposing {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        text: String,
    },
    ImeCommitText {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        text: String,
    },
    ImeKeyAction {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        editor_action: i32,
    },
    ImeEditorCommand {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        command: u8,
    },
    SetImeBridgeEnabled {
        #[serde(default)]
        enabled: bool,
    },
    InputTestEcho {
        #[serde(default)]
        text: String,
    },
    // Universal Clipboard (Text + Image)
    ClipboardUpdate {
        #[serde(default)]
        mime: String,
        #[serde(default)]
        text: Option<String>,
        #[serde(default)]
        image_png_b64: Option<String>,
        #[serde(default)]
        sha256: String,
        #[serde(default)]
        paste_now: bool,
        #[serde(default)]
        target_display_id: i32,
    },
    // Notifications, Media & Inline Reply
    NotificationPosted {
        #[serde(default)]
        key: String,
        #[serde(default)]
        package_name: String,
        #[serde(default)]
        app_name: String,
        #[serde(default)]
        title: String,
        #[serde(default)]
        body: String,
        #[serde(default)]
        otp_code: Option<String>,
        #[serde(default)]
        can_reply: bool,
        #[serde(default)]
        actions: Vec<String>,
        #[serde(default)]
        timestamp_ms: i64,
        #[serde(default)]
        category: String,
        #[serde(default)]
        icon_png_b64: Option<String>,
        #[serde(default)]
        media_playing: bool,
        #[serde(default)]
        media_artist: Option<String>,
        #[serde(default)]
        user_id: i32,
    },
    NotificationRemoved {
        #[serde(default)]
        key: String,
    },
    NotificationDismiss {
        #[serde(default)]
        key: String,
    },
    NotificationSnooze {
        #[serde(default)]
        key: String,
        #[serde(default, alias = "snooze_ms")]
        duration_ms: u64,
    },
    NotificationReply {
        #[serde(default)]
        key: String,
        #[serde(default)]
        reply_text: String,
    },
    NotificationTriggerAction {
        #[serde(default)]
        key: String,
        #[serde(default)]
        action_index: usize,
    },
    MediaControlCommand {
        #[serde(default)]
        action: String,
    },
    // Phone Calls & Bidirectional 16 kHz Voice Redirection
    CallStateChanged {
        #[serde(default)]
        state: CallState,
        #[serde(default)]
        phone_number: String,
        #[serde(default)]
        contact_name: Option<String>,
        #[serde(default)]
        is_muted: bool,
        #[serde(default)]
        is_speaker: bool,
        #[serde(default)]
        audio_route: String,
        #[serde(default)]
        is_audio_on_host: bool,
        #[serde(default)]
        is_audio_supported: bool,
        #[serde(default)]
        holding: bool,
    },
    CallCommand {
        #[serde(default)]
        action: CallAction,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        argument: Option<String>,
    },
    SetCallAudioOnHost {
        #[serde(default)]
        enabled: bool,
    },
    // Apps & Shortcuts
    ListAppsRequest {
        #[serde(default)]
        include_icons: bool,
    },
    ListAppsResponse {
        #[serde(default)]
        apps: Vec<AppEntry>,
    },
    LaunchApp {
        #[serde(default, deserialize_with = "deserialize_null_default")]
        package_name: String,
        #[serde(default)]
        in_meld_window: bool,
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        dpi: i32,
        #[serde(default)]
        user_id: i32,
    },
    // File System RPC (for Cloud Files / FileProvider & Drag-and-Drop)
    FsListDirRequest {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        path: String,
    },
    FsListDirResponse {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        path: String,
        #[serde(default)]
        entries: Vec<FsEntry>,
        #[serde(default)]
        error: Option<String>,
    },
    FsReadRangeRequest {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        path: String,
        #[serde(default)]
        offset: u64,
        #[serde(default)]
        length: u32,
    },
    FsWriteBegin {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        path: String,
        #[serde(default)]
        truncate: bool,
    },
    FsWriteAck {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        bytes_written: u64,
        #[serde(default)]
        error: Option<String>,
    },
    FsMutateRequest {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        op: String, // "mkdir" | "delete" | "rename"
        #[serde(default)]
        path: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        target_path: Option<String>,
    },
    FsMutateResponse {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        ok: bool,
        #[serde(default)]
        error: Option<String>,
    },
    FsThumbnailRequest {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        path: String,
        #[serde(default)]
        max_dim: u32,
    },
    FsThumbnailResponse {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        jpeg_b64: Option<String>,
    },
    // Storage Space Analyzer
    StorageAnalyzeRequest {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        root_path: String,
    },
    StorageAnalyzeResponse {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        total_bytes: u64,
        #[serde(default)]
        free_bytes: u64,
        #[serde(default)]
        categories: Vec<StorageCategory>,
        #[serde(default)]
        largest_files: Vec<LargeFileItem>,
        #[serde(default)]
        app_stats: Vec<StorageAppStat>,
    },
    // Drag & Drop Bridge
    DragDropReceivedOnAndroid {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        remote_path: String,
        #[serde(default)]
        mime: String,
        #[serde(default)]
        x: f32,
        #[serde(default)]
        y: f32,
    },
    DragOutOfferFromAndroid {
        #[serde(default)]
        transfer_id: String,
        #[serde(default)]
        paths: Vec<String>,
        #[serde(default)]
        total_bytes: u64,
    },
    // Android Camera as Desktop Webcam
    CameraControl {
        #[serde(default)]
        enable: bool,
        #[serde(default)]
        front_facing: bool,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        fps: i32,
    },
    // Desktop Android Widgets
    ListWidgetsRequest,
    ListWidgetsResponse {
        #[serde(default)]
        providers: Vec<WidgetProviderSummary>,
    },
    BindWidget {
        #[serde(default)]
        provider: String,
        #[serde(default)]
        width_dp: i32,
        #[serde(default)]
        height_dp: i32,
    },
    UnbindWidget {
        #[serde(default)]
        widget_id: i32,
    },
    WidgetTap {
        #[serde(default)]
        widget_id: i32,
        #[serde(default)]
        x: f32,
        #[serde(default)]
        y: f32,
    },
    // Android Use (AI MCP Server)
    McpObserveRequest {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        include_screenshot: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        display_id: Option<i32>,
    },
    McpObserveResponse {
        #[serde(default)]
        req_id: u64,
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        display_width: i32,
        #[serde(default)]
        display_height: i32,
        #[serde(default)]
        foreground_package: String,
        #[serde(default)]
        elements: Vec<UiNodeSummary>,
        #[serde(default)]
        flashed_toasts: Vec<String>,
        #[serde(default)]
        app_notifications: Vec<String>,
        #[serde(default)]
        screenshot_png_b64: Option<String>,
    },
    McpActivityStep {
        #[serde(default)]
        id: String,
        #[serde(default)]
        step_id: u64,
        #[serde(default)]
        task_id: String,
        #[serde(default)]
        task_name: String,
        #[serde(default)]
        command: String,
        #[serde(default)]
        tool: String,
        #[serde(default)]
        kind: String,
        #[serde(default)]
        state: String,
        #[serde(default)]
        summary: String,
        #[serde(default)]
        package_name: String,
        #[serde(default)]
        display_id: i32,
        #[serde(default, rename = "ref", skip_serializing_if = "Option::is_none")]
        element_ref: Option<u32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        bounds: Option<[i32; 4]>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        bounds_left: Option<i32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        bounds_top: Option<i32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        bounds_right: Option<i32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        bounds_bottom: Option<i32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        x: Option<f32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        y: Option<f32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        end_x: Option<f32>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        end_y: Option<f32>,
        #[serde(default)]
        timestamp_ms: i64,
        #[serde(default)]
        paused: bool,
    },
    #[serde(alias = "mcp_set_paused")]
    SetMcpPaused {
        #[serde(default)]
        paused: bool,
    },
}

impl ControlMessage {
    /// Returns true for real-time interactive, flow-control, IME, audio, and display control messages
    /// that must always drain ahead of bulk `FileChunk` transfers.
    pub fn is_realtime_priority(&self) -> bool {
        matches!(
            self,
            ControlMessage::DesktopHello { .. }
                | ControlMessage::FrameAck { .. }
                | ControlMessage::RequestSyncFrame { .. }
                | ControlMessage::ImeCommitText { .. }
                | ControlMessage::ImeSetComposing { .. }
                | ControlMessage::ImeKeyAction { .. }
                | ControlMessage::ImeEditorCommand { .. }
                | ControlMessage::SetImeBridgeEnabled { .. }
                | ControlMessage::CallCommand { .. }
                | ControlMessage::SetCallAudioOnHost { .. }
                | ControlMessage::SetAudioEnabled { .. }
                | ControlMessage::SetAudioHeadphoneException { .. }
                | ControlMessage::SetDisplayPower { .. }
                | ControlMessage::SetPhysicalScreenAwake { .. }
                | ControlMessage::UnlockMainDisplay
                | ControlMessage::SetDisplayNightMode { .. }
                | ControlMessage::SetForwardedInsets { .. }
                | ControlMessage::ResizeVirtualDisplay { .. }
                | ControlMessage::OpenMainDisplay { .. }
                | ControlMessage::OpenMeldAppDisplay { .. }
                | ControlMessage::LaunchApp { .. }
                | ControlMessage::CloseDisplay { .. }
                | ControlMessage::RotateMainDisplay
        )
    }
}

/// 12-Character Base32 + Luhn-mod-32 single-use ConnectCode (`ConnectCode.cs` 1:1 parity):
/// - Alphabet: `"123456789ABCDEFGHJKMNPQRSTUVWXYZ"` (32 symbols; normalizes `i/I/l/L` -> `'1'`, strips spaces/tabs/hyphens)
/// - Symbols `0..10` = 55-bit big-endian value: `(version_code_14b << 41) | (ticket_40b << 1) | 0` (bit 0 must be even `0`)
/// - Symbol `11` = Luhn-mod-32 check symbol over the 11 5-bit indices (alternating weights `2, 1` right-to-left).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct DecodedConnectCode {
    pub code: String,
    pub normalized: String,
    pub grouped: String,
    pub encoded_ticket: String,
    pub ticket: u64,
    pub version_code: u16,
}

pub struct ConnectCode;

impl ConnectCode {
    pub const ALPHABET: &'static [u8; 32] = b"123456789ABCDEFGHJKMNPQRSTUVWXYZ";
    pub const LENGTH: usize = 12;
    pub const GROUP_SIZE: usize = 4;
    pub const TICKET_MASK: u64 = 0xFF_FFFF_FFFF; // 40 bits
    pub const VERSION_MASK: u16 = 0x3FFF; // 14 bits

    pub fn normalize(code: &str) -> String {
        let mut out = String::with_capacity(code.len());
        for ch in code.chars() {
            let upper = ch.to_ascii_uppercase();
            match upper {
                'I' | 'L' => out.push('1'),
                ' ' | '\t' | '-' => {}
                other => out.push(other),
            }
        }
        out
    }

    pub fn grouped(normalized: &str) -> String {
        let chars: Vec<char> = normalized.chars().collect();
        chars
            .chunks(Self::GROUP_SIZE)
            .map(|c| c.iter().collect::<String>())
            .collect::<Vec<_>>()
            .join("-")
    }

    pub fn encode_ticket(ticket: u64) -> String {
        let masked = ticket & Self::TICKET_MASK;
        let mut out = String::with_capacity(8);
        for i in 0..8 {
            let shift = 40 - 5 * (i + 1);
            let idx = ((masked >> shift) & 0x1F) as usize;
            out.push(Self::ALPHABET[idx] as char);
        }
        out
    }

    fn check_symbol(values: &[usize; 11]) -> char {
        let base = Self::ALPHABET.len(); // 32
        let mut factor = 2usize;
        let mut sum = 0usize;
        for &val in values.iter().rev() {
            let addend = factor * val;
            factor = if factor == 2 { 1 } else { 2 };
            sum += (addend / base) + (addend % base);
        }
        let check_idx = (base - (sum % base)) % base;
        Self::ALPHABET[check_idx] as char
    }

    pub fn encode(ticket: u64, version_code: u16) -> DecodedConnectCode {
        let clean_ticket = ticket & Self::TICKET_MASK;
        let clean_ver = version_code & Self::VERSION_MASK;
        let packed_55: u64 = ((clean_ver as u64) << 41) | (clean_ticket << 1);

        let mut values = [0usize; 11];
        let mut normalized = String::with_capacity(Self::LENGTH);
        for (i, slot) in values.iter_mut().enumerate() {
            let shift = 55 - 5 * (i + 1);
            let idx = ((packed_55 >> shift) & 0x1F) as usize;
            *slot = idx;
            normalized.push(Self::ALPHABET[idx] as char);
        }
        normalized.push(Self::check_symbol(&values));
        let grouped = Self::grouped(&normalized);

        DecodedConnectCode {
            code: normalized.clone(),
            normalized,
            grouped,
            encoded_ticket: Self::encode_ticket(clean_ticket),
            ticket: clean_ticket,
            version_code: clean_ver,
        }
    }

    pub fn generate(version_code: u16) -> DecodedConnectCode {
        let mut rng = rand::thread_rng();
        let mut ticket: u64 = rng.gen::<u64>() & Self::TICKET_MASK;
        if ticket == 0 {
            ticket = 1;
        }
        Self::encode(ticket, version_code)
    }

    pub fn decode(code: &str) -> Option<DecodedConnectCode> {
        let normalized = Self::normalize(code);
        if normalized.len() != Self::LENGTH || !normalized.is_ascii() {
            return None;
        }
        let norm_bytes = normalized.as_bytes();
        let mut values = [0usize; 11];
        for i in 0..11 {
            let sym = norm_bytes[i];
            let idx = Self::ALPHABET.iter().position(|&b| b == sym)?;
            values[i] = idx;
        }
        let expected_check = Self::check_symbol(&values) as u8;
        if norm_bytes[11] != expected_check {
            return None;
        }

        let mut packed_55: u128 = 0;
        for &val in &values {
            packed_55 = (packed_55 << 5) | (val as u128);
        }
        if (packed_55 & 1) != 0 {
            return None;
        }

        let ticket = ((packed_55 >> 1) as u64) & Self::TICKET_MASK;
        let version_code = ((packed_55 >> 41) as u16) & Self::VERSION_MASK;
        let grouped = Self::grouped(&normalized);
        Some(DecodedConnectCode {
            code: normalized.clone(),
            normalized,
            grouped,
            encoded_ticket: Self::encode_ticket(ticket),
            ticket,
            version_code,
        })
    }

    pub fn is_valid(code: &str) -> bool {
        Self::decode(code).is_some()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn wire_frame_roundtrip_control_fast_input_and_call_audio() {
        let msg = ControlMessage::CallCommand {
            action: CallAction::Answer,
            argument: None,
        };
        let frame = WireFrame::control(&msg).unwrap();
        let bytes = frame.encode();
        let mut slice = bytes.as_ref();
        let decoded = WireFrame::read_from(&mut slice).await.unwrap();
        assert_eq!(decoded.frame_type, FrameType::ControlJson);

        let parsed: ControlMessage = serde_json::from_slice(&decoded.payload).unwrap();
        match parsed {
            ControlMessage::CallCommand {
                action: CallAction::Answer,
                ..
            } => {}
            other => panic!("unexpected parsed msg: {other:?}"),
        }

        let input = FastInputEvent {
            kind: 4,
            display_id: 2,
            action: 2,
            pointer_count: 1,
            x1: 12.5,
            y1: 420.0,
            x2: 0.0,
            y2: 0.0,
            scroll_x: 0.0,
            scroll_y: 0.0,
            keycode: 0,
            meta_state: 0,
            timing_us: 125_000,
        };
        let f2 = input.to_wire_frame();
        assert_eq!(f2.payload.len(), 43);
        assert_eq!(f2.payload.len(), FastInputEvent::PAYLOAD_LEN);
        assert_eq!(
            u32::from_be_bytes([
                f2.payload[39],
                f2.payload[40],
                f2.payload[41],
                f2.payload[42]
            ]),
            125_000
        );
        let parsed_input = FastInputEvent::parse(f2.payload).unwrap();
        assert_eq!(parsed_input.timing_us, 125_000);
        assert_eq!(parsed_input.display_id, 2);

        // CallAudioPcm (0x0A) 9-byte header roundtrip
        assert_eq!(FrameType::try_from(0x0A).unwrap(), FrameType::CallAudioPcm);
        let call_hdr = CallAudioFrameHeader {
            direction: CallAudioFrameHeader::DIRECTION_UPLINK,
            pts_us: 987_654_321,
        };
        let pcm_samples = [0x12u8, 0x34, 0x56, 0x78];
        let call_frame = call_hdr.encode_frame(&pcm_samples);
        assert_eq!(call_frame.frame_type, FrameType::CallAudioPcm);
        assert_eq!(call_frame.payload.len(), 9 + 4);
        let encoded_call = call_frame.encode();
        let mut call_slice = encoded_call.as_ref();
        let decoded_call = WireFrame::read_from(&mut call_slice).await.unwrap();
        assert_eq!(decoded_call.frame_type, FrameType::CallAudioPcm);
        let (hdr2, pcm2) = CallAudioFrameHeader::parse(decoded_call.payload).unwrap();
        assert_eq!(hdr2, call_hdr);
        assert_eq!(pcm2.as_ref(), &pcm_samples);
    }

    #[test]
    fn backwards_compatible_partial_json_and_new_control_variants() {
        // Legacy DeviceHello without new optional fields must deserialize cleanly
        let legacy_hello = r#"{"type":"device_hello","serial":"R58N123","manufacturer":"Samsung","model":"S24","android_release":"15","sdk_int":35,"rom_flavor":"OneUI","physical_width":1080,"physical_height":2340,"physical_dpi":450,"supports_multi_display":true,"supports_telephony":true}"#;
        let hello: ControlMessage = serde_json::from_str(legacy_hello).unwrap();
        match &hello {
            ControlMessage::DeviceHello {
                phone_density_dpi,
                corner_radius_px,
                supports_pstn_call_audio,
                battery_level,
                battery_charging,
                screen_on,
                keyguard_locked,
                ..
            } => {
                assert_eq!(*phone_density_dpi, 0);
                assert_eq!(*corner_radius_px, 0);
                assert!(!*supports_pstn_call_audio);
                assert_eq!(*battery_level, None);
                assert_eq!(*battery_charging, None);
                assert_eq!(*screen_on, None);
                assert_eq!(*keyguard_locked, None);
            }
            other => panic!("unexpected: {other:?}"),
        }
        let legacy_hello_reencoded = serde_json::to_string(&hello).unwrap();
        assert!(!legacy_hello_reencoded.contains("battery_level"));
        assert!(!legacy_hello_reencoded.contains("battery_charging"));
        assert!(!legacy_hello_reencoded.contains("screen_on"));
        assert!(!legacy_hello_reencoded.contains("keyguard_locked"));

        // All 16 new variants serialize and deserialize with snake_case tag
        let samples = vec![
            ControlMessage::FrameAck {
                display_id: 0,
                cumulative_bytes: 1_048_576,
            },
            ControlMessage::RequestSyncFrame { display_id: 2 },
            ControlMessage::SetDisplayPower {
                display_id: 0,
                power_on: false,
            },
            ControlMessage::DisplayPowerChanged {
                display_id: 0,
                power_on: false,
            },
            ControlMessage::DeviceTelemetryChanged {
                battery_level: 73,
                battery_charging: true,
                screen_on: false,
                keyguard_locked: true,
            },
            ControlMessage::SetPhysicalScreenAwake { awake: false },
            ControlMessage::SetPhysicalScreenAwake { awake: true },
            ControlMessage::UnlockMainDisplay,
            ControlMessage::SetForwardedInsets {
                display_id: 3,
                top_px: 44,
            },
            ControlMessage::SecureWindowChanged {
                display_id: 0,
                is_secure: true,
            },
            ControlMessage::CompatibilityIssue {
                code: 1,
                message: "MIUI USB security".into(),
            },
            ControlMessage::ImeEditorCommand {
                display_id: 0,
                command: 3,
            },
            ControlMessage::SetImeBridgeEnabled { enabled: true },
            ControlMessage::AudioRouteChanged {
                external_headphones: true,
                forwarding_paused: true,
            },
            ControlMessage::SetAudioHeadphoneException { enabled: true },
            ControlMessage::SetCallAudioOnHost { enabled: true },
            ControlMessage::MediaControlCommand {
                action: "play".into(),
            },
            ControlMessage::DisplayTaskChanged {
                display_id: 4,
                state: "app".into(),
                package_name: "org.openmeld.helper".into(),
                task_id: 42,
                user_id: 0,
            },
            ControlMessage::OpenUrlOnHost {
                request_id: 7,
                url: "https://example.org".into(),
            },
            ControlMessage::OpenUrlResult {
                request_id: 7,
                opened: true,
            },
            ControlMessage::RotateMainDisplay,
            ControlMessage::DisplayOpenFailed {
                package_name: "com.coolapk.market".into(),
                user_id: 10,
                is_virtual: true,
                error: "VirtualDisplay creation failed".into(),
            },
            ControlMessage::InputTestEcho {
                text: "ok".into(),
            },
            ControlMessage::SetDisplayNightMode {
                display_id: 3,
                dark_mode: true,
            },
            ControlMessage::NotificationDismiss {
                key: "0|com.example|1".into(),
            },
            ControlMessage::NotificationSnooze {
                key: "0|com.example|1".into(),
                duration_ms: 900_000,
            },
            ControlMessage::StorageAnalyzeResponse {
                req_id: 99,
                total_bytes: 128_000_000_000,
                free_bytes: 64_000_000_000,
                categories: vec![],
                largest_files: vec![],
                app_stats: vec![StorageAppStat {
                    package_name: "org.openmeld.helper".into(),
                    label: "OpenMeld Helper".into(),
                    app_bytes: 12_000_000,
                    data_bytes: 4_000_000,
                    cache_bytes: 512_000,
                }],
            },
            ControlMessage::McpActivityStep {
                id: "mcp-step-1".into(),
                step_id: 1,
                task_id: "task-1".into(),
                task_name: "Search notes".into(),
                command: "phone_click".into(),
                tool: "phone_click".into(),
                kind: "Click".into(),
                state: "completed".into(),
                summary: "Click [2] button \"Search\" @540,182".into(),
                package_name: "com.android.settings".into(),
                display_id: 0,
                element_ref: Some(2),
                bounds: Some([400, 100, 680, 264]),
                bounds_left: Some(400),
                bounds_top: Some(100),
                bounds_right: Some(680),
                bounds_bottom: Some(264),
                x: Some(540.0),
                y: Some(182.0),
                end_x: None,
                end_y: None,
                timestamp_ms: 1_735_000_000_000,
                paused: false,
            },
        ];

        for msg in samples {
            let txt = serde_json::to_string(&msg).unwrap();
            let roundtrip: ControlMessage = serde_json::from_str(&txt).unwrap();
            let txt2 = serde_json::to_string(&roundtrip).unwrap();
            assert_eq!(txt, txt2);
        }

        // Legacy AppEntry without is_game/user_id and StorageAnalyzeResponse without app_stats must deserialize cleanly
        let legacy_app: AppEntry =
            serde_json::from_str(r#"{"package_name":"com.game.test","label":"Test"}"#).unwrap();
        assert!(!legacy_app.is_game);
        assert_eq!(legacy_app.user_id, 0);
        assert!(!legacy_app.is_work_profile);
        assert!(legacy_app.profile_name.is_empty());
        let game_app: AppEntry =
            serde_json::from_str(r#"{"package_name":"com.game.test","label":"Test","is_game":true}"#)
                .unwrap();
        assert!(game_app.is_game);

        let legacy_storage: ControlMessage = serde_json::from_str(
            r#"{"type":"storage_analyze_response","req_id":5,"total_bytes":1000,"free_bytes":500}"#,
        )
        .unwrap();
        match legacy_storage {
            ControlMessage::StorageAnalyzeResponse { app_stats, .. } => {
                assert!(app_stats.is_empty());
            }
            other => panic!("unexpected: {other:?}"),
        }

        // DisplayOpenFailed backwards-compatible defaults + null resilience + realtime priority routing
        for partial_failed in [
            r#"{"type":"display_open_failed"}"#,
            r#"{"type":"display_open_failed","package_name":null,"user_id":0,"is_virtual":false,"error":null}"#,
        ] {
            match serde_json::from_str::<ControlMessage>(partial_failed).unwrap() {
                ControlMessage::DisplayOpenFailed {
                    package_name,
                    user_id,
                    is_virtual,
                    error,
                } => {
                    assert!(package_name.is_empty());
                    assert_eq!(user_id, 0);
                    assert!(!is_virtual);
                    assert!(error.is_empty());
                }
                other => panic!("unexpected: {other:?}"),
            }
        }

        assert!(ControlMessage::OpenMeldAppDisplay {
            package_name: "com.coolapk.market".into(),
            activity: None,
            width: 960,
            height: 1280,
            dpi: 240,
            bitrate_bps: 8_000_000,
            pins_density: false,
            user_id: 10,
        }
        .is_realtime_priority());
        assert!(ControlMessage::OpenMainDisplay {
            max_size: 1600,
            bitrate_bps: 8_000_000,
            max_fps: 60,
        }
        .is_realtime_priority());
        assert!(ControlMessage::CloseDisplay {
            display_id: 3,
            close_mode: None,
        }
        .is_realtime_priority());
        assert!(ControlMessage::CloseDisplay {
            display_id: 3,
            close_mode: Some("minimize".into()),
        }
        .is_realtime_priority());

        for mode in ["remove_task", "minimize", "keep_handoff"] {
            let raw = format!(
                r#"{{"type":"close_display","display_id":3,"close_mode":"{mode}"}}"#
            );
            let parsed: ControlMessage = serde_json::from_str(&raw).unwrap();
            let reencoded = serde_json::to_string(&parsed).unwrap();
            assert!(
                reencoded.contains(&format!(r#""close_mode":"{mode}""#)),
                "close_mode must survive ControlMessage roundtrip: {reencoded}"
            );
        }
        let plain_close: ControlMessage =
            serde_json::from_str(r#"{"type":"close_display","display_id":0}"#).unwrap();
        let plain_reencoded = serde_json::to_string(&plain_close).unwrap();
        assert_eq!(
            plain_reencoded,
            r#"{"type":"close_display","display_id":0}"#
        );
        assert!(ControlMessage::LaunchApp {
            package_name: "com.android.calendar".into(),
            in_meld_window: false,
            display_id: 0,
            width: 0,
            height: 0,
            dpi: 0,
            user_id: 0,
        }
        .is_realtime_priority());
    }

    #[test]
    fn work_profile_user_id_roundtrip_and_legacy_backwards_compat() {
        let work_app = AppEntry {
            package_name: "com.android.chrome".into(),
            label: "Chrome".into(),
            launch_activity: "com.google.android.apps.chrome.Main".into(),
            version_name: "131.0".into(),
            is_system: false,
            is_game: false,
            icon_png_b64: None,
            user_id: 10,
            is_work_profile: true,
            profile_name: "壶中界".into(),
        };
        let app_json = serde_json::to_string(&work_app).unwrap();
        let decoded_app: AppEntry = serde_json::from_str(&app_json).unwrap();
        assert_eq!(decoded_app.user_id, 10);
        assert!(decoded_app.is_work_profile);
        assert_eq!(decoded_app.profile_name, "壶中界");

        // All 6 Work-Profile-aware ControlMessage variants round-trip with user_id = 10
        let work_messages = vec![
            ControlMessage::OpenMeldAppDisplay {
                package_name: "com.android.chrome".into(),
                activity: None,
                width: 960,
                height: 1280,
                dpi: 240,
                bitrate_bps: 8_000_000,
                pins_density: false,
                user_id: 10,
            },
            ControlMessage::LaunchApp {
                package_name: "com.android.chrome".into(),
                in_meld_window: true,
                display_id: 0,
                width: 960,
                height: 1280,
                dpi: 240,
                user_id: 10,
            },
            ControlMessage::DisplayOpened {
                display_id: 5,
                package_name: Some("com.android.chrome".into()),
                width: 960,
                height: 1280,
                dpi: 240,
                is_virtual: true,
                user_id: 10,
            },
            ControlMessage::DisplayTaskChanged {
                display_id: 5,
                state: "app".into(),
                package_name: "com.android.chrome".into(),
                task_id: 108,
                user_id: 10,
            },
            ControlMessage::ForegroundAppChanged {
                display_id: 5,
                package_name: "com.android.chrome".into(),
                label: "Chrome".into(),
                user_id: 10,
            },
            ControlMessage::NotificationPosted {
                key: "10|com.android.chrome|42".into(),
                package_name: "com.android.chrome".into(),
                app_name: "Chrome".into(),
                title: "Work Tab".into(),
                body: "壶中界通知".into(),
                otp_code: None,
                can_reply: false,
                actions: vec![],
                timestamp_ms: 1_735_000_000_000,
                category: "msg".into(),
                icon_png_b64: None,
                media_playing: false,
                media_artist: None,
                user_id: 10,
            },
        ];

        for msg in work_messages {
            let encoded = serde_json::to_string(&msg).unwrap();
            assert!(encoded.contains("\"user_id\":10"), "missing user_id in {encoded}");
            let parsed: ControlMessage = serde_json::from_str(&encoded).unwrap();
            assert_eq!(serde_json::to_string(&parsed).unwrap(), encoded);
        }

        // Legacy v0.5.0 JSON payloads omitting user_id deserialize cleanly with user_id == 0
        for legacy_json in [
            r#"{"type":"open_meld_app_display","package_name":"com.test","width":960,"height":1280,"dpi":240,"bitrate_bps":6000000}"#,
            r#"{"type":"launch_app","package_name":"com.test","in_meld_window":false}"#,
            r#"{"type":"display_opened","display_id":2,"package_name":"com.test","width":960,"height":1280,"dpi":240,"is_virtual":true}"#,
            r#"{"type":"display_task_changed","display_id":2,"state":"app","package_name":"com.test","task_id":9}"#,
            r#"{"type":"foreground_app_changed","display_id":0,"package_name":"com.test","label":"Test"}"#,
            r#"{"type":"notification_posted","key":"0|com.test|1","package_name":"com.test","title":"Hi","body":"World"}"#,
        ] {
            let parsed: ControlMessage = serde_json::from_str(legacy_json).unwrap();
            let uid = match parsed {
                ControlMessage::OpenMeldAppDisplay { user_id, .. }
                | ControlMessage::LaunchApp { user_id, .. }
                | ControlMessage::DisplayOpened { user_id, .. }
                | ControlMessage::DisplayTaskChanged { user_id, .. }
                | ControlMessage::ForegroundAppChanged { user_id, .. }
                | ControlMessage::NotificationPosted { user_id, .. } => user_id,
                other => panic!("unexpected variant: {other:?}"),
            };
            assert_eq!(uid, 0);
        }
    }

    #[test]
    fn connect_code_1_to_1_decompiled_parity_boundaries_even_bit0_and_luhn_mod_32() {
        // Zero and max 40-bit ticket + 14-bit versionCode boundaries
        for &(ticket, ver) in &[
            (0u64, 0u16),
            (1u64, 1u16),
            (0x9A_BCDE_F012, 132),
            (ConnectCode::TICKET_MASK, ConnectCode::VERSION_MASK),
        ] {
            let enc = ConnectCode::encode(ticket, ver);
            assert_eq!(enc.normalized.len(), 12);
            assert_eq!(enc.grouped.len(), 14);
            assert_eq!(enc.encoded_ticket.len(), 8);

            // Normalize lowercase, spaces, tabs, hyphens, and i/I/l/L -> '1'
            let noisy = format!(
                " \t {} \t ",
                enc.grouped
                    .to_ascii_lowercase()
                    .replacen('1', "i", 1)
                    .replacen('1', "L", 1)
            );
            let dec = ConnectCode::decode(&noisy).expect("must decode valid connect code");
            assert_eq!(dec.ticket, ticket);
            assert_eq!(dec.version_code, ver);
            assert_eq!(dec.normalized, enc.normalized);
            assert_eq!(dec.encoded_ticket, enc.encoded_ticket);

            // Every single-symbol substitution across all 12 positions must be rejected by Luhn-mod-32
            let bytes = enc.normalized.as_bytes();
            for pos in 0..12 {
                let mut mutated = bytes.to_vec();
                let cur_idx = ConnectCode::ALPHABET
                    .iter()
                    .position(|&b| b == mutated[pos])
                    .unwrap();
                mutated[pos] = ConnectCode::ALPHABET[(cur_idx + 1) % 32];
                let bad_str = String::from_utf8(mutated).unwrap();
                assert!(
                    ConnectCode::decode(&bad_str).is_none(),
                    "single-symbol tamper at pos {pos} must fail Luhn-mod-32"
                );
            }
        }

        // Odd bit 0 (even if Luhn-mod-32 check symbol is recomputed for odd 55-bit payload!) MUST be rejected
        let odd_55: u64 = (132u64 << 41) | (0x12345u64 << 1) | 1;
        let mut odd_vals = [0usize; 11];
        let mut odd_code = String::with_capacity(12);
        for (i, slot) in odd_vals.iter_mut().enumerate() {
            let shift = 55 - 5 * (i + 1);
            let idx = ((odd_55 >> shift) & 0x1F) as usize;
            *slot = idx;
            odd_code.push(ConnectCode::ALPHABET[idx] as char);
        }
        odd_code.push(ConnectCode::check_symbol(&odd_vals));
        assert!(
            ConnectCode::decode(&odd_code).is_none(),
            "odd bit0 payload must be rejected even with matching check symbol"
        );

        // Excluded symbols '0' and 'O' must be rejected
        assert!(ConnectCode::decode("0000-0000-0000").is_none());
        assert!(ConnectCode::decode("OOOO-OOOO-OOOO").is_none());
    }

    #[test]
    fn fast_input_single_buffer_50_byte_stack_encoding_and_coalesce_classification() {
        let touch_move = FastInputEvent {
            kind: 0,
            display_id: 3,
            action: 2,
            pointer_count: 1,
            x1: 320.5,
            y1: 640.25,
            timing_us: 16_667,
            ..Default::default()
        };
        assert!(touch_move.is_coalesceable_move_or_hover());

        let wire_50 = touch_move.to_wire_bytes();
        assert_eq!(wire_50.len(), 50);
        assert_eq!(&wire_50[0..2], &[0x4F, 0x4D]);
        assert_eq!(wire_50[2], FrameType::InputFast as u8);
        assert_eq!(&wire_50[3..7], &(43u32.to_be_bytes()));
        assert_eq!(wire_50.as_slice(), touch_move.to_wire_frame().encode().as_ref());

        // Scroll (kind == 1, even when action == 2!), Down (action == 0), Up (action == 1),
        // Cancel (action == 3), and Key (kind == 2) MUST NEVER be marked coalesceable!
        let scroll = FastInputEvent {
            kind: 1,
            action: 2,
            scroll_y: -1.5,
            ..Default::default()
        };
        assert!(!scroll.is_coalesceable_move_or_hover());

        let touch_down = FastInputEvent {
            kind: 0,
            action: 0,
            ..Default::default()
        };
        assert!(!touch_down.is_coalesceable_move_or_hover());

        let touch_up = FastInputEvent {
            kind: 0,
            action: 1,
            ..Default::default()
        };
        assert!(!touch_up.is_coalesceable_move_or_hover());

        let key_ev = FastInputEvent {
            kind: 2,
            action: 2,
            keycode: 4,
            ..Default::default()
        };
        assert!(!key_ev.is_coalesceable_move_or_hover());

        let hover_ev = FastInputEvent {
            kind: 5,
            action: 2,
            x1: 42.0,
            y1: 84.0,
            ..Default::default()
        };
        assert!(hover_ev.is_coalesceable_move_or_hover());
    }

    #[test]
    fn device_telemetry_and_physical_screen_controls_roundtrip() {
        // 1) DeviceHello carrying live telemetry fields roundtrips all 4 Optional values cleanly
        let telemetry_hello_json = r#"{"type":"device_hello","serial":"R9TX405TZDP","manufacturer":"samsung","model":"SM-X210","android_release":"14","sdk_int":34,"rom_flavor":"OneUI","physical_width":1600,"physical_height":1000,"physical_dpi":185,"supports_multi_display":true,"supports_telephony":false,"battery_level":73,"battery_charging":true,"screen_on":false,"keyguard_locked":true}"#;
        let parsed_hello: ControlMessage = serde_json::from_str(telemetry_hello_json).unwrap();
        match &parsed_hello {
            ControlMessage::DeviceHello {
                serial,
                battery_level,
                battery_charging,
                screen_on,
                keyguard_locked,
                ..
            } => {
                assert_eq!(serial, "R9TX405TZDP");
                assert_eq!(*battery_level, Some(73));
                assert_eq!(*battery_charging, Some(true));
                assert_eq!(*screen_on, Some(false));
                assert_eq!(*keyguard_locked, Some(true));
            }
            other => panic!("unexpected variant: {other:?}"),
        }
        let reencoded_hello = serde_json::to_string(&parsed_hello).unwrap();
        assert!(reencoded_hello.contains(r#""battery_level":73"#));
        assert!(reencoded_hello.contains(r#""battery_charging":true"#));
        assert!(reencoded_hello.contains(r#""screen_on":false"#));
        assert!(reencoded_hello.contains(r#""keyguard_locked":true"#));
        let roundtrip_hello: ControlMessage = serde_json::from_str(&reencoded_hello).unwrap();
        assert_eq!(
            serde_json::to_string(&roundtrip_hello).unwrap(),
            reencoded_hello
        );

        // 2) DeviceTelemetryChanged exact wire JSON + partial payload resilience
        let telemetry_ev = ControlMessage::DeviceTelemetryChanged {
            battery_level: 86,
            battery_charging: true,
            screen_on: false,
            keyguard_locked: true,
        };
        let ev_json = serde_json::to_string(&telemetry_ev).unwrap();
        assert_eq!(
            ev_json,
            r#"{"type":"device_telemetry_changed","battery_level":86,"battery_charging":true,"screen_on":false,"keyguard_locked":true}"#
        );
        match serde_json::from_str::<ControlMessage>(&ev_json).unwrap() {
            ControlMessage::DeviceTelemetryChanged {
                battery_level,
                battery_charging,
                screen_on,
                keyguard_locked,
            } => {
                assert_eq!(battery_level, 86);
                assert!(battery_charging);
                assert!(!screen_on);
                assert!(keyguard_locked);
            }
            other => panic!("unexpected variant: {other:?}"),
        }
        match serde_json::from_str::<ControlMessage>(r#"{"type":"device_telemetry_changed"}"#)
            .unwrap()
        {
            ControlMessage::DeviceTelemetryChanged {
                battery_level,
                battery_charging,
                screen_on,
                keyguard_locked,
            } => {
                assert_eq!(battery_level, -1);
                assert!(!battery_charging);
                assert!(!screen_on);
                assert!(!keyguard_locked);
            }
            other => panic!("unexpected variant: {other:?}"),
        }

        // 3) SetPhysicalScreenAwake & UnlockMainDisplay wire tags + realtime priority
        for awake in [false, true] {
            let cmd = ControlMessage::SetPhysicalScreenAwake { awake };
            assert!(cmd.is_realtime_priority());
            let js = serde_json::to_string(&cmd).unwrap();
            assert_eq!(
                js,
                format!(r#"{{"type":"set_physical_screen_awake","awake":{awake}}}"#)
            );
            match serde_json::from_str::<ControlMessage>(&js).unwrap() {
                ControlMessage::SetPhysicalScreenAwake { awake: parsed } => {
                    assert_eq!(parsed, awake);
                }
                other => panic!("unexpected variant: {other:?}"),
            }
        }

        let unlock = ControlMessage::UnlockMainDisplay;
        assert!(unlock.is_realtime_priority());
        let unlock_js = serde_json::to_string(&unlock).unwrap();
        assert_eq!(unlock_js, r#"{"type":"unlock_main_display"}"#);
        assert!(matches!(
            serde_json::from_str::<ControlMessage>(&unlock_js).unwrap(),
            ControlMessage::UnlockMainDisplay
        ));
    }
}
