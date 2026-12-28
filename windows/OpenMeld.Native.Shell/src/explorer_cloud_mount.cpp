#include "openmeld_shell.h"
typedef LONG NTSTATUS;
#include <cfapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <string>
#include <vector>
#include <mutex>

#ifndef STATUS_SUCCESS
#define STATUS_SUCCESS ((NTSTATUS)0x00000000L)
#endif
#ifndef STATUS_UNSUCCESSFUL
#define STATUS_UNSUCCESSFUL ((NTSTATUS)0xC0000001L)
#endif

namespace {

struct CloudMountContext {
    std::wstring deviceId;
    std::wstring displayName;
    std::wstring rootPath;
    std::wstring clsidStr;
    CF_CONNECTION_KEY connectionKey{};
    bool cfConnected = false;
    OmFetchRangeCallback fetchCb = nullptr;
};

static std::mutex g_mountsMtx;
static std::vector<CloudMountContext*> g_activeMounts;

// Deterministic per-device Shell Namespace CLSID so the connected phone/tablet appears directly
// in Windows 10 & Windows 11 File Explorer left navigation pane without requiring MSIX packaging!
std::wstring BuildExplorerNamespaceClsid(const std::wstring& deviceId) {
    uint32_t hash = 2166136261u;
    for (wchar_t c : deviceId) {
        hash ^= static_cast<uint32_t>(c);
        hash *= 16777619u;
    }
    wchar_t buf[64];
    swprintf_s(buf, L"{4F4D454C-4400-4A2B-9C11-%012llX}", static_cast<unsigned long long>(hash));
    return buf;
}

void RegisterExplorerSidebarPin(const std::wstring& clsid, const std::wstring& displayName, const std::wstring& targetFolder) {
    std::wstring clsBase = L"Software\\Classes\\CLSID\\" + clsid;
    HKEY hKey = nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, clsBase.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetValueExW(hKey, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(displayName.c_str()), static_cast<DWORD>((displayName.size() + 1) * sizeof(wchar_t)));
        DWORD pinned = 1;
        RegSetValueExW(hKey, L"System.IsPinnedToNameSpaceTree", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&pinned), sizeof(DWORD));
        DWORD sortOrder = 0x42;
        RegSetValueExW(hKey, L"SortOrderIndex", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&sortOrder), sizeof(DWORD));
        RegCloseKey(hKey);
    }

    std::wstring iconKey = clsBase + L"\\DefaultIcon";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, iconKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        std::wstring iconVal = L"%SystemRoot%\\System32\\imageres.dll,-196"; // Modern phone/tablet icon
        RegSetValueExW(hKey, nullptr, 0, REG_EXPAND_SZ, reinterpret_cast<const BYTE*>(iconVal.c_str()), static_cast<DWORD>((iconVal.size() + 1) * sizeof(wchar_t)));
        RegCloseKey(hKey);
    }

    std::wstring inprocKey = clsBase + L"\\InProcServer32";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, inprocKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        std::wstring dll = L"%SystemRoot%\\System32\\shell32.dll";
        std::wstring model = L"Apartment";
        RegSetValueExW(hKey, nullptr, 0, REG_EXPAND_SZ, reinterpret_cast<const BYTE*>(dll.c_str()), static_cast<DWORD>((dll.size() + 1) * sizeof(wchar_t)));
        RegSetValueExW(hKey, L"ThreadingModel", 0, REG_SZ, reinterpret_cast<const BYTE*>(model.c_str()), static_cast<DWORD>((model.size() + 1) * sizeof(wchar_t)));
        RegCloseKey(hKey);
    }

    std::wstring instKey = clsBase + L"\\Instance";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, instKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        std::wstring folderShortcutClsid = L"{0E5AAE11-A475-4c5b-AB00-C66DE400274E}";
        RegSetValueExW(hKey, L"CLSID", 0, REG_SZ, reinterpret_cast<const BYTE*>(folderShortcutClsid.c_str()), static_cast<DWORD>((folderShortcutClsid.size() + 1) * sizeof(wchar_t)));
        RegCloseKey(hKey);
    }

    std::wstring propKey = clsBase + L"\\Instance\\InitPropertyBag";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, propKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        DWORD attrs = FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_READONLY;
        RegSetValueExW(hKey, L"Attributes", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&attrs), sizeof(DWORD));
        RegSetValueExW(hKey, L"TargetFolderPath", 0, REG_SZ, reinterpret_cast<const BYTE*>(targetFolder.c_str()), static_cast<DWORD>((targetFolder.size() + 1) * sizeof(wchar_t)));
        RegCloseKey(hKey);
    }

    std::wstring shellFolderKey = clsBase + L"\\ShellFolder";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, shellFolderKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        DWORD flags = 0xF080004Du;
        DWORD mask = 0xF090004Du;
        RegSetValueExW(hKey, L"FolderValueFlags", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&flags), sizeof(DWORD));
        RegSetValueExW(hKey, L"Attributes", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&mask), sizeof(DWORD));
        RegCloseKey(hKey);
    }

    std::wstring nsKey = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Desktop\\NameSpace\\" + clsid;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, nsKey.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetValueExW(hKey, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(displayName.c_str()), static_cast<DWORD>((displayName.size() + 1) * sizeof(wchar_t)));
        RegCloseKey(hKey);
    }

    SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, targetFolder.c_str(), nullptr);
}

