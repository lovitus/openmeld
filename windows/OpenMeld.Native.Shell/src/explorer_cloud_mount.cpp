#include "openmeld_shell.h"
typedef LONG NTSTATUS;
#include <cfapi.h>
#include <sddl.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Security.Cryptography.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.Storage.Provider.h>
#include <atomic>
#include <cstddef>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>
#include <sstream>
#include <mutex>
#include <algorithm>

#ifndef STATUS_SUCCESS
#define STATUS_SUCCESS ((NTSTATUS)0x00000000L)
#endif
#ifndef STATUS_UNSUCCESSFUL
#define STATUS_UNSUCCESSFUL ((NTSTATUS)0xC0000001L)
#endif
#ifndef STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE
#define STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE ((NTSTATUS)0xC000CF11L)
#endif
#ifndef STATUS_CLOUD_FILE_UNSUCCESSFUL
#define STATUS_CLOUD_FILE_UNSUCCESSFUL ((NTSTATUS)0xC000CF12L)
#endif
#ifndef FILE_ATTRIBUTE_PINNED
#define FILE_ATTRIBUTE_PINNED 0x00080000
#endif
#ifndef FILE_ATTRIBUTE_UNPINNED
#define FILE_ATTRIBUTE_UNPINNED 0x00100000
#endif
#ifndef FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
#define FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS 0x00400000
#endif
#ifndef FIND_FIRST_EX_ON_DISK_ENTRIES_ONLY
#define FIND_FIRST_EX_ON_DISK_ENTRIES_ONLY 0x00000004
#endif
#ifndef ERROR_CLOUD_FILE_METADATA_CORRUPT
#define ERROR_CLOUD_FILE_METADATA_CORRUPT 363L
#endif

namespace {

static constexpr uint32_t kHydrationChunkBytes = 1048576u;        // 1 MiB (1:1 HydrationStream.ChunkSize)
static constexpr LONGLONG kFileTimeOneSecondTicks = 10000000LL;   // 1s tolerance (10,000,000 FILETIME 100ns ticks)
static constexpr LONGLONG kUnixEpochToFileTimeTicks = 116444736000000000LL;

struct ActiveFetchCancelToken {
    std::atomic<bool> cancelled{ false };
};

struct CloudMountContext {
    std::wstring deviceId;
    std::wstring displayName;
    std::wstring rootPath;
    std::wstring clsidStr;
    std::wstring syncRootId;
    CF_CONNECTION_KEY connectionKey{};
    bool cfConnected = false;
    bool usedFallbackSidebarPin = false;
    std::atomic<bool> unmounting{ false };
    OmFetchRangeCallback fetchDataCb = nullptr;
    OmFetchDirEntriesCallback fetchDirCb = nullptr;

    std::mutex fetchesMtx;
    std::unordered_map<LONGLONG, std::vector<std::shared_ptr<ActiveFetchCancelToken>>> activeFetches;

    void CancelAllFetches() {
        std::lock_guard<std::mutex> lk(fetchesMtx);
        for (auto& kv : activeFetches) {
            for (auto& tok : kv.second) {
                if (tok) tok->cancelled.store(true);
            }
        }
    }
};

static std::mutex g_mountsMtx;
static std::vector<CloudMountContext*> g_activeMounts;

// Resolves "<CurrentExecutable>,0" so Windows Explorer displays OpenMeld.exe's embedded
// Green Penguin + 4-Pane Frosted Glass icon (index 0) next to the mounted Android device.
std::wstring GetCurrentExecutableIconResource() {
    std::wstring buf(MAX_PATH, L'\0');
    while (true) {
        DWORD len = GetModuleFileNameW(nullptr, buf.data(), static_cast<DWORD>(buf.size()));
        if (len == 0) {
            return L"%SystemRoot%\\System32\\imageres.dll,-196";
        }
        if (len < buf.size() - 1u) {
            buf.resize(len);
            return buf + L",0";
        }
        if (buf.size() >= 32768u) {
            buf.resize(len);
            return buf + L",0";
        }
        buf.resize(buf.size() * 2u, L'\0');
    }
}

std::wstring GetCurrentUserSidString() {
    HANDLE hToken = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &hToken) || !hToken) {
        return L"S-1-5-18";
    }
    DWORD needed = 0;
    GetTokenInformation(hToken, TokenUser, nullptr, 0, &needed);
    if (needed == 0) {
        CloseHandle(hToken);
        return L"S-1-5-18";
    }
    std::vector<uint8_t> tokenBuf(needed, 0u);
    std::wstring result = L"S-1-5-18";
    if (GetTokenInformation(hToken, TokenUser, tokenBuf.data(), needed, &needed)) {
        const auto* tu = reinterpret_cast<const TOKEN_USER*>(tokenBuf.data());
        LPWSTR sidStr = nullptr;
        if (tu->User.Sid && ConvertSidToStringSidW(tu->User.Sid, &sidStr) && sidStr) {
            result = sidStr;
            LocalFree(sidStr);
        }
    }
    CloseHandle(hToken);
    return result;
}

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

void RegSetStringIfChanged(HKEY hKey, const wchar_t* valueName, DWORD regType, const std::wstring& val) {
    DWORD existingType = 0;
    DWORD existingBytes = 0;
    const DWORD desiredBytes = static_cast<DWORD>((val.size() + 1u) * sizeof(wchar_t));
    if (RegQueryValueExW(hKey, valueName, nullptr, &existingType, nullptr, &existingBytes) == ERROR_SUCCESS
        && existingType == regType
        && existingBytes == desiredBytes) {
        std::vector<uint8_t> cur(existingBytes, 0u);
        if (RegQueryValueExW(hKey, valueName, nullptr, &existingType, cur.data(), &existingBytes) == ERROR_SUCCESS
            && std::memcmp(cur.data(), val.c_str(), desiredBytes) == 0) {
            return;
        }
    }
    RegSetValueExW(hKey, valueName, 0, regType, reinterpret_cast<const BYTE*>(val.c_str()), desiredBytes);
}

void RegSetDwordIfChanged(HKEY hKey, const wchar_t* valueName, DWORD val) {
    DWORD existingType = 0;
    DWORD existingVal = 0;
    DWORD existingBytes = sizeof(DWORD);
    if (RegQueryValueExW(hKey, valueName, nullptr, &existingType, reinterpret_cast<BYTE*>(&existingVal), &existingBytes) == ERROR_SUCCESS
        && existingType == REG_DWORD
        && existingBytes == sizeof(DWORD)
        && existingVal == val) {
        return;
    }
    RegSetValueExW(hKey, valueName, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&val), sizeof(DWORD));
}

