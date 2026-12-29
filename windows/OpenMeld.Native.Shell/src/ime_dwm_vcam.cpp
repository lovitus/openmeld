#include "openmeld_shell.h"
#include <imm.h>
#include <dwmapi.h>
#include <unknwn.h>
#include <string>

// Positions native Windows Chinese/Japanese/Korean IME composition & candidate popups
// directly underneath the Android input caret inside PhoneScreenWindow / FusionWindow.
OM_API void om_ime_set_caret_pos(HWND hwnd, int caret_x, int caret_y, int caret_height) {
    if (!hwnd) return;
    HIMC himc = ImmGetContext(hwnd);
    if (!himc) return;

    int safeX = (caret_x >= 0) ? caret_x : 0;
    int safeY = (caret_y >= 0) ? caret_y : 0;
    int safeH = (caret_height > 0) ? caret_height : 22;

    COMPOSITIONFORM cf{};
    cf.dwStyle = CFS_POINT;
    cf.ptCurrentPos.x = safeX;
    cf.ptCurrentPos.y = safeY;
    ImmSetCompositionWindow(himc, &cf);

    CANDIDATEFORM cand{};
    cand.dwIndex = 0;
    cand.dwStyle = CFS_EXCLUDE;
    cand.ptCurrentPos.x = safeX;
    cand.ptCurrentPos.y = safeY + safeH;
    cand.rcArea.left = safeX;
    cand.rcArea.top = safeY;
    cand.rcArea.right = safeX + 4;
    cand.rcArea.bottom = safeY + safeH;
    ImmSetCandidateWindow(himc, &cand);

    ImmReleaseContext(hwnd, himc);
}

// Applies Windows 11 Mica backdrop + rounded window corners + dark/light titlebar
// while remaining 100% safe (with attribute 19 dark-titlebar fallback) on Windows 10 19041+.
OM_API void om_window_apply_fluent_chrome(HWND hwnd, int dark_mode) {
    if (!hwnd) return;
    BOOL useDark = dark_mode ? TRUE : FALSE;
    // DWMWA_USE_IMMERSIVE_DARK_MODE = 20 (fallback 19 on older Win10 builds)
    if (FAILED(DwmSetWindowAttribute(hwnd, 20, &useDark, sizeof(useDark)))) {
        DwmSetWindowAttribute(hwnd, 19, &useDark, sizeof(useDark));
    }

    // DWMWA_WINDOW_CORNER_PREFERENCE = 33, DWMWCP_ROUND = 2
    DWORD cornerPref = 2;
    DwmSetWindowAttribute(hwnd, 33, &cornerPref, sizeof(cornerPref));

    // DWMWA_SYSTEMBACKDROP_TYPE = 38, DWMSBT_MAINWINDOW (Mica) = 2
    DWORD backdropType = 2;
    DwmSetWindowAttribute(hwnd, 38, &backdropType, sizeof(backdropType));
}

// Locates Windows Explorer's SHELLDLL_DefView desktop icon host (under Progman or WorkerW)
// after sending 0x052C (wParam=0xD, lParam=1) to Progman so pinned desktop widgets parented via
// GWLP_HWNDPARENT / SetParent remain visible across Win+D ("Show Desktop") on Win10 19045 & Win11.
OM_API HWND om_desktop_find_shelldll_defview(void) {
    HWND progman = FindWindowW(L"Progman", nullptr);
    if (progman != nullptr) {
        DWORD_PTR msgResult = 0;
        SendMessageTimeoutW(progman, 0x052C, 0xD, 1, SMTO_NORMAL, 250, &msgResult);

        HWND defView = FindWindowExW(progman, nullptr, L"SHELLDLL_DefView", nullptr);
        if (defView != nullptr) {
            return defView;
        }
    }

    HWND worker = nullptr;
    while ((worker = FindWindowExW(nullptr, worker, L"WorkerW", nullptr)) != nullptr) {
        HWND defView = FindWindowExW(worker, nullptr, L"SHELLDLL_DefView", nullptr);
        if (defView != nullptr) {
            return defView;
        }
    }
    return nullptr;
}

namespace {

// Dynamic runtime loader for Windows 11 MFCreateVirtualCamera (mfvirtualcamera.dll)
// so openmeld_shell.dll loads cleanly on BOTH Windows 10 19045 AND Windows 11 22621+!
struct VirtualCamSession {
    HMODULE hMfVCamDll = nullptr;
    IUnknown* vcamObj = nullptr;
};

typedef HRESULT(STDAPICALLTYPE* PFN_MFCreateVirtualCamera)(
    int type,
    int lifetime,
    int access,
    LPCWSTR friendlyName,
    LPCWSTR sourceId,
    const GUID* categories,
    ULONG categoryCount,
    IUnknown** virtualCamera);

} // namespace

OM_API void* om_vcam_start(const wchar_t* friendly_name) {
    auto* sess = new VirtualCamSession();
    sess->hMfVCamDll = LoadLibraryW(L"mfvirtualcamera.dll");
    if (sess->hMfVCamDll) {
        auto fn = reinterpret_cast<PFN_MFCreateVirtualCamera>(
            GetProcAddress(sess->hMfVCamDll, "MFCreateVirtualCamera"));
        if (fn) {
            // MFVirtualCameraType_SoftwareCameraSource = 0, Session = 0, CurrentUser = 0
            IUnknown* cam = nullptr;
            HRESULT hr = fn(
                0, 0, 0,
                friendly_name ? friendly_name : L"OpenMeld Android Camera",
                L"{4F4D454C-4456-4341-4D00-000000000001}",
                nullptr, 0, &cam);
            if (SUCCEEDED(hr) && cam) {
                sess->vcamObj = cam;
            }
        }
    }
    return sess;
}

OM_API void om_vcam_stop(void* vcam_handle) {
    if (!vcam_handle) return;
    auto* sess = static_cast<VirtualCamSession*>(vcam_handle);
    if (sess->vcamObj) {
        sess->vcamObj->Release();
        sess->vcamObj = nullptr;
    }
    if (sess->hMfVCamDll) {
        FreeLibrary(sess->hMfVCamDll);
        sess->hMfVCamDll = nullptr;
    }
    delete sess;
}
