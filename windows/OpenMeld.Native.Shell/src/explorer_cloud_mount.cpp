#include "openmeld_shell.h"
typedef LONG NTSTATUS;
#include <cfapi.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <atomic>
#include <cstddef>
#include <memory>
#include <string>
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

static constexpr uint32_t kHydrationChunkBytes = 1048576u; // 1 MiB (1:1 HydrationStream.ChunkSize)

struct ActiveFetchCancelToken {
    std::atomic<bool> cancelled{ false };
};

struct CloudMountContext {
    std::wstring deviceId;
    std::wstring displayName;
    std::wstring rootPath;
    std::wstring clsidStr;
    CF_CONNECTION_KEY connectionKey{};
    bool cfConnected = false;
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
        std::wstring iconVal = L"%SystemRoot%\\System32\\imageres.dll,-196";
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

    if (parsed.empty()) {
        CompleteTransferPlaceholders(
            callbackInfo,
            0,
            STATUS_SUCCESS,
            CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION);
        return;
    }

    const LONGLONG totalEntries = static_cast<LONGLONG>(parsed.size());
    LONGLONG processedTotal = 0;

    for (size_t i = 0; i < parsed.size(); ++i) {
        const auto& e = parsed[i];
        LONGLONG ftTicks = (e.modMs * 10000LL) + 116444736000000000LL;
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

        bool isFinalComplete = (i + 1 == parsed.size()) && (processedTotal + 1 >= totalEntries);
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
    // Self-heal any orphaned reparse placeholders left behind if a prior session crashed or was force-killed
    CfUnregisterSyncRoot(local_root_path);
    WipeSyncRootTreeRaw(local_root_path);
    SHCreateDirectoryExW(nullptr, local_root_path, nullptr);

    auto* ctx = new CloudMountContext();
    ctx->deviceId = device_id;
    ctx->displayName = display_name;
    ctx->rootPath = local_root_path;
    ctx->clsidStr = BuildExplorerNamespaceClsid(ctx->deviceId);
    ctx->fetchDataCb = fetch_data_cb;
    ctx->fetchDirCb = fetch_dir_cb;

    RegisterExplorerSidebarPin(ctx->clsidStr, ctx->displayName, ctx->rootPath);

    static const GUID kOpenMeldProviderId = {
        0x4f4d454c, 0x4400, 0x4a2b, { 0x9c, 0x11, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 }
    };
    CF_SYNC_REGISTRATION reg{};
    reg.StructSize = sizeof(reg);
    reg.ProviderName = L"OpenMeld";
    reg.ProviderVersion = L"0.5.0";
    reg.SyncRootIdentity = device_id;
    reg.SyncRootIdentityLength = static_cast<DWORD>((wcslen(device_id) + 1) * sizeof(wchar_t));
    reg.ProviderId = kOpenMeldProviderId;

    CF_SYNC_POLICIES policies{};
    policies.StructSize = sizeof(policies);
    policies.Hydration.Primary = CF_HYDRATION_POLICY_FULL;
    // CF_POPULATION_POLICY_FULL (2) invokes OnCfFetchPlaceholders recursively on every unpopulated directory placeholder!
    policies.Population.Primary = CF_POPULATION_POLICY_FULL;
    policies.InSync = static_cast<CF_INSYNC_POLICY>(
        CF_INSYNC_POLICY_TRACK_FILE_LAST_WRITE_TIME | CF_INSYNC_POLICY_PRESERVE_INSYNC_FOR_SYNC_ENGINE);
    policies.HardLink = CF_HARDLINK_POLICY_NONE;

    HRESULT hr = CfRegisterSyncRoot(local_root_path, &reg, &policies, CF_REGISTER_FLAG_NONE);
    if (FAILED(hr)) {
        hr = CfRegisterSyncRoot(local_root_path, &reg, &policies, CF_REGISTER_FLAG_UPDATE);
    }
    if (SUCCEEDED(hr)) {
        hr = CfConnectSyncRoot(
            local_root_path,
            g_cfCallbacks,
            ctx,
            CF_CONNECT_FLAG_REQUIRE_PROCESS_INFO
                | CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH
                | CF_CONNECT_FLAG_BLOCK_SELF_IMPLICIT_HYDRATION,
            &ctx->connectionKey);
        ctx->cfConnected = SUCCEEDED(hr);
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
    if (!local_dir_path || !relative_name) return -1;

    int64_t safeModMs = (std::max)(int64_t(0), modified_unix_ms);
    LONGLONG ftTicks = (safeModMs * 10000LL) + 116444736000000000LL;
    LARGE_INTEGER ft{};
    ft.QuadPart = ftTicks;

    CF_PLACEHOLDER_CREATE_INFO info{};
    info.RelativeFileName = relative_name;
    info.FileIdentity = relative_name;
    info.FileIdentityLength = static_cast<DWORD>(wcslen(relative_name) * sizeof(wchar_t));
    info.Flags = CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC;
    info.FsMetadata.BasicInfo.CreationTime = ft;
    info.FsMetadata.BasicInfo.LastAccessTime = ft;
    info.FsMetadata.BasicInfo.LastWriteTime = ft;
    info.FsMetadata.BasicInfo.ChangeTime = ft;
    info.FsMetadata.BasicInfo.FileAttributes = is_directory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
    info.FsMetadata.FileSize.QuadPart = is_directory ? 0 : static_cast<LONGLONG>(file_size);

    DWORD processed = 0;
    HRESULT hr = CfCreatePlaceholders(local_dir_path, &info, 1, CF_CREATE_FLAG_NONE, &processed);
    return SUCCEEDED(hr) ? 0 : -1;
}

OM_API int om_cf_enable_dir_population(const wchar_t* local_dir_path) {
    if (!local_dir_path || local_dir_path[0] == L'\0') return -1;

    std::wstring ext = EnsureExtendedLengthPath(local_dir_path);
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
            DeleteRawReparseItem(local_dir_path);
        }
        return -1;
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
        CfUnregisterSyncRoot(ctx->rootPath.c_str());
    }
    WipeSyncRootTreeRaw(ctx->rootPath);
    UnregisterExplorerSidebarPin(ctx->clsidStr);
    {
        std::lock_guard<std::mutex> lk(g_mountsMtx);
        g_activeMounts.erase(
            std::remove(g_activeMounts.begin(), g_activeMounts.end(), ctx),
            g_activeMounts.end());
    }
    delete ctx;
}