void RegisterExplorerSidebarPin(
    const std::wstring& clsid,
    const std::wstring& displayName,
    const std::wstring& targetFolder,
    const std::wstring& iconResource)
{
    std::wstring clsBase = L"Software\\Classes\\CLSID\\" + clsid;
    HKEY hKey = nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, clsBase.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetStringIfChanged(hKey, nullptr, REG_SZ, displayName);
        RegSetDwordIfChanged(hKey, L"System.IsPinnedToNameSpaceTree", 1u);
        RegSetDwordIfChanged(hKey, L"SortOrderIndex", 0x42u);
        RegCloseKey(hKey);
    }

    std::wstring iconKey = clsBase + L"\\DefaultIcon";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, iconKey.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        DWORD iconRegType = (iconResource.find(L'%') != std::wstring::npos) ? REG_EXPAND_SZ : REG_SZ;
        RegSetStringIfChanged(hKey, nullptr, iconRegType, iconResource);
        RegCloseKey(hKey);
    }

    std::wstring inprocKey = clsBase + L"\\InProcServer32";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, inprocKey.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetStringIfChanged(hKey, nullptr, REG_EXPAND_SZ, L"%SystemRoot%\\System32\\shell32.dll");
        RegSetStringIfChanged(hKey, L"ThreadingModel", REG_SZ, L"Apartment");
        RegCloseKey(hKey);
    }

    std::wstring instKey = clsBase + L"\\Instance";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, instKey.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetStringIfChanged(hKey, L"CLSID", REG_SZ, L"{0E5AAE11-A475-4c5b-AB00-C66DE400274E}");
        RegCloseKey(hKey);
    }

    std::wstring propKey = clsBase + L"\\Instance\\InitPropertyBag";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, propKey.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetDwordIfChanged(hKey, L"Attributes", FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_READONLY);
        RegSetStringIfChanged(hKey, L"TargetFolderPath", REG_SZ, targetFolder);
        RegCloseKey(hKey);
    }

    std::wstring shellFolderKey = clsBase + L"\\ShellFolder";
    if (RegCreateKeyExW(HKEY_CURRENT_USER, shellFolderKey.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetDwordIfChanged(hKey, L"FolderValueFlags", 0xF080004Du);
        RegSetDwordIfChanged(hKey, L"Attributes", 0xF090004Du);
        RegCloseKey(hKey);
    }

    std::wstring nsKey = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Desktop\\NameSpace\\" + clsid;
    if (RegCreateKeyExW(HKEY_CURRENT_USER, nsKey.c_str(), 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &hKey, nullptr) == ERROR_SUCCESS) {
        RegSetStringIfChanged(hKey, nullptr, REG_SZ, displayName);
        RegCloseKey(hKey);
    }

    SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, targetFolder.c_str(), nullptr);
}

void UnregisterExplorerSidebarPinIfPresent(const std::wstring& clsid) {
    HKEY hProbe = nullptr;
    std::wstring nsKey = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Desktop\\NameSpace\\" + clsid;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, nsKey.c_str(), 0, KEY_READ, &hProbe) == ERROR_SUCCESS) {
        RegCloseKey(hProbe);
        RegDeleteTreeW(HKEY_CURRENT_USER, nsKey.c_str());
    }
    std::wstring clsBase = L"Software\\Classes\\CLSID\\" + clsid;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, clsBase.c_str(), 0, KEY_READ, &hProbe) == ERROR_SUCCESS) {
        RegCloseKey(hProbe);
        RegDeleteTreeW(HKEY_CURRENT_USER, clsBase.c_str());
    }
}

// Registers the SyncRoot via Windows.Storage.Provider.StorageProviderSyncRootManager on a dedicated
// MTA worker thread with StorageProviderSyncRootInfo.IconResource = "<OpenMeld.exe>,0".
// Skips re-registration (0 disk/registry writes) when the folder is already registered with matching metadata!
bool TryRegisterWinRtSyncRoot(
    const std::wstring& syncRootId,
    const std::wstring& deviceId,
    const std::wstring& displayName,
    const std::wstring& localRootPath,
    const std::wstring& iconResource)
{
    bool registeredOk = false;
    std::thread worker([&]() {
        HRESULT hrCo = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        try {
            using namespace winrt::Windows::Storage;
            using namespace winrt::Windows::Storage::Provider;
            using namespace winrt::Windows::Security::Cryptography;

            if (!StorageProviderSyncRootManager::IsSupported()) {
                if (SUCCEEDED(hrCo)) CoUninitialize();
                return;
            }

            StorageFolder folder = StorageFolder::GetFolderFromPathAsync(localRootPath).get();
            bool alreadyCurrent = false;
            try {
                auto existing = StorageProviderSyncRootManager::GetSyncRootInformationForFolder(folder);
                if (existing
                    && existing.Id() == syncRootId
                    && existing.DisplayNameResource() == displayName
                    && existing.IconResource() == iconResource) {
                    alreadyCurrent = true;
                }
            } catch (...) {
            }

            if (!alreadyCurrent) {
                auto buildInfo = [&]() {
                    StorageProviderSyncRootInfo info;
                    info.Id(syncRootId);
                    info.Path(folder);
                    info.DisplayNameResource(displayName);
                    info.IconResource(iconResource);
                    info.Version(L"0.7.2");
                    info.HydrationPolicy(StorageProviderHydrationPolicy::Full);
                    info.HydrationPolicyModifier(StorageProviderHydrationPolicyModifier::None);
                    info.PopulationPolicy(StorageProviderPopulationPolicy::Full);
                    info.InSyncPolicy(
                        StorageProviderInSyncPolicy::FileLastWriteTime
                        | StorageProviderInSyncPolicy::PreserveInsyncForSyncEngine);
                    info.HardlinkPolicy(StorageProviderHardlinkPolicy::None);
                    info.AllowPinning(true);
                    info.ShowSiblingsAsGroup(false);

                    const auto* idBytes = reinterpret_cast<const uint8_t*>(deviceId.c_str());
                    const uint32_t idByteLen = static_cast<uint32_t>((deviceId.size() + 1u) * sizeof(wchar_t));
                    info.Context(CryptographicBuffer::CreateFromByteArray(
                        winrt::array_view<const uint8_t>(idBytes, idBytes + idByteLen)));
                    return info;
                };

                try {
                    StorageProviderSyncRootManager::Register(buildInfo());
                } catch (...) {
                    // One-time self-healing upgrade if an older raw CfRegisterSyncRoot existed without SyncRootManager
                    CfUnregisterSyncRoot(localRootPath.c_str());
                    StorageProviderSyncRootManager::Register(buildInfo());
                }
            }
            registeredOk = true;
        } catch (...) {
            registeredOk = false;
        }
        if (SUCCEEDED(hrCo)) {
            CoUninitialize();
        }
    });
    worker.join();
    return registeredOk;
}

std::wstring EnsureExtendedLengthPath(const std::wstring& path) {
    if (path.rfind(L"\\\\?\\", 0) == 0) return path;
    return L"\\\\?\\" + path;
}