void UnregisterExplorerSidebarPin(const std::wstring& clsid) {
    std::wstring nsKey = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Desktop\\NameSpace\\" + clsid;
    RegDeleteTreeW(HKEY_CURRENT_USER, nsKey.c_str());
    std::wstring clsBase = L"Software\\Classes\\CLSID\\" + clsid;
    RegDeleteTreeW(HKEY_CURRENT_USER, clsBase.c_str());
}

void CALLBACK OnCfFetchData(
    const CF_CALLBACK_INFO* callbackInfo,
    const CF_CALLBACK_PARAMETERS* callbackParameters)
{
    if (!callbackInfo || !callbackParameters) return;
    auto* ctx = reinterpret_cast<CloudMountContext*>(callbackInfo->CallbackContext);
    if (!ctx || !ctx->fetchCb) return;

    const wchar_t* relPath = static_cast<const wchar_t*>(callbackInfo->FileIdentity);
    if (!relPath) relPath = callbackInfo->NormalizedPath;

    uint64_t reqOffset = static_cast<uint64_t>(callbackParameters->FetchData.RequiredFileOffset.QuadPart);
    uint64_t reqLen = static_cast<uint64_t>(callbackParameters->FetchData.RequiredLength.QuadPart);

    const uint32_t chunkCap = 256 * 1024;
    std::vector<uint8_t> chunk(chunkCap);
    uint64_t curOffset = reqOffset;
    uint64_t remaining = reqLen;

    while (remaining > 0) {
        uint32_t ask = static_cast<uint32_t>(remaining > chunkCap ? chunkCap : remaining);
        uint32_t actualRead = 0;
        int rc = ctx->fetchCb(relPath, curOffset, ask, chunk.data(), &actualRead);
        if (rc != 0) {
            CF_OPERATION_INFO opInfo{};
            opInfo.StructSize = sizeof(opInfo);
            opInfo.Type = CF_OPERATION_TYPE_TRANSFER_DATA;
            opInfo.ConnectionKey = callbackInfo->ConnectionKey;
            opInfo.TransferKey = callbackInfo->TransferKey;

            CF_OPERATION_PARAMETERS opParams{};
            opParams.ParamSize = sizeof(opParams);
            opParams.TransferData.CompletionStatus = STATUS_UNSUCCESSFUL;
            opParams.TransferData.Buffer = nullptr;
            opParams.TransferData.Offset.QuadPart = static_cast<LONGLONG>(curOffset);
            opParams.TransferData.Length.QuadPart = 0;
            CfExecute(&opInfo, &opParams);
            return;
        }

        CF_OPERATION_INFO opInfo{};
        opInfo.StructSize = sizeof(opInfo);
        opInfo.Type = CF_OPERATION_TYPE_TRANSFER_DATA;
        opInfo.ConnectionKey = callbackInfo->ConnectionKey;
        opInfo.TransferKey = callbackInfo->TransferKey;

        CF_OPERATION_PARAMETERS opParams{};
        opParams.ParamSize = sizeof(opParams);
        opParams.TransferData.CompletionStatus = STATUS_SUCCESS;
        opParams.TransferData.Buffer = chunk.data();
        opParams.TransferData.Offset.QuadPart = static_cast<LONGLONG>(curOffset);
        opParams.TransferData.Length.QuadPart = static_cast<LONGLONG>(actualRead);
        CfExecute(&opInfo, &opParams);

        if (actualRead == 0) break;
        curOffset += actualRead;
        remaining = (actualRead >= remaining) ? 0 : (remaining - actualRead);
    }
}

static CF_CALLBACK_REGISTRATION g_cfCallbacks[] = {
    { CF_CALLBACK_TYPE_FETCH_DATA, OnCfFetchData },
    CF_CALLBACK_REGISTRATION_END
};

} // namespace

