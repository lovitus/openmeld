package org.openmeld.helper;

import android.Manifest;
import android.content.Context;
import android.content.pm.PackageManager;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Range;
import android.view.Surface;

import java.nio.ByteBuffer;
import java.util.Collections;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Streams front or rear Android Camera2 video encoded as low-latency H.264 directly into OpenMeld's
 * desktop Virtual Webcam. Starts only on demand and releases Camera2 immediately when closed.
 */
public final class MeldCameraController {
    private final Context context;
    private final CameraManager cameraManager;
    private HandlerThread camThread;
    private Handler camHandler;
    private CameraDevice cameraDevice;
    private CameraCaptureSession captureSession;
    private MediaCodec encoder;
    private Surface inputSurface;
    private Thread drainThread;
    private final AtomicBoolean streaming = new AtomicBoolean(false);

    public MeldCameraController(Context context) {
        this.context = context;
        this.cameraManager = (CameraManager) context.getSystemService(Context.CAMERA_SERVICE);
    }

    public synchronized void configure(boolean enable, final boolean frontFacing, final int width, final int height, final int fps) {
        stop();
        if (!enable || cameraManager == null) return;
        if (context.checkSelfPermission(Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
            return;
        }
        try {
            String targetId = pickCameraId(frontFacing);
            if (targetId == null) return;

            final int w = (width > 0) ? width : 1280;
            final int h = (height > 0) ? height : 720;
            final int targetFps = (fps > 0) ? fps : 30;

            camThread = new HandlerThread("OpenMeld-Cam2");
            camThread.start();
            camHandler = new Handler(camThread.getLooper());

            MediaFormat fmt = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, w, h);
            fmt.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
            fmt.setInteger(MediaFormat.KEY_BIT_RATE, 4_500_000);
            fmt.setInteger(MediaFormat.KEY_FRAME_RATE, targetFps);
            fmt.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1);
            fmt.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
            fmt.setInteger(MediaFormat.KEY_PRIORITY, 0);
            if (android.os.Build.VERSION.SDK_INT >= 30) {
                fmt.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
            }
            fmt.setInteger("vendor.qti-ext-enc-low-latency.enable", 1);
            encoder = MediaCodec.createEncoderByType(MediaFormat.MIMETYPE_VIDEO_AVC);
            encoder.configure(fmt, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            inputSurface = encoder.createInputSurface();
            encoder.start();
            streaming.set(true);

            drainThread = new Thread(() -> {
                MediaCodec.BufferInfo info = new MediaCodec.BufferInfo();
                byte[] buf = new byte[256 * 1024];
                while (streaming.get()) {
                    try {
                        int idx = encoder.dequeueOutputBuffer(info, 25_000);
                        if (idx >= 0) {
                            if (info.size > 0) {
                                ByteBuffer ob = encoder.getOutputBuffer(idx);
                                if (ob != null) {
                                    ob.position(info.offset);
                                    ob.limit(info.offset + info.size);
                                    if (info.size > buf.length) buf = new byte[info.size];
                                    ob.get(buf, 0, info.size);
                                    HelperWire.sendCameraH264(frontFacing, w, h, info.presentationTimeUs, buf, 0, info.size);
                                }
                            }
                            encoder.releaseOutputBuffer(idx, false);
                        }
                    } catch (Exception e) {
                        break;
                    }
                }
            }, "OpenMeld-CamEnc");
            drainThread.setDaemon(true);
            drainThread.start();

            cameraManager.openCamera(targetId, new CameraDevice.StateCallback() {
                @Override
                public void onOpened(CameraDevice camera) {
                    cameraDevice = camera;
                    startPreviewSession(camera, targetFps);
                }

                @Override
                public void onDisconnected(CameraDevice camera) {
                    camera.close();
                    stop();
                }

                @Override
                public void onError(CameraDevice camera, int error) {
                    camera.close();
                    stop();
                }
            }, camHandler);
        } catch (Throwable t) {
            stop();
        }
    }

    private void startPreviewSession(final CameraDevice cam, final int fps) {
        if (inputSurface == null) return;
        try {
            cam.createCaptureSession(Collections.singletonList(inputSurface), new CameraCaptureSession.StateCallback() {
                @Override
                public void onConfigured(CameraCaptureSession session) {
                    captureSession = session;
                    try {
                        CaptureRequest.Builder req = cam.createCaptureRequest(CameraDevice.TEMPLATE_RECORD);
                        req.addTarget(inputSurface);
                        req.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_VIDEO);
                        req.set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, new Range<>(fps, fps));
                        session.setRepeatingRequest(req.build(), null, camHandler);
                    } catch (Exception ignored) {
                    }
                }

                @Override
                public void onConfigureFailed(CameraCaptureSession session) {
                }
            }, camHandler);
        } catch (Exception ignored) {
        }
    }

    private String pickCameraId(boolean front) throws Exception {
        int desired = front ? CameraCharacteristics.LENS_FACING_FRONT : CameraCharacteristics.LENS_FACING_BACK;
        String fallback = null;
        for (String id : cameraManager.getCameraIdList()) {
            if (fallback == null) fallback = id;
            CameraCharacteristics c = cameraManager.getCameraCharacteristics(id);
            Integer facing = c.get(CameraCharacteristics.LENS_FACING);
            if (facing != null && facing == desired) {
                return id;
            }
        }
        return fallback;
    }

    public synchronized void stop() {
        streaming.set(false);
        if (captureSession != null) {
            try { captureSession.close(); } catch (Exception ignored) {}
            captureSession = null;
        }
        if (cameraDevice != null) {
            try { cameraDevice.close(); } catch (Exception ignored) {}
            cameraDevice = null;
        }
        if (drainThread != null) {
            drainThread.interrupt();
            drainThread = null;
        }
        if (encoder != null) {
            try { encoder.stop(); } catch (Exception ignored) {}
            try { encoder.release(); } catch (Exception ignored) {}
            encoder = null;
        }
        if (inputSurface != null) {
            try { inputSurface.release(); } catch (Exception ignored) {}
            inputSurface = null;
        }
        if (camThread != null) {
            camThread.quitSafely();
            camThread = null;
            camHandler = null;
        }
    }
}