// Safely removes any stale/orphaned Cloud Files reparse placeholders from a previous crashed session
// using DELETE | SYNCHRONIZE + FILE_FLAG_OPEN_REPARSE_POINT (corrupt placeholder self-healing).
void DeleteRawReparseItem(const std::wstring& path) {
    std::wstring ext = EnsureExtendedLengthPath(path);
    SetFileAttributesW(ext.c_str(), FILE_ATTRIBUTE_NORMAL);
    HANDLE h = CreateFileW(
        ext.c_str(),
        DELETE | SYNCHRONIZE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_DELETE_ON_CLOSE,
        nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        CloseHandle(h);
    }
}

void WipeSyncRootTreeRaw(const std::wstring& dir) {
    WIN32_FIND_DATAW fd{};
    HANDLE hf = FindFirstFileW((dir + L"\\*").c_str(), &fd);
    if (hf != INVALID_HANDLE_VALUE) {
        do {
            if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;
            std::wstring full = dir + L"\\" + fd.cFileName;
            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
                DeleteRawReparseItem(full);
                if (GetFileAttributesW(full.c_str()) != INVALID_FILE_ATTRIBUTES) {
                    WipeSyncRootTreeRaw(full);
                    DeleteRawReparseItem(full);
                }
            } else {
                DeleteRawReparseItem(full);
            }
        } while (FindNextFileW(hf, &fd));
        FindClose(hf);
    }
    DeleteRawReparseItem(dir);
}

// Converts NormalizedPath (e.g. "\Device\HarddiskVolume3\Users\fanli\OpenMeld\R9TX405TZDP\DCIM\Camera")
// into a clean relative POSIX path ("DCIM/Camera") relative to ctx->rootPath (case-insensitive)!
std::wstring ExtractRelativePathFromCallback(const CloudMountContext* ctx, const CF_CALLBACK_INFO* info) {
    if (!ctx || !info) return L"";
    std::wstring norm = info->NormalizedPath ? info->NormalizedPath : L"";
    std::wstring rootNoDrive = ctx->rootPath;
    if (rootNoDrive.size() >= 2 && rootNoDrive[1] == L':') {
        rootNoDrive = rootNoDrive.substr(2);
    }
    std::wstring normLower = norm;
    std::wstring rootLower = rootNoDrive;
    if (!normLower.empty()) CharLowerBuffW(normLower.data(), static_cast<DWORD>(normLower.size()));
    if (!rootLower.empty()) CharLowerBuffW(rootLower.data(), static_cast<DWORD>(rootLower.size()));

    auto pos = (!rootLower.empty()) ? normLower.find(rootLower) : std::wstring::npos;
    std::wstring rel;
    if (pos != std::wstring::npos) {
        rel = norm.substr(pos + rootNoDrive.size());
    } else if (info->FileIdentity && info->FileIdentityLength >= sizeof(wchar_t)) {
        rel.assign(static_cast<const wchar_t*>(info->FileIdentity), info->FileIdentityLength / sizeof(wchar_t));
        while (!rel.empty() && rel.back() == L'\0') rel.pop_back();
    }
    while (!rel.empty() && (rel.front() == L'\\' || rel.front() == L'/')) rel.erase(rel.begin());
    std::replace(rel.begin(), rel.end(), L'\\', L'/');
    return rel;
}

bool IsValidWindowsEntryName(const std::wstring& name) {
    if (name.empty() || name == L"." || name == L"..") return false;
    if (name.back() == L'.' || name.back() == L' ') return false;
    for (wchar_t ch : name) {
        if (ch < 32 || ch == L'<' || ch == L'>' || ch == L':' || ch == L'"'
            || ch == L'/' || ch == L'\\' || ch == L'|' || ch == L'?' || ch == L'*') {
            return false;
        }
    }
    return true;
}

std::wstring TrimTrailingSlashes(const std::wstring& path) {
    std::wstring out = path;
    while (out.size() > 3u && (out.back() == L'\\' || out.back() == L'/')) {
        out.pop_back();
    }
    return out;
}

enum class ExistingPlaceholderDisposition {
    NeedCreate,
    UpToDateSkip,
    UpdatedInPlace,
};