OM_API void* om_cf_mount_device(
    const wchar_t* device_id,
    const wchar_t* display_name,
    const wchar_t* local_root_path,
    OmFetchRangeCallback fetch_callback)
{
    if (!device_id || !display_name || !local_root_path) return nullptr;
    SHCreateDirectoryExW(nullptr, local_root_path, nullptr);

    auto* ctx = new CloudMountContext();
    ctx->deviceId = device_id;
    ctx->displayName = display_name;
    ctx->rootPath = local_root_path;
    ctx->clsidStr = BuildExplorerNamespaceClsid(ctx->deviceId);
    ctx->fetchCb = fetch_callback;

    // 1. Pin directly into File Explorer Navigation Pane (works on Windows 10 19045 & Windows 11 22621+)
    RegisterExplorerSidebarPin(ctx->clsidStr, ctx->displayName, ctx->rootPath);

    // 2. Register & connect Windows Cloud Files SyncRoot (cldapi.dll) for on-demand streaming hydration
    static const GUID kOpenMeldProviderId = {
        0x4f4d454c, 0x4400, 0x4a2b, { 0x9c, 0x11, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 }
    };
    CF_SYNC_REGISTRATION reg{};
    reg.StructSize = sizeof(reg);
    reg.ProviderName = L"OpenMeld";
    reg.ProviderVersion = L"0.1.0";
    reg.SyncRootIdentity = device_id;
    reg.SyncRootIdentityLength = static_cast<DWORD>((wcslen(device_id) + 1) * sizeof(wchar_t));
    reg.ProviderId = kOpenMeldProviderId;

    CF_SYNC_POLICIES policies{};
    policies.StructSize = sizeof(policies);
    policies.Hydration.Primary = CF_HYDRATION_POLICY_FULL;
    policies.Population.Primary = CF_POPULATION_POLICY_FULL;
    policies.InSync = CF_INSYNC_POLICY_NONE;
    policies.HardLink = CF_HARDLINK_POLICY_NONE;

    HRESULT hr = CfRegisterSyncRoot(local_root_path, &reg, &policies, CF_REGISTER_FLAG_UPDATE);
    if (SUCCEEDED(hr)) {
        hr = CfConnectSyncRoot(
            local_root_path,
            g_cfCallbacks,
            ctx,
            CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO | CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH,
            &ctx->connectionKey);
        ctx->cfConnected = SUCCEEDED(hr);
    }

    std::lock_guard<std::mutex> lk(g_mountsMtx);
    g_activeMounts.push_back(ctx);
    return ctx;
}

OM_API int om_cf_create_placeholder(
    const wchar_t* local_root_path,
    const wchar_t* relative_name,
    int is_directory,
    uint64_t file_size,
    int64_t modified_unix_ms)
{
    if (!local_root_path || !relative_name) return -1;

    // Convert Unix ms to Windows FILETIME (100ns intervals since Jan 1, 1601)
    LONGLONG ftTicks = (modified_unix_ms * 10000LL) + 116444736000000000LL;
    LARGE_INTEGER ft{};
    ft.QuadPart = ftTicks;

    CF_PLACEHOLDER_CREATE_INFO info{};
    info.RelativeFileName = relative_name;
    info.FileIdentity = relative_name;
    info.FileIdentityLength = static_cast<DWORD>((wcslen(relative_name) + 1) * sizeof(wchar_t));
    info.Flags = CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC;
    info.FsMetadata.BasicInfo.CreationTime = ft;
    info.FsMetadata.BasicInfo.LastAccessTime = ft;
    info.FsMetadata.BasicInfo.LastWriteTime = ft;
    info.FsMetadata.BasicInfo.ChangeTime = ft;

    if (is_directory) {
        info.FsMetadata.BasicInfo.FileAttributes = FILE_ATTRIBUTE_DIRECTORY;
        info.FsMetadata.FileSize.QuadPart = 0;
    } else {
        info.FsMetadata.BasicInfo.FileAttributes = FILE_ATTRIBUTE_NORMAL;
        info.FsMetadata.FileSize.QuadPart = static_cast<LONGLONG>(file_size);
    }

    DWORD processed = 0;
    HRESULT hr = CfCreatePlaceholders(local_root_path, &info, 1, CF_CREATE_FLAG_NONE, &processed);
    if (SUCCEEDED(hr)) return 0;

    // Fallback when directory already exists or SyncRoot uses regular directories
    if (is_directory) {
        std::wstring sub = std::wstring(local_root_path) + L"\\" + relative_name;
        SHCreateDirectoryExW(nullptr, sub.c_str(), nullptr);
        return 0;
    }
    return -1;
}

OM_API void om_cf_unmount_device(void* mount_handle) {
    if (!mount_handle) return;
    auto* ctx = static_cast<CloudMountContext*>(mount_handle);
    if (ctx->cfConnected) {
        CfDisconnectSyncRoot(ctx->connectionKey);
        CfUnregisterSyncRoot(ctx->rootPath.c_str());
    }
    UnregisterExplorerSidebarPin(ctx->clsidStr);
    {
        std::lock_guard<std::mutex> lk(g_mountsMtx);
        g_activeMounts.erase(
            std::remove(g_activeMounts.begin(), g_activeMounts.end(), ctx),
            g_activeMounts.end());
    }
    delete ctx;
}
