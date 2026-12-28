use bytes::{Buf, BufMut, Bytes, BytesMut};
use serde::{Deserialize, Serialize};
use thiserror::Error;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

pub const WIRE_MAGIC: u16 = 0x4F4D; // "OM"
pub const MAX_FRAME_SIZE: usize = 32 * 1024 * 1024; // 32 MiB hard safety cap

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

/// Binary Fast Input Packet (39 bytes) for zero-allocation touch, pinch, scroll, key, and predictive back.
#[derive(Debug, Clone, Copy, Serialize, Deserialize)]
pub struct FastInputEvent {
    pub kind: u8, // 0 = Touch, 1 = Scroll, 2 = Key, 3 = Pinch, 4 = PredictiveBack
    pub display_id: i32,
    pub action: u8, // 0 = Down, 1 = Up, 2 = Move, 3 = Cancel
    pub pointer_count: u8,
    pub x1: f32,
    pub y1: f32,
    pub x2: f32,
    pub y2: f32,
    pub scroll_x: f32,
    pub scroll_y: f32,
    pub keycode: i32,
    pub meta_state: i32,
}

impl FastInputEvent {
    pub const PAYLOAD_LEN: usize = 39;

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
        WireFrame {
            frame_type: FrameType::InputFast,
            payload: buf.freeze(),
        }
    }
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CallState {
    Idle,
    Ringing,
    Dialing,
    Active,
    Ended,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum CallAction {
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

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct AppEntry {
    pub package_name: String,
    pub label: String,
    pub launch_activity: String,
    pub version_name: String,
    pub is_system: bool,
    pub icon_png_b64: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct FsEntry {
    pub name: String,
    pub path: String,
    pub is_dir: bool,
    pub size: u64,
    pub modified_ms: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct StorageCategory {
    pub category: String,
    pub bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct LargeFileItem {
    pub path: String,
    pub bytes: u64,
    pub modified_ms: i64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct UiNodeSummary {
    pub index: usize,
    pub class_name: String,
    pub resource_id: String,
    pub text: String,
    pub content_desc: String,
    pub clickable: bool,
    pub editable: bool,
    pub scrollable: bool,
    pub bounds: [i32; 4], // [left, top, right, bottom]
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct WidgetProviderSummary {
    pub provider: String, // "pkg/cls"
    pub label: String,
    pub min_width_dp: i32,
    pub min_height_dp: i32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum ControlMessage {
    DesktopHello {
        client_name: String,
        platform: String,
        protocol_version: u32,
        auth_token: Option<String>,
    },
    DeviceHello {
        serial: String,
        manufacturer: String,
        model: String,
        android_release: String,
        sdk_int: i32,
        rom_flavor: String,
        physical_width: i32,
        physical_height: i32,
        physical_dpi: i32,
        supports_multi_display: bool,
        supports_telephony: bool,
        bluetooth_mac: Option<String>,
    },
    // Multi-Window & Display Control
    OpenMainDisplay {
        max_size: i32,
        bitrate_bps: i32,
        max_fps: i32,
    },
    RotateMainDisplay,
    OpenMeldAppDisplay {
        package_name: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        activity: Option<String>,
        width: i32,
        height: i32,
        dpi: i32,
        bitrate_bps: i32,
    },
    ResizeVirtualDisplay {
        display_id: i32,
        width: i32,
        height: i32,
        dpi: i32,
    },
    CloseDisplay {
        display_id: i32,
    },
    DisplayOpened {
        display_id: i32,
        package_name: Option<String>,
        width: i32,
        height: i32,
        dpi: i32,
        is_virtual: bool,
    },
    DisplayClosed {
        display_id: i32,
    },
    ForegroundAppChanged {
        display_id: i32,
        package_name: String,
        label: String,
    },
    // Audio Forwarding
    SetAudioEnabled {
        enabled: bool,
    },
    // Native Cursor-Following IME
    ImeCaretUpdated {
        display_id: i32,
        active: bool,
        caret_x: f32,
        caret_y: f32,
        caret_height: f32,
    },
    ImeSetComposing {
        display_id: i32,
        text: String,
    },
    ImeCommitText {
        display_id: i32,
        text: String,
    },
    ImeKeyAction {
        display_id: i32,
        editor_action: i32,
    },
    InputTestEcho {
        text: String,
    },
    // Universal Clipboard (Text + Image)
    ClipboardUpdate {
        mime: String,
        text: Option<String>,
        image_png_b64: Option<String>,
        sha256: String,
    },
    // Notifications & Inline Reply
    NotificationPosted {
        key: String,
        package_name: String,
        app_name: String,
        title: String,
        body: String,
        otp_code: Option<String>,
        can_reply: bool,
        actions: Vec<String>,
        timestamp_ms: i64,
    },
    NotificationRemoved {
        key: String,
    },
    NotificationReply {
        key: String,
        reply_text: String,
    },
    NotificationTriggerAction {
        key: String,
        action_index: usize,
    },
    // Phone Calls & Bluetooth HFP Coordination
    CallStateChanged {
        state: CallState,
        phone_number: String,
        contact_name: Option<String>,
        is_muted: bool,
        is_speaker: bool,
        audio_route: String, // "phone" | "bluetooth" | "speaker"
    },
    CallCommand {
        action: CallAction,
        #[serde(skip_serializing_if = "Option::is_none")]
        argument: Option<String>,
    },
    // Apps & Shortcuts
    ListAppsRequest {
        include_icons: bool,
    },
    ListAppsResponse {
        apps: Vec<AppEntry>,
    },
    LaunchApp {
        package_name: String,
        in_meld_window: bool,
        width: i32,
        height: i32,
        dpi: i32,
    },
    // File System RPC (for Cloud Files / FileProvider & Drag-and-Drop)
    FsListDirRequest {
        req_id: u64,
        path: String,
    },
    FsListDirResponse {
        req_id: u64,
        path: String,
        entries: Vec<FsEntry>,
        error: Option<String>,
    },
    FsReadRangeRequest {
        req_id: u64,
        path: String,
        offset: u64,
        length: u32,
    },
    FsWriteBegin {
        req_id: u64,
        path: String,
        truncate: bool,
    },
    FsWriteAck {
        req_id: u64,
        bytes_written: u64,
        error: Option<String>,
    },
    FsMutateRequest {
        req_id: u64,
        op: String, // "mkdir" | "delete" | "rename"
        path: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        target_path: Option<String>,
    },
    FsMutateResponse {
        req_id: u64,
        ok: bool,
        error: Option<String>,
    },
    FsThumbnailRequest {
        req_id: u64,
        path: String,
        max_dim: u32,
    },
    FsThumbnailResponse {
        req_id: u64,
        jpeg_b64: Option<String>,
    },
    // Storage Space Analyzer
    StorageAnalyzeRequest {
        req_id: u64,
        root_path: String,
    },
    StorageAnalyzeResponse {
        req_id: u64,
        total_bytes: u64,
        free_bytes: u64,
        categories: Vec<StorageCategory>,
        largest_files: Vec<LargeFileItem>,
    },
    // Drag & Drop Bridge
    DragDropReceivedOnAndroid {
        display_id: i32,
        remote_path: String,
        mime: String,
        x: f32,
        y: f32,
    },
    DragOutOfferFromAndroid {
        transfer_id: String,
        paths: Vec<String>,
        total_bytes: u64,
    },
    // Android Camera as Desktop Webcam
    CameraControl {
        enable: bool,
        front_facing: bool,
        width: i32,
        height: i32,
        fps: i32,
    },
    // Desktop Android Widgets
    ListWidgetsRequest,
    ListWidgetsResponse {
        providers: Vec<WidgetProviderSummary>,
    },
    BindWidget {
        provider: String,
        width_dp: i32,
        height_dp: i32,
    },
    UnbindWidget {
        widget_id: i32,
    },
    WidgetTap {
        widget_id: i32,
        x: f32,
        y: f32,
    },
    // Android Use (AI MCP Server)
    McpObserveRequest {
        req_id: u64,
        include_screenshot: bool,
    },
    McpObserveResponse {
        req_id: u64,
        display_width: i32,
        display_height: i32,
        foreground_package: String,
        elements: Vec<UiNodeSummary>,
        flashed_toasts: Vec<String>,
        app_notifications: Vec<String>,
        screenshot_png_b64: Option<String>,
    },
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn wire_frame_roundtrip_control_and_fast_input() {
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
            ControlMessage::CallCommand { action: CallAction::Answer, .. } => {}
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
        };
        let f2 = input.to_wire_frame();
        assert_eq!(f2.payload.len(), FastInputEvent::PAYLOAD_LEN);
    }
}