// Checks GetFileAttributesExW (WIN32_FILE_ATTRIBUTE_DATA) before creating or updating any placeholder:
// - If the local placeholder already exists with FILE_ATTRIBUTE_REPARSE_POINT, matching file/dir type,
//   exact same FileSize, and LastWriteTime within 1s (10,000,000 FILETIME ticks; or is an existing
//   directory placeholder), skips rewriting on disk (0 NTFS disk writes!).
// - If an existing file placeholder's remote size or mtime genuinely changed (>1s), updates metadata
//   in-place via CfUpdatePlaceholder (only when InSync, never clobbering unsynced local edits).
ExistingPlaceholderDisposition InspectOrRefreshExistingPlaceholder(
    const std::wstring& fullLocalPath,
    const std::wstring& identityStr,
    bool wantDir,
    uint64_t wantFileSize,
    LONGLONG targetFtTicks)
{
    std::wstring extPath = EnsureExtendedLengthPath(fullLocalPath);
    WIN32_FILE_ATTRIBUTE_DATA attrData{};
    if (!GetFileAttributesExW(extPath.c_str(), GetFileExInfoStandard, &attrData)) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            DeleteRawReparseItem(fullLocalPath);
        }
        return ExistingPlaceholderDisposition::NeedCreate;
    }

    const bool existingIsDir = (attrData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    const bool isReparse = (attrData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0;

    if (existingIsDir != wantDir) {
        if (isReparse) {
            DeleteRawReparseItem(fullLocalPath);
            return ExistingPlaceholderDisposition::NeedCreate;
        }
        return ExistingPlaceholderDisposition::UpToDateSkip;
    }

    if (!isReparse) {
        // User's own non-placeholder local file/folder: never overwrite it on disk
        return ExistingPlaceholderDisposition::UpToDateSkip;
    }

    const uint64_t existingSize = existingIsDir
        ? 0ULL
        : ((static_cast<uint64_t>(attrData.nFileSizeHigh) << 32) | static_cast<uint64_t>(attrData.nFileSizeLow));
    const uint64_t expectedSize = wantDir ? 0ULL : wantFileSize;
    const LONGLONG existingFtTicks =
        (static_cast<LONGLONG>(attrData.ftLastWriteTime.dwHighDateTime) << 32)
        | static_cast<LONGLONG>(attrData.ftLastWriteTime.dwLowDateTime);
    const LONGLONG diffTicks = (existingFtTicks >= targetFtTicks)
        ? (existingFtTicks - targetFtTicks)
        : (targetFtTicks - existingFtTicks);

    // Exact FileSize + LastWriteTime within 1s (10,000,000 ticks), or existing directory placeholder -> ZERO disk writes!
    if (existingSize == expectedSize && (diffTicks <= kFileTimeOneSecondTicks || wantDir)) {
        return ExistingPlaceholderDisposition::UpToDateSkip;
    }

    // Remote file genuinely changed size or mtime (>1s) -> refresh in-place if InSync
    HANDLE hItem = CreateFileW(
        extPath.c_str(),
        FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (hItem == INVALID_HANDLE_VALUE) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            DeleteRawReparseItem(fullLocalPath);
            return ExistingPlaceholderDisposition::NeedCreate;
        }
        return ExistingPlaceholderDisposition::UpToDateSkip;
    }

    bool isPinned = ((attrData.dwFileAttributes & FILE_ATTRIBUTE_PINNED) != 0);
    uint8_t infoBuf[1024]{};
    DWORD retLen = 0;
    if (SUCCEEDED(CfGetPlaceholderInfo(
            hItem,
            CF_PLACEHOLDER_INFO_BASIC,
            infoBuf,
            static_cast<DWORD>(sizeof(infoBuf)),
            &retLen))) {
        const auto* basic = reinterpret_cast<const CF_PLACEHOLDER_BASIC_INFO*>(infoBuf);
        if (basic->InSyncState != CF_IN_SYNC_STATE_IN_SYNC) {
            CloseHandle(hItem);
            return ExistingPlaceholderDisposition::UpToDateSkip;
        }
        if (basic->PinState == CF_PIN_STATE_PINNED) {
            isPinned = true;
        }
    }

    LARGE_INTEGER ft{};
    ft.QuadPart = targetFtTicks;
    CF_FS_METADATA fsMeta{};
    fsMeta.BasicInfo.CreationTime = ft;
    fsMeta.BasicInfo.LastAccessTime = ft;
    fsMeta.BasicInfo.LastWriteTime = ft;
    fsMeta.BasicInfo.ChangeTime = ft;
    fsMeta.BasicInfo.FileAttributes = wantDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
    fsMeta.FileSize.QuadPart = wantDir ? 0 : static_cast<LONGLONG>(wantFileSize);

    CF_UPDATE_FLAGS updateFlags = CF_UPDATE_FLAG_MARK_IN_SYNC;
    if (!wantDir && !isPinned) {
        updateFlags = static_cast<CF_UPDATE_FLAGS>(updateFlags | CF_UPDATE_FLAG_DEHYDRATE);
    }

    HRESULT hrUpd = CfUpdatePlaceholder(
        hItem,
        &fsMeta,
        identityStr.empty() ? nullptr : identityStr.c_str(),
        static_cast<DWORD>(identityStr.size() * sizeof(wchar_t)),
        nullptr,
        0,
        updateFlags,
        nullptr,
        nullptr);
    CloseHandle(hItem);

    if (FAILED(hrUpd) && HRESULT_CODE(hrUpd) == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
        DeleteRawReparseItem(fullLocalPath);
        return ExistingPlaceholderDisposition::NeedCreate;
    }
    return ExistingPlaceholderDisposition::UpdatedInPlace;
}

void CompleteTransferPlaceholders(
    const CF_CALLBACK_INFO* callbackInfo,
    LONGLONG totalCount,
    NTSTATUS status,
    CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAGS flags)
{
    CF_OPERATION_INFO opInfo{};
    opInfo.StructSize = sizeof(opInfo);
    opInfo.Type = CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS;
    opInfo.ConnectionKey = callbackInfo->ConnectionKey;
    opInfo.TransferKey = callbackInfo->TransferKey;
    opInfo.RequestKey = callbackInfo->RequestKey;

    CF_OPERATION_PARAMETERS opParams{};
    opParams.ParamSize = static_cast<ULONG>(
        offsetof(CF_OPERATION_PARAMETERS, TransferPlaceholders) + sizeof(opParams.TransferPlaceholders));
    opParams.TransferPlaceholders.Flags = flags;
    opParams.TransferPlaceholders.CompletionStatus = status;
    opParams.TransferPlaceholders.PlaceholderTotalCount.QuadPart = totalCount;
    opParams.TransferPlaceholders.PlaceholderArray = nullptr;
    opParams.TransferPlaceholders.PlaceholderCount = 0;
    CfExecute(&opInfo, &opParams);
}

