use bytes::{Buf, BufMut, Bytes, BytesMut};
use serde::{Deserialize, Serialize};
use thiserror::Error;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

pub const WIRE_MAGIC: u16 = 0x4F4D; // "OM"
pub const MAX_FRAME_SIZE: usize = 32 * 1024 * 1024; // 32 MiB hard safety cap

fn default_true() -> bool {
    true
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

    pub fn encode(&self) -> Bytes {
        let mut buf = BytesMut::with_capacity(7 + self.payload.len());
        buf.put_u16(WIRE_MAGIC);
        buf.put_u8(self.frame_type as u8);
        buf.put_u32(self.payload.len() as u32);
        buf.extend_from_slice(&self.payload);
        buf.freeze()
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

    pub fn to_wire_frame(&self) -> WireFrame {
        let mut buf = BytesMut::with_capacity(Self::PAYLOAD_LEN);
        buf.put_u8(self.kind);
        buf.put_i32(self.display_id);
        buf.put_u8(self.action);
        buf.put_u8(self.pointer_count);
        buf.put_f32(self.x1);
        buf.put_f32(self.y1);
        buf.put_f32(self.x2);
        buf.put_f32(self.y2);
        buf.put_f32(self.scroll_x);
        buf.put_f32(self.scroll_y);
        buf.put_i32(self.keycode);
        buf.put_i32(self.meta_state);
        buf.put_u32(self.timing_us);
        WireFrame {
            frame_type: FrameType::InputFast,
            payload: buf.freeze(),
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
    pub icon_png_b64: Option<String>,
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
        #[serde(default)]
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
    },
    DisplayClosed {
        #[serde(default)]
        display_id: i32,
    },
    ForegroundAppChanged {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        package_name: String,
        #[serde(default)]
        label: String,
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
    SetForwardedInsets {
        #[serde(default)]
        display_id: i32,
        #[serde(default)]
        top_px: i32,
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
    },
    NotificationRemoved {
        #[serde(default)]
        key: String,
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
        #[serde(default)]
        package_name: String,
        #[serde(default)]
        in_meld_window: bool,
        #[serde(default)]
        width: i32,
        #[serde(default)]
        height: i32,
        #[serde(default)]
        dpi: i32,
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
    },
    McpObserveResponse {
        #[serde(default)]
        req_id: u64,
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
        match hello {
            ControlMessage::DeviceHello {
                phone_density_dpi,
                corner_radius_px,
                supports_pstn_call_audio,
                ..
            } => {
                assert_eq!(phone_density_dpi, 0);
                assert_eq!(corner_radius_px, 0);
                assert!(!supports_pstn_call_audio);
            }
            other => panic!("unexpected: {other:?}"),
        }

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
            ControlMessage::InputTestEcho {
                text: "ok".into(),
            },
        ];

        for msg in samples {
            let txt = serde_json::to_string(&msg).unwrap();
            let roundtrip: ControlMessage = serde_json::from_str(&txt).unwrap();
            let txt2 = serde_json::to_string(&roundtrip).unwrap();
            assert_eq!(txt, txt2);
        }
    }
}
