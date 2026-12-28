(() => {
  let ws = null;
  let allApps = [];
  const windows = new Map(); // displayId -> { winEl, canvas, ctx, decoder, remoteW, remoteH }
  const pendingAppWindows = new Map(); // packageName -> windowObj

  const authOverlay = document.getElementById("auth-overlay");
  const desktopStage = document.getElementById("desktop-stage");
  const codeInput = document.getElementById("code-input");
  const authError = document.getElementById("auth-error");
  const windowsLayer = document.getElementById("windows-layer");
  const startDrawer = document.getElementById("start-drawer");
  const notifDrawer = document.getElementById("notif-drawer");
  const appGrid = document.getElementById("app-grid");
  const appFilter = document.getElementById("app-filter");
  const notifList = document.getElementById("notif-list");
  const deviceBadge = document.getElementById("device-badge");

  document.getElementById("connect-btn").onclick = () => {
    const code = codeInput.value.trim();
    if (!code) return;
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    ws = new WebSocket(`${proto}//${location.host}/ws?code=${encodeURIComponent(code)}`);
    ws.binaryType = "arraybuffer";

    ws.onopen = () => {
      authOverlay.classList.add("hidden");
      desktopStage.classList.remove("hidden");
      sendJson({ type: "list_apps_request", include_icons: false });
    };
    ws.onerror = () => {
      authError.textContent = "连接失败：请检查 6 位连接码是否正确。";
    };
    ws.onmessage = (ev) => {
      if (typeof ev.data === "string") {
        handleControlJson(JSON.parse(ev.data));
      } else {
        handleBinaryFrame(new Uint8Array(ev.data));
      }
    };
  };

  function sendJson(obj) {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(obj));
    }
  }

  function handleControlJson(msg) {
    switch (msg.type) {
      case "device_hello":
        deviceBadge.textContent = `${msg.manufacturer} ${msg.model} (Android ${msg.android_release})`;
        break;
      case "list_apps_response":
        allApps = msg.apps || [];
        renderApps();
        break;
      case "display_opened": {
        const id = msg.display_id;
        if (msg.package_name && pendingAppWindows.has(msg.package_name)) {
          const wObj = pendingAppWindows.get(msg.package_name);
          pendingAppWindows.delete(msg.package_name);
          wObj.displayId = id;
          wObj.remoteW = msg.width;
          wObj.remoteH = msg.height;
          windows.set(id, wObj);
        }
        break;
      }
      case "notification_posted": {
        const card = document.createElement("div");
        card.className = "notif-card";
        card.innerHTML = `<strong>${escapeHtml(msg.app_name)} · ${escapeHtml(msg.title)}</strong><div>${escapeHtml(msg.body)}</div>`;
        notifList.prepend(card);
        break;
      }
    }
  }

  function handleBinaryFrame(bytes) {
    if (bytes.length < 18 || bytes[0] !== 0x02) return;
    const view = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength);
    const displayId = view.getInt32(1, false);
    const flags = bytes[13];
    const width = view.getUint16(14, false);
    const height = view.getUint16(16, false);
    const nal = bytes.subarray(18);

    const wObj = windows.get(displayId);
    if (!wObj) return;
    wObj.remoteW = width || wObj.remoteW;
    wObj.remoteH = height || wObj.remoteH;

    if ("VideoDecoder" in window) {
      if (!wObj.decoder) {
        wObj.decoder = new VideoDecoder({
          output: (frame) => {
            if (wObj.canvas.width !== frame.displayWidth || wObj.canvas.height !== frame.displayHeight) {
              wObj.canvas.width = frame.displayWidth;
              wObj.canvas.height = frame.displayHeight;
            }
            wObj.ctx.drawImage(frame, 0, 0);
            frame.close();
          },
          error: () => {}
        });
        wObj.decoder.configure({ codec: "avc1.42E01F", optimizeForLatency: true });
      }
      if ((flags & 0x02) !== 0) {
        wObj.spsPps = nal.slice();
        return;
      }
      let chunkData = nal;
      const isKey = (flags & 0x01) !== 0;
      if (isKey && wObj.spsPps) {
        const merged = new Uint8Array(wObj.spsPps.length + nal.length);
        merged.set(wObj.spsPps, 0);
        merged.set(nal, wObj.spsPps.length);
        chunkData = merged;
      }
      try {
        wObj.decoder.decode(new EncodedVideoChunk({
          type: isKey ? "key" : "delta",
          timestamp: performance.now() * 1000,
          data: chunkData
        }));
      } catch (_) {}
    }
  }

  function spawnWindow(title, displayId, pkgName) {
    if (windows.size >= 4) {
      alert("浏览器桌面最多同时开启 4 个设备窗口");
      return;
    }
    const winEl = document.createElement("div");
    winEl.className = "meld-win";
    winEl.style.width = "380px";
    winEl.style.height = "680px";
    winEl.style.left = `${60 + windows.size * 44}px`;
    winEl.style.top = `${40 + windows.size * 28}px`;

    winEl.innerHTML = `
      <div class="meld-titlebar">
        <span>${escapeHtml(title)}</span>
        <button class="close-win">✕</button>
      </div>
      <div class="meld-canvas-wrap"><canvas width="720" height="1280"></canvas></div>
      <div class="meld-navbar">
        <button data-key="4">◀</button>
        <button data-key="3">●</button>
        <button data-key="187">■</button>
      </div>
    `;
    windowsLayer.appendChild(winEl);

    const canvas = winEl.querySelector("canvas");
    const wObj = {
      displayId,
      winEl,
      canvas,
      ctx: canvas.getContext("2d"),
      decoder: null,
      spsPps: null,
      remoteW: 960,
      remoteH: 1280
    };

    if (displayId >= 0) windows.set(displayId, wObj);
    else if (pkgName) pendingAppWindows.set(pkgName, wObj);

    // Drag window by titlebar
    const bar = winEl.querySelector(".meld-titlebar");
    let dragOffX = 0, dragOffY = 0, dragging = false;
    bar.onmousedown = (e) => {
      dragging = true;
      dragOffX = e.clientX - winEl.offsetLeft;
      dragOffY = e.clientY - winEl.offsetTop;
    };
    window.addEventListener("mousemove", (e) => {
      if (!dragging) return;
      winEl.style.left = `${e.clientX - dragOffX}px`;
      winEl.style.top = `${e.clientY - dragOffY}px`;
    });
    window.addEventListener("mouseup", () => { dragging = false; });

    // Touch / Mouse forwarding
    let down = false;
    const sendTouch = (action, e) => {
      if (wObj.displayId < 0) return;
      const r = canvas.getBoundingClientRect();
      const x1 = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)) * wObj.remoteW;
      const y1 = Math.max(0, Math.min(1, (e.clientY - r.top) / r.height)) * wObj.remoteH;
      sendJson({
        kind: 0, display_id: wObj.displayId, action, pointer_count: 1,
        x1, y1, x2: 0, y2: 0, scroll_x: 0, scroll_y: 0, keycode: 0, meta_state: 0
      });
    };
    canvas.onmousedown = (e) => { down = true; sendTouch(0, e); };
    canvas.onmousemove = (e) => { if (down) sendTouch(2, e); };
    canvas.onmouseup = (e) => { if (down) { down = false; sendTouch(1, e); } };

    winEl.querySelectorAll("[data-key]").forEach((btn) => {
      btn.onclick = () => {
        const kc = parseInt(btn.getAttribute("data-key"), 10);
        [0, 1].forEach((act) => sendJson({
          kind: 2, display_id: Math.max(0, wObj.displayId), action: act, pointer_count: 0,
          x1: 0, y1: 0, x2: 0, y2: 0, scroll_x: 0, scroll_y: 0, keycode: kc, meta_state: 0
        }));
      };
    });

    winEl.querySelector(".close-win").onclick = () => {
      if (wObj.displayId >= 0) {
        sendJson({ type: "close_display", display_id: wObj.displayId });
        windows.delete(wObj.displayId);
      }
      if (wObj.decoder) { try { wObj.decoder.close(); } catch (_) {} }
      winEl.remove();
    };
  }

  function renderApps() {
    const q = appFilter.value.trim().toLowerCase();
    appGrid.innerHTML = "";
    allApps
      .filter((a) => !q || a.label.toLowerCase().includes(q) || a.package_name.toLowerCase().includes(q))
      .forEach((app) => {
        const b = document.createElement("button");
        b.className = "app-item";
        b.textContent = app.label;
        b.onclick = () => {
          startDrawer.classList.add("hidden");
          spawnWindow(app.label, -1, app.package_name);
          sendJson({
            type: "open_meld_app_display",
            package_name: app.package_name,
            width: 960,
            height: 1280,
            dpi: 220,
            bitrate_bps: 5000000
          });
        };
        appGrid.appendChild(b);
      });
  }

  appFilter.oninput = renderApps;
  document.getElementById("start-btn").onclick = () => startDrawer.classList.toggle("hidden");
  document.getElementById("notif-btn").onclick = () => notifDrawer.classList.toggle("hidden");
  document.getElementById("main-screen-btn").onclick = () => {
    spawnWindow("Phone Screen", 0, null);
    sendJson({ type: "open_main_display", max_size: 1280, bitrate_bps: 6000000, max_fps: 60 });
  };

  function escapeHtml(s) {
    return String(s || "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }
})();