// Triggered automatically by Windows Explorer whenever the user opens ANY unpopulated directory (e.g. DCIM, Camera, Download)!
// 1:1 SyncRoot.TransferPlaceholders parity: transfers 1 placeholder per CfExecute call with RequestKey
// so NTFS inserts each entry natively via its own volume $UpCase B-tree without ever corrupting $I30 metadata!
void CALLBACK OnCfFetchPlaceholders(
    const CF_CALLBACK_INFO* callbackInfo,
    const CF_CALLBACK_PARAMETERS* /*callbackParameters*/)
{
    if (!callbackInfo) return;
    auto* ctx = reinterpret_cast<CloudMountContext*>(callbackInfo->CallbackContext);

    if (!ctx || !ctx->fetchDirCb || ctx->unmounting.load()) {
        CompleteTransferPlaceholders(
            callbackInfo, 0, STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE, CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE);
        return;
    }

    // If invoked by our own sync provider PID, complete immediately with 0 items (1:1 SyncRoot.FetchPlaceholdersAsync)
    if (callbackInfo->ProcessInfo && callbackInfo->ProcessInfo->ProcessId == GetCurrentProcessId()) {
        CompleteTransferPlaceholders(
            callbackInfo, 0, STATUS_SUCCESS, CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE);
        return;
    }

    std::wstring relDir = ExtractRelativePathFromCallback(ctx, callbackInfo);
    std::vector<wchar_t> tableBuf(256 * 1024, L'\0');
    int rc = ctx->fetchDirCb(relDir.c_str(), tableBuf.data(), static_cast<uint32_t>(tableBuf.size()));
    if (rc != 0) {
        CompleteTransferPlaceholders(
            callbackInfo, 0, STATUS_UNSUCCESSFUL, CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE);
        return;
    }

    struct ParsedEntry {
        std::wstring name;
        std::wstring identity;
        bool isDir;
        uint64_t size;
        int64_t modMs;
    };
    std::vector<ParsedEntry> parsed;
    std::wstringstream ss(tableBuf.data());
    std::wstring line;
    while (std::getline(ss, line, L'\n')) {
        if (!line.empty() && line.back() == L'\r') {
            line.pop_back();
        }
        if (line.empty()) continue;
        size_t t1 = line.find(L'\t');
        if (t1 == std::wstring::npos) continue;
        size_t t2 = line.find(L'\t', t1 + 1);
        if (t2 == std::wstring::npos) continue;
        size_t t3 = line.find(L'\t', t2 + 1);
        if (t3 == std::wstring::npos) continue;

        std::wstring name = line.substr(0, t1);
        if (!IsValidWindowsEntryName(name)) continue;

        bool dup = false;
        for (const auto& existing : parsed) {
            if (CompareStringOrdinal(existing.name.c_str(), -1, name.c_str(), -1, TRUE) == CSTR_EQUAL) {
                dup = true;
                break;
            }
        }
        if (dup) continue;

        ParsedEntry e{};
        e.name = std::move(name);
        e.isDir = (line.substr(t1 + 1, t2 - t1 - 1) == L"1");
        e.size = _wcstoui64(line.substr(t2 + 1, t3 - t2 - 1).c_str(), nullptr, 10);
        e.modMs = (std::max)(int64_t(0), _wcstoi64(line.substr(t3 + 1).c_str(), nullptr, 10));
        e.identity = relDir.empty() ? e.name : (relDir + L"/" + e.name);
        parsed.push_back(std::move(e));
    }

    std::wstring localTargetDir = TrimTrailingSlashes(ctx->rootPath);
    if (!relDir.empty()) {
        std::wstring winRel = relDir;
        std::replace(winRel.begin(), winRel.end(), L'/', L'\\');
        localTargetDir += L"\\" + winRel;
    }

    std::vector<ParsedEntry> toCreate;
    toCreate.reserve(parsed.size());
    for (auto& e : parsed) {
        LONGLONG ftTicks = (e.modMs * 10000LL) + kUnixEpochToFileTimeTicks;
        const std::wstring& idStr = (e.identity.size() * sizeof(wchar_t) <= 4000u) ? e.identity : e.name;
        std::wstring fullChildPath = localTargetDir + L"\\" + e.name;
        if (InspectOrRefreshExistingPlaceholder(fullChildPath, idStr, e.isDir, e.size, ftTicks)
            == ExistingPlaceholderDisposition::NeedCreate) {
            toCreate.push_back(std::move(e));
        }
    }

    if (toCreate.empty()) {
        CompleteTransferPlaceholders(
            callbackInfo,
            0,
            STATUS_SUCCESS,
            CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION);
        return;
    }

    const LONGLONG totalEntries = static_cast<LONGLONG>(toCreate.size());
    LONGLONG processedTotal = 0;

    for (size_t i = 0; i < toCreate.size(); ++i) {
        const auto& e = toCreate[i];
        LONGLONG ftTicks = (e.modMs * 10000LL) + kUnixEpochToFileTimeTicks;
        LARGE_INTEGER ft{};
        ft.QuadPart = ftTicks;

        const std::wstring& idStr = (e.identity.size() * sizeof(wchar_t) <= 4000u) ? e.identity : e.name;
        CF_PLACEHOLDER_CREATE_INFO ci{};
        ci.RelativeFileName = e.name.c_str();
        ci.FileIdentity = idStr.c_str();
        ci.FileIdentityLength = static_cast<DWORD>(idStr.size() * sizeof(wchar_t));
        ci.Flags = CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC;
        ci.FsMetadata.BasicInfo.CreationTime = ft;
        ci.FsMetadata.BasicInfo.LastAccessTime = ft;
        ci.FsMetadata.BasicInfo.LastWriteTime = ft;
        ci.FsMetadata.BasicInfo.ChangeTime = ft;
        ci.FsMetadata.BasicInfo.FileAttributes = e.isDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        ci.FsMetadata.FileSize.QuadPart = e.isDir ? 0 : static_cast<LONGLONG>(e.size);

        CF_OPERATION_INFO opInfo{};
        opInfo.StructSize = sizeof(opInfo);
        opInfo.Type = CF_OPERATION_TYPE_TRANSFER_PLACEHOLDERS;
        opInfo.ConnectionKey = callbackInfo->ConnectionKey;
        opInfo.TransferKey = callbackInfo->TransferKey;
        opInfo.RequestKey = callbackInfo->RequestKey;

        bool isFinalComplete = (i + 1 == toCreate.size()) && (processedTotal + 1 >= totalEntries);
        CF_OPERATION_PARAMETERS opParams{};
        opParams.ParamSize = static_cast<ULONG>(
            offsetof(CF_OPERATION_PARAMETERS, TransferPlaceholders) + sizeof(opParams.TransferPlaceholders));
        opParams.TransferPlaceholders.Flags = isFinalComplete
            ? CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION
            : CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_NONE;
        opParams.TransferPlaceholders.CompletionStatus = STATUS_SUCCESS;
        opParams.TransferPlaceholders.PlaceholderTotalCount.QuadPart = totalEntries;
        opParams.TransferPlaceholders.PlaceholderArray = &ci;
        opParams.TransferPlaceholders.PlaceholderCount = 1;

        CfExecute(&opInfo, &opParams);
        processedTotal += static_cast<LONGLONG>(opParams.TransferPlaceholders.EntriesProcessed);
    }

    if (processedTotal < totalEntries) {
        CompleteTransferPlaceholders(
            callbackInfo,
            processedTotal,
            STATUS_SUCCESS,
            CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION);
    }
}

void CompleteTransferDataFailure(
    const CF_CALLBACK_INFO* callbackInfo,
    LONGLONG offset,
    LONGLONG length,
    NTSTATUS status)
{
    CF_OPERATION_INFO opInfo{};
    opInfo.StructSize = sizeof(opInfo);
    opInfo.Type = CF_OPERATION_TYPE_TRANSFER_DATA;
    opInfo.ConnectionKey = callbackInfo->ConnectionKey;
    opInfo.TransferKey = callbackInfo->TransferKey;
    opInfo.RequestKey = callbackInfo->RequestKey;

    CF_OPERATION_PARAMETERS opParams{};
    opParams.ParamSize = static_cast<ULONG>(
        offsetof(CF_OPERATION_PARAMETERS, TransferData) + sizeof(opParams.TransferData));
    opParams.TransferData.CompletionStatus = status;
    opParams.TransferData.Buffer = nullptr;
    opParams.TransferData.Offset.QuadPart = offset;
    opParams.TransferData.Length.QuadPart = length;
    CfExecute(&opInfo, &opParams);
}

void CALLBACK OnCfFetchData(
    const CF_CALLBACK_INFO* callbackInfo,
    const CF_CALLBACK_PARAMETERS* callbackParameters)
{
    if (!callbackInfo || !callbackParameters) return;
    auto* ctx = reinterpret_cast<CloudMountContext*>(callbackInfo->CallbackContext);
    LONGLONG rawReqOffset = callbackParameters->FetchData.RequiredFileOffset.QuadPart;
    LONGLONG rawReqLen = callbackParameters->FetchData.RequiredLength.QuadPart;
    if (!ctx || !ctx->fetchDataCb || ctx->unmounting.load()) {
        CompleteTransferDataFailure(
            callbackInfo, rawReqOffset, rawReqLen, STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE);
        return;
    }

    // Complete 0-byte placeholder reads immediately so Explorer never stalls on empty files!
    if (rawReqLen <= 0) {
        uint8_t dummy = 0;
        CF_OPERATION_INFO opInfo{};
        opInfo.StructSize = sizeof(opInfo);
        opInfo.Type = CF_OPERATION_TYPE_TRANSFER_DATA;
        opInfo.ConnectionKey = callbackInfo->ConnectionKey;
        opInfo.TransferKey = callbackInfo->TransferKey;
        opInfo.RequestKey = callbackInfo->RequestKey;

        CF_OPERATION_PARAMETERS opParams{};
        opParams.ParamSize = static_cast<ULONG>(
            offsetof(CF_OPERATION_PARAMETERS, TransferData) + sizeof(opParams.TransferData));
        opParams.TransferData.CompletionStatus = STATUS_SUCCESS;
        opParams.TransferData.Buffer = &dummy;
        opParams.TransferData.Offset.QuadPart = rawReqOffset;
        opParams.TransferData.Length.QuadPart = 0;
        CfExecute(&opInfo, &opParams);
        return;
    }

    LONGLONG transferKeyId = callbackInfo->TransferKey.QuadPart;
    auto cancelToken = std::make_shared<ActiveFetchCancelToken>();
    {
        std::lock_guard<std::mutex> lk(ctx->fetchesMtx);
        ctx->activeFetches[transferKeyId].push_back(cancelToken);
    }

    struct FetchTokenScope {
        CloudMountContext* ctx;
        LONGLONG key;
        std::shared_ptr<ActiveFetchCancelToken> token;
        ~FetchTokenScope() {
            std::lock_guard<std::mutex> lk(ctx->fetchesMtx);
            auto it = ctx->activeFetches.find(key);
            if (it != ctx->activeFetches.end()) {
                auto& vec = it->second;
                vec.erase(std::remove(vec.begin(), vec.end(), token), vec.end());
                if (vec.empty()) {
                    ctx->activeFetches.erase(it);
                }
            }
        }
    } tokenGuard{ ctx, transferKeyId, cancelToken };

    std::wstring relPath = ExtractRelativePathFromCallback(ctx, callbackInfo);
    uint64_t reqOffset = static_cast<uint64_t>(callbackParameters->FetchData.RequiredFileOffset.QuadPart);
    uint64_t reqLen = static_cast<uint64_t>(callbackParameters->FetchData.RequiredLength.QuadPart);

    std::vector<uint8_t> chunk(kHydrationChunkBytes);
    uint64_t curOffset = reqOffset;
    uint64_t remaining = reqLen;

    while (remaining > 0) {
        if (cancelToken->cancelled.load() || ctx->unmounting.load()) {
            return;
        }

        uint32_t ask = static_cast<uint32_t>(remaining > kHydrationChunkBytes ? kHydrationChunkBytes : remaining);
        uint32_t actualRead = 0;
        int rc = ctx->fetchDataCb(relPath.c_str(), curOffset, ask, chunk.data(), &actualRead);

        if (cancelToken->cancelled.load() || ctx->unmounting.load()) {
            return;
        }

        CF_OPERATION_INFO opInfo{};
        opInfo.StructSize = sizeof(opInfo);
        opInfo.Type = CF_OPERATION_TYPE_TRANSFER_DATA;
        opInfo.ConnectionKey = callbackInfo->ConnectionKey;
        opInfo.TransferKey = callbackInfo->TransferKey;
        opInfo.RequestKey = callbackInfo->RequestKey;

        CF_OPERATION_PARAMETERS opParams{};
        opParams.ParamSize = static_cast<ULONG>(
            offsetof(CF_OPERATION_PARAMETERS, TransferData) + sizeof(opParams.TransferData));
        if (rc != 0 || (actualRead == 0 && ask > 0) || actualRead > remaining) {
            opParams.TransferData.CompletionStatus = STATUS_CLOUD_FILE_UNSUCCESSFUL;
            opParams.TransferData.Buffer = nullptr;
            opParams.TransferData.Offset.QuadPart = static_cast<LONGLONG>(curOffset);
            opParams.TransferData.Length.QuadPart = static_cast<LONGLONG>(remaining);
            CfExecute(&opInfo, &opParams);
            return;
        }
        opParams.TransferData.CompletionStatus = STATUS_SUCCESS;
        opParams.TransferData.Buffer = chunk.data();
        opParams.TransferData.Offset.QuadPart = static_cast<LONGLONG>(curOffset);
        opParams.TransferData.Length.QuadPart = static_cast<LONGLONG>(actualRead);
        HRESULT hrExec = CfExecute(&opInfo, &opParams);

        curOffset += actualRead;
        remaining -= actualRead;

        if (callbackInfo->FileSize.QuadPart > 0) {
            LARGE_INTEGER completed{};
            completed.QuadPart = (std::min)(
                callbackInfo->FileSize.QuadPart,
                static_cast<LONGLONG>(curOffset));
            CfReportProviderProgress(
                callbackInfo->ConnectionKey,
                callbackInfo->TransferKey,
                callbackInfo->FileSize,
                completed);
        }

        if (FAILED(hrExec)) {
            return;
        }
    }
}

void CALLBACK OnCfCancelFetchData(
    const CF_CALLBACK_INFO* callbackInfo,
    const CF_CALLBACK_PARAMETERS* /*callbackParameters*/)
{
    if (!callbackInfo) return;
    auto* ctx = reinterpret_cast<CloudMountContext*>(callbackInfo->CallbackContext);
    if (!ctx) return;

    LONGLONG transferKeyId = callbackInfo->TransferKey.QuadPart;
    std::lock_guard<std::mutex> lk(ctx->fetchesMtx);
    auto it = ctx->activeFetches.find(transferKeyId);
    if (it == ctx->activeFetches.end()) {
        return;
    }
    for (auto& tok : it->second) {
        if (tok) {
            tok->cancelled.store(true);
        }
    }
}

static CF_CALLBACK_REGISTRATION g_cfCallbacks[] = {
    { CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS, OnCfFetchPlaceholders },
    { CF_CALLBACK_TYPE_FETCH_DATA,         OnCfFetchData },
    { CF_CALLBACK_TYPE_CANCEL_FETCH_DATA,  OnCfCancelFetchData },
    CF_CALLBACK_REGISTRATION_END
};

int DehydratePlaceholderFileOrTree(const std::wstring& rawPath) {
    if (rawPath.empty()) return -1;
    std::wstring cleanPath = rawPath;
    while (cleanPath.size() > 3 && (cleanPath.back() == L'\\' || cleanPath.back() == L'/')) {
        cleanPath.pop_back();
    }
    std::wstring ext = EnsureExtendedLengthPath(cleanPath);
    DWORD attrs = GetFileAttributesW(ext.c_str());
    if (attrs == INVALID_FILE_ATTRIBUTES) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            DeleteRawReparseItem(cleanPath);
        }
        return -1;
    }

    // Never dehydrate files or trees pinned by the user ("Always keep on this device")
    if ((attrs & FILE_ATTRIBUTE_PINNED) != 0) {
        return 0;
    }

    if ((attrs & FILE_ATTRIBUTE_DIRECTORY) != 0) {
        WIN32_FIND_DATAW fd{};
        // Non-hydrating on-disk enumeration (1:1 Placeholders.OnDisk) so unpopulated folders are NEVER hydrated!
        HANDLE hf = FindFirstFileExW(
            (ext + L"\\*").c_str(),
            FindExInfoBasic,
            &fd,
            FindExSearchNameMatch,
            nullptr,
            FIND_FIRST_EX_ON_DISK_ENTRIES_ONLY);
        if (hf == INVALID_HANDLE_VALUE) {
            return 0;
        }
        do {
            if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;
            std::wstring childPath = cleanPath + L"\\" + fd.cFileName;
            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_PINNED) != 0) {
                continue;
            }
            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0) {
                DehydratePlaceholderFileOrTree(childPath);
            } else if ((fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) != 0
                       && (fd.dwFileAttributes & FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) == 0) {
                DehydratePlaceholderFileOrTree(childPath);
            }
        } while (FindNextFileW(hf, &fd));
        FindClose(hf);
        return 0;
    }

    // Already dehydrated -> nothing to free
    if ((attrs & FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS) != 0) {
        return 0;
    }
    if ((attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0) {
        return -1;
    }

    HANDLE hFile = CreateFileW(
        ext.c_str(),
        FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (hFile == INVALID_HANDLE_VALUE) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            DeleteRawReparseItem(cleanPath);
        }
        return -1;
    }

    uint8_t infoBuf[1024]{};
    DWORD retLen = 0;
    HRESULT hrInfo = CfGetPlaceholderInfo(
        hFile,
        CF_PLACEHOLDER_INFO_BASIC,
        infoBuf,
        static_cast<DWORD>(sizeof(infoBuf)),
        &retLen);
    if (SUCCEEDED(hrInfo)) {
        const auto* basic = reinterpret_cast<const CF_PLACEHOLDER_BASIC_INFO*>(infoBuf);
        if (basic->PinState == CF_PIN_STATE_PINNED) {
            CloseHandle(hFile);
            return 0;
        }
        if (basic->InSyncState != CF_IN_SYNC_STATE_IN_SYNC) {
            // Preserve unsynced local edits (1:1 LocalCopies.ReleaseAsync)
            CloseHandle(hFile);
            return -1;
        }
    }

    LARGE_INTEGER startOffset{};
    startOffset.QuadPart = 0;
    LARGE_INTEGER length{};
    length.QuadPart = -1; // CF_EOF
    HRESULT hr = CfDehydratePlaceholder(hFile, startOffset, length, CF_DEHYDRATE_FLAG_NONE, nullptr);
    CloseHandle(hFile);
    return SUCCEEDED(hr) ? 0 : -1;
}

} // namespace

OM_API void* om_cf_mount_device_v2(
    const wchar_t* device_id,
    const wchar_t* display_name,
    const wchar_t* local_root_path,
    OmFetchRangeCallback fetch_data_cb,
    OmFetchDirEntriesCallback fetch_dir_cb)
{
    if (!device_id || !display_name || !local_root_path) return nullptr;

    // Preserve healthy existing SyncRoot directory & placeholders on disk (0 redundant NTFS writes on reconnect!).
    // Only self-heal if the root folder itself has corrupt cloud metadata or is missing.
    std::wstring cleanRoot = TrimTrailingSlashes(local_root_path);
    std::wstring extRoot = EnsureExtendedLengthPath(cleanRoot);
    WIN32_FILE_ATTRIBUTE_DATA rootAttr{};
    if (!GetFileAttributesExW(extRoot.c_str(), GetFileExInfoStandard, &rootAttr)) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            CfUnregisterSyncRoot(cleanRoot.c_str());
            WipeSyncRootTreeRaw(cleanRoot);
        }
        SHCreateDirectoryExW(nullptr, cleanRoot.c_str(), nullptr);
    } else if ((rootAttr.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) {
        DeleteRawReparseItem(cleanRoot);
        SHCreateDirectoryExW(nullptr, cleanRoot.c_str(), nullptr);
    }

    auto* ctx = new CloudMountContext();
    ctx->deviceId = device_id;
    ctx->displayName = display_name;
    ctx->rootPath = cleanRoot;
    ctx->clsidStr = BuildExplorerNamespaceClsid(ctx->deviceId);
    ctx->syncRootId = L"OpenMeld!" + GetCurrentUserSidString() + L"!" + ctx->deviceId;
    ctx->fetchDataCb = fetch_data_cb;
    ctx->fetchDirCb = fetch_dir_cb;

    const std::wstring iconResource = GetCurrentExecutableIconResource();
    bool registeredSyncRoot = TryRegisterWinRtSyncRoot(
        ctx->syncRootId,
        ctx->deviceId,
        ctx->displayName,
        ctx->rootPath,
        iconResource);

    if (registeredSyncRoot) {
        // Remove any legacy v0.5.0 manual CLSID pin so Explorer displays only the official Cloud Provider node with OpenMeld.exe,0 icon
        UnregisterExplorerSidebarPinIfPresent(ctx->clsidStr);
    } else {
        // Fallback for minimal Windows SKUs without WinRT StorageProviderSyncRootManager
        RegisterExplorerSidebarPin(ctx->clsidStr, ctx->displayName, ctx->rootPath, iconResource);
        ctx->usedFallbackSidebarPin = true;

        uint8_t existingRootInfo[512]{};
        DWORD returnedLen = 0;
        HRESULT hrCheck = CfGetSyncRootInfoByPath(
            ctx->rootPath.c_str(),
            CF_SYNC_ROOT_INFO_BASIC,
            existingRootInfo,
            static_cast<DWORD>(sizeof(existingRootInfo)),
            &returnedLen);

        if (FAILED(hrCheck)) {
            static const GUID kOpenMeldProviderId = {
                0x4f4d454c, 0x4400, 0x4a2b, { 0x9c, 0x11, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 }
            };
            CF_SYNC_REGISTRATION reg{};
            reg.StructSize = sizeof(reg);
            reg.ProviderName = L"OpenMeld";
            reg.ProviderVersion = L"0.7.2";
            reg.SyncRootIdentity = device_id;
            reg.SyncRootIdentityLength = static_cast<DWORD>((wcslen(device_id) + 1) * sizeof(wchar_t));
            reg.ProviderId = kOpenMeldProviderId;

            CF_SYNC_POLICIES policies{};
            policies.StructSize = sizeof(policies);
            policies.Hydration.Primary = CF_HYDRATION_POLICY_FULL;
            policies.Population.Primary = CF_POPULATION_POLICY_FULL;
            policies.InSync = static_cast<CF_INSYNC_POLICY>(
                CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME | CF_INSYNC_POLICY_PRESERVE_INSYNC_FOR_SYNC_ENGINE);
            policies.HardLink = CF_HARDLINK_POLICY_NONE;

            HRESULT hrReg = CfRegisterSyncRoot(ctx->rootPath.c_str(), &reg, &policies, CF_REGISTER_FLAG_NONE);
            if (FAILED(hrReg)) {
                hrReg = CfRegisterSyncRoot(ctx->rootPath.c_str(), &reg, &policies, CF_REGISTER_FLAG_UPDATE);
            }
            registeredSyncRoot = SUCCEEDED(hrReg);
        } else {
            registeredSyncRoot = true;
        }
    }

    if (registeredSyncRoot) {
        HRESULT hrConn = CfConnectSyncRoot(
            ctx->rootPath.c_str(),
            g_cfCallbacks,
            ctx,
            CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO
                | CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH
                | CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION,
            &ctx->connectionKey);
        ctx->cfConnected = SUCCEEDED(hrConn);
    }

    std::lock_guard<std::mutex> lk(g_mountsMtx);
    g_activeMounts.push_back(ctx);
    return ctx;
}

OM_API int om_cf_create_placeholder(
    const wchar_t* local_dir_path,
    const wchar_t* relative_name,
    int is_directory,
    uint64_t file_size,
    int64_t modified_unix_ms)
{
    if (!local_dir_path || !relative_name || relative_name[0] == L'\0') return -1;

    const bool wantDir = (is_directory != 0);
    const int64_t safeModMs = (std::max)(int64_t(0), modified_unix_ms);
    const LONGLONG ftTicks = (safeModMs * 10000LL) + kUnixEpochToFileTimeTicks;

    std::wstring cleanDir = TrimTrailingSlashes(local_dir_path);
    std::wstring fullChildPath = cleanDir + L"\\" + relative_name;
    std::wstring idStr(relative_name);

    // Zero redundant NTFS disk writes: skip rewriting if placeholder already matches FileSize + LastWriteTime (<= 1s)!
    ExistingPlaceholderDisposition disp = InspectOrRefreshExistingPlaceholder(
        fullChildPath,
        idStr,
        wantDir,
        file_size,
        ftTicks);
    if (disp != ExistingPlaceholderDisposition::NeedCreate) {
        return 0;
    }

    LARGE_INTEGER ft{};
    ft.QuadPart = ftTicks;

    CF_PLACEHOLDER_CREATE_INFO info{};
    info.RelativeFileName = relative_name;
    info.FileIdentity = relative_name;
    info.FileIdentityLength = static_cast<DWORD>(idStr.size() * sizeof(wchar_t));
    info.Flags = CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC;
    info.FsMetadata.BasicInfo.CreationTime = ft;
    info.FsMetadata.BasicInfo.LastAccessTime = ft;
    info.FsMetadata.BasicInfo.LastWriteTime = ft;
    info.FsMetadata.BasicInfo.ChangeTime = ft;
    info.FsMetadata.BasicInfo.FileAttributes = wantDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
    info.FsMetadata.FileSize.QuadPart = wantDir ? 0 : static_cast<LONGLONG>(file_size);

    DWORD processed = 0;
    HRESULT hr = CfCreatePlaceholders(cleanDir.c_str(), &info, 1, CF_CREATE_FLAG_NONE, &processed);
    if (hr == HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS) || hr == HRESULT_FROM_WIN32(ERROR_FILE_EXISTS)) {
        return 0;
    }
    return SUCCEEDED(hr) ? 0 : -1;
}

OM_API int om_cf_enable_dir_population(const wchar_t* local_dir_path) {
    if (!local_dir_path || local_dir_path[0] == L'\0') return -1;

    std::wstring cleanDir = TrimTrailingSlashes(local_dir_path);
    std::wstring ext = EnsureExtendedLengthPath(cleanDir);
    WIN32_FILE_ATTRIBUTE_DATA attrData{};
    if (!GetFileAttributesExW(ext.c_str(), GetFileExInfoStandard, &attrData)) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            DeleteRawReparseItem(cleanDir);
        }
        return -1;
    }
    if ((attrData.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0
        || (attrData.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) == 0) {
        return -1;
    }

    // Non-hydrating metadata handle: FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE (262272u)
    HANDLE hDir = CreateFileW(
        ext.c_str(),
        FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES | SYNCHRONIZE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS,
        nullptr);
    if (hDir == INVALID_HANDLE_VALUE) {
        if (GetLastError() == ERROR_CLOUD_FILE_METADATA_CORRUPT) {
            DeleteRawReparseItem(cleanDir);
        }
        return -1;
    }

    FILE_ATTRIBUTE_TAG_INFO tagInfo{};
    if (GetFileInformationByHandleEx(hDir, FileAttributeTagInfo, &tagInfo, sizeof(tagInfo))) {
        CF_PLACEHOLDER_STATE state = CfGetPlaceholderStateFromAttributeTag(tagInfo.FileAttributes, tagInfo.ReparseTag);
        if ((state & CF_PLACEHOLDER_STATE_PLACEHOLDER) != 0
            && (state & CF_PLACEHOLDER_STATE_PARTIAL) != 0) {
            // On-demand population is already enabled -> skip CfUpdatePlaceholder disk write!
            CloseHandle(hDir);
            return 0;
        }
    }

    HRESULT hr = CfUpdatePlaceholder(
        hDir,
        nullptr,
        nullptr,
        0,
        nullptr,
        0,
        CF_UPDATE_FLAG_ENABLE_ON_DEMAND_POPULATION,
        nullptr,
        nullptr);
    CloseHandle(hDir);
    return SUCCEEDED(hr) ? 0 : -1;
}

OM_API int om_cf_dehydrate_placeholder(const wchar_t* local_file_path) {
    if (!local_file_path || local_file_path[0] == L'\0') return -1;
    return DehydratePlaceholderFileOrTree(local_file_path);
}

OM_API void om_cf_unmount_device(void* mount_handle) {
    if (!mount_handle) return;
    auto* ctx = static_cast<CloudMountContext*>(mount_handle);
    ctx->unmounting.store(true);
    ctx->CancelAllFetches();
    if (ctx->cfConnected) {
        CfDisconnectSyncRoot(ctx->connectionKey);
    }
    if (ctx->usedFallbackSidebarPin) {
        UnregisterExplorerSidebarPinIfPresent(ctx->clsidStr);
    }
    {
        std::lock_guard<std::mutex> lk(g_mountsMtx);
        g_activeMounts.erase(
            std::remove(g_activeMounts.begin(), g_activeMounts.end(), ctx),
            g_activeMounts.end());
    }
    delete ctx;
}
