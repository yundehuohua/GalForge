#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <psapi.h>
#include <stdint.h>

#define GF_PATH_CAPACITY 32768
#define GF_MAX_EXTENSIONS 24
#define GF_MAX_EXTENSION_CHARS 64
#define GF_MAX_PATCHES 4096
#define GF_MAX_HANDLES 96
#define GF_MAX_HANDLE_PATH 1024
#define GF_MAX_STACK 8192

#ifdef _WIN64
#define GF_IMAGE_NT_MAGIC IMAGE_NT_OPTIONAL_HDR64_MAGIC
#else
#define GF_IMAGE_NT_MAGIC IMAGE_NT_OPTIONAL_HDR32_MAGIC
#endif

typedef BOOL (WINAPI *ReadFileFunction)(HANDLE, LPVOID, DWORD, LPDWORD, LPOVERLAPPED);
typedef HANDLE (WINAPI *CreateFileWFunction)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
typedef HANDLE (WINAPI *CreateFileAFunction)(LPCSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
typedef BOOL (WINAPI *CloseHandleFunction)(HANDLE);

typedef struct __attribute__((packed)) GfEventHeader {
    uint32_t magic;
    uint32_t version;
    uint32_t type;
    uint32_t processId;
    uint32_t threadId;
    uint32_t requested;
    uint32_t actual;
    uint64_t timestamp;
    uint64_t caller;
    uint64_t handleValue;
    uint64_t bufferAddress;
    uint64_t stackAddress;
    uint32_t previewLength;
    uint32_t pathCharCount;
    uint32_t stackLength;
    uint32_t reserved;
} GfEventHeader;

typedef struct GfPatchEntry {
    ULONG_PTR* slot;
    ULONG_PTR original;
} GfPatchEntry;

typedef struct GfHandleEntry {
    HANDLE handle;
    WCHAR path[GF_MAX_HANDLE_PATH];
    uint32_t pathLength;
} GfHandleEntry;

static HMODULE g_module;
static WCHAR g_eventPath[GF_PATH_CAPACITY];
static WCHAR g_extensions[GF_MAX_EXTENSIONS][GF_MAX_EXTENSION_CHARS];
static uint32_t g_extensionCount;
static uint32_t g_maxEvents = 96;
static uint32_t g_stackBytes = GF_MAX_STACK;
static uint32_t g_lifetimeSeconds = 45;
static volatile LONG g_eventCount;

static HANDLE g_log = INVALID_HANDLE_VALUE;
static SRWLOCK g_logLock = SRWLOCK_INIT;
static SRWLOCK g_handleLock = SRWLOCK_INIT;
static SRWLOCK g_patchLock = SRWLOCK_INIT;
static GfHandleEntry g_handles[GF_MAX_HANDLES];
static GfPatchEntry g_patches[GF_MAX_PATCHES];
static uint32_t g_patchCount;

static ReadFileFunction g_realReadFile;
static ReadFileFunction g_altReadFile;
static CreateFileWFunction g_realCreateFileW;
static CreateFileWFunction g_altCreateFileW;
static CreateFileAFunction g_realCreateFileA;
static CreateFileAFunction g_altCreateFileA;
static CloseHandleFunction g_realCloseHandle;
static CloseHandleFunction g_altCloseHandle;

static uint32_t gf_wcslen(const WCHAR* text)
{
    uint32_t length = 0;
    if (!text) return 0;
    while (length + 1 < GF_PATH_CAPACITY && text[length]) length++;
    return length;
}

static void gf_copy_wide(WCHAR* destination, uint32_t capacity, const WCHAR* source, uint32_t length)
{
    uint32_t count = length;
    if (count >= capacity) count = capacity - 1;
    for (uint32_t i = 0; i < count; i++) destination[i] = source[i];
    destination[count] = 0;
}

static int gf_starts_with(const WCHAR* text, const WCHAR* prefix)
{
    uint32_t index = 0;
    while (prefix[index])
    {
        if (text[index] != prefix[index]) return 0;
        index++;
    }
    return 1;
}

static int gf_ends_with_ci(const WCHAR* text, uint32_t length, const WCHAR* suffix, uint32_t suffixLength)
{
    if (suffixLength > length) return 0;
    uint32_t start = length - suffixLength;
    for (uint32_t i = 0; i < suffixLength; i++)
    {
        WCHAR left = text[start + i];
        WCHAR right = suffix[i];
        if (left >= 'A' && left <= 'Z') left = (WCHAR)(left + 32);
        if (right >= 'A' && right <= 'Z') right = (WCHAR)(right + 32);
        if (left != right) return 0;
    }
    return 1;
}

static uint32_t gf_parse_u32(const WCHAR* text, uint32_t length)
{
    uint32_t value = 0;
    for (uint32_t i = 0; i < length; i++)
    {
        if (text[i] < '0' || text[i] > '9') break;
        value = value * 10 + (uint32_t)(text[i] - '0');
    }
    return value;
}

static void gf_parse_extensions(const WCHAR* value, uint32_t length)
{
    uint32_t start = 0;
    g_extensionCount = 0;
    for (uint32_t i = 0; i <= length; i++)
    {
        if (i != length && value[i] != ';') continue;
        uint32_t partLength = i - start;
        if (partLength > 0 && g_extensionCount < GF_MAX_EXTENSIONS)
        {
            uint32_t capacity = GF_MAX_EXTENSION_CHARS;
            if (partLength >= capacity) partLength = capacity - 1;
            gf_copy_wide(g_extensions[g_extensionCount], capacity, value + start, partLength);
            g_extensionCount++;
        }
        start = i + 1;
    }
}

static void gf_parse_config(WCHAR* data, uint32_t length)
{
    uint32_t start = 0;
    for (uint32_t i = 0; i <= length; i++)
    {
        if (i != length && data[i] != '\r' && data[i] != '\n') continue;
        if (i > start)
        {
            uint32_t lineLength = i - start;
            if (lineLength > 6 && gf_starts_with(data + start, L"EVENT="))
            {
                gf_copy_wide(g_eventPath, GF_PATH_CAPACITY, data + start + 6, lineLength - 6);
            }
            else if (lineLength > 4 && gf_starts_with(data + start, L"EXT="))
            {
                gf_parse_extensions(data + start + 4, lineLength - 4);
            }
            else if (lineLength > 7 && gf_starts_with(data + start, L"EVENTS="))
            {
                uint32_t value = gf_parse_u32(data + start + 7, lineLength - 7);
                if (value > 0) g_maxEvents = value;
            }
            else if (lineLength > 9 && gf_starts_with(data + start, L"LIFETIME="))
            {
                uint32_t value = gf_parse_u32(data + start + 9, lineLength - 9);
                if (value > 0) g_lifetimeSeconds = value;
            }
            else if (lineLength > 6 && gf_starts_with(data + start, L"STACK="))
            {
                uint32_t value = gf_parse_u32(data + start + 6, lineLength - 6);
                if (value > 0)
                {
                    if (value > GF_MAX_STACK) value = GF_MAX_STACK;
                    g_stackBytes = (value + 15u) & ~15u;
                }
            }
        }
        while (i < length && (data[i] == '\r' || data[i] == '\n')) i++;
        start = i;
    }
}

static int gf_is_target_path(const WCHAR* path)
{
    uint32_t length = gf_wcslen(path);
    for (uint32_t i = 0; i < g_extensionCount; i++)
    {
        uint32_t extensionLength = gf_wcslen(g_extensions[i]);
        if (gf_ends_with_ci(path, length, g_extensions[i], extensionLength)) return 1;
    }
    return 0;
}

static void gf_track_handle(HANDLE handle, const WCHAR* path)
{
    uint32_t length = gf_wcslen(path);
    AcquireSRWLockExclusive(&g_handleLock);
    int empty = -1;
    for (uint32_t i = 0; i < GF_MAX_HANDLES; i++)
    {
        if (g_handles[i].handle == handle)
        {
            gf_copy_wide(g_handles[i].path, GF_MAX_HANDLE_PATH, path, length);
            g_handles[i].pathLength = gf_wcslen(g_handles[i].path);
            ReleaseSRWLockExclusive(&g_handleLock);
            return;
        }
        if (empty < 0 && !g_handles[i].handle) empty = (int)i;
    }
    if (empty >= 0 && length > 0)
    {
        g_handles[empty].handle = handle;
        gf_copy_wide(g_handles[empty].path, GF_MAX_HANDLE_PATH, path, length);
        g_handles[empty].pathLength = gf_wcslen(g_handles[empty].path);
    }
    ReleaseSRWLockExclusive(&g_handleLock);
}

static void gf_untrack_handle(HANDLE handle)
{
    AcquireSRWLockExclusive(&g_handleLock);
    for (uint32_t i = 0; i < GF_MAX_HANDLES; i++)
    {
        if (g_handles[i].handle == handle)
        {
            g_handles[i].handle = 0;
            g_handles[i].pathLength = 0;
            break;
        }
    }
    ReleaseSRWLockExclusive(&g_handleLock);
}

static uint32_t gf_find_handle_path(HANDLE handle, WCHAR* destination, uint32_t capacity)
{
    uint32_t result = 0;
    AcquireSRWLockShared(&g_handleLock);
    for (uint32_t i = 0; i < GF_MAX_HANDLES; i++)
    {
        if (g_handles[i].handle == handle)
        {
            gf_copy_wide(destination, capacity, g_handles[i].path, g_handles[i].pathLength);
            result = gf_wcslen(destination);
            break;
        }
    }
    ReleaseSRWLockShared(&g_handleLock);
    return result;
}

static void gf_write_event(
    uint32_t type,
    DWORD requested,
    DWORD actual,
    uintptr_t caller,
    HANDLE handle,
    const void* buffer,
    const WCHAR* path,
    uint32_t pathLength,
    uintptr_t stackAddress,
    uint32_t stackLength)
{
    if (g_log == INVALID_HANDLE_VALUE || g_eventCount >= (LONG)g_maxEvents) return;
    GfEventHeader header;
    LARGE_INTEGER counter;
    DWORD written;
    QueryPerformanceCounter(&counter);
    header.magic = 0x45504647u;
    header.version = 1;
    header.type = type;
    header.processId = GetCurrentProcessId();
    header.threadId = GetCurrentThreadId();
    header.requested = requested;
    header.actual = actual;
    header.timestamp = (uint64_t)counter.QuadPart;
    header.caller = (uint64_t)(uintptr_t)caller;
    header.handleValue = (uint64_t)(uintptr_t)handle;
    header.bufferAddress = (uint64_t)(uintptr_t)buffer;
    header.stackAddress = (uint64_t)stackAddress;
    header.previewLength = actual > 64 ? 64 : actual;
    header.pathCharCount = pathLength;
    header.stackLength = stackLength;
    header.reserved = 0;

    AcquireSRWLockExclusive(&g_logLock);
    if (g_eventCount < (LONG)g_maxEvents && g_log != INVALID_HANDLE_VALUE)
    {
        BYTE record[sizeof(GfEventHeader) + GF_MAX_HANDLE_PATH * sizeof(WCHAR) + 64 + GF_MAX_STACK];
        uint32_t position = 0;
        const BYTE* bytes = (const BYTE*)&header;
        for (uint32_t i = 0; i < sizeof(header); i++) record[position++] = bytes[i];
        const BYTE* pathBytes = (const BYTE*)path;
        for (uint32_t i = 0; i < pathLength * sizeof(WCHAR); i++) record[position++] = pathBytes[i];
        const BYTE* preview = (const BYTE*)buffer;
        for (uint32_t i = 0; i < header.previewLength; i++) record[position++] = preview[i];
        const BYTE* stackBytes = (const BYTE*)stackAddress;
        for (uint32_t i = 0; i < stackLength; i++) record[position++] = stackBytes[i];
        if (WriteFile(g_log, record, position, &written, 0) && written == position)
            InterlockedIncrement(&g_eventCount);
    }
    ReleaseSRWLockExclusive(&g_logLock);
}

static HANDLE WINAPI gf_create_file_w(
    LPCWSTR fileName,
    DWORD desiredAccess,
    DWORD shareMode,
    LPSECURITY_ATTRIBUTES securityAttributes,
    DWORD creationDisposition,
    DWORD flagsAndAttributes,
    HANDLE templateFile)
{
    HANDLE result = g_realCreateFileW(
        fileName,
        desiredAccess,
        shareMode,
        securityAttributes,
        creationDisposition,
        flagsAndAttributes,
        templateFile);
    if (result != INVALID_HANDLE_VALUE && fileName && gf_is_target_path(fileName))
        gf_track_handle(result, fileName);
    return result;
}

static HANDLE WINAPI gf_create_file_a(
    LPCSTR fileName,
    DWORD desiredAccess,
    DWORD shareMode,
    LPSECURITY_ATTRIBUTES securityAttributes,
    DWORD creationDisposition,
    DWORD flagsAndAttributes,
    HANDLE templateFile)
{
    HANDLE result = g_realCreateFileA(
        fileName,
        desiredAccess,
        shareMode,
        securityAttributes,
        creationDisposition,
        flagsAndAttributes,
        templateFile);
    if (result != INVALID_HANDLE_VALUE && fileName)
    {
        WCHAR wide[GF_MAX_HANDLE_PATH];
        int length = MultiByteToWideChar(CP_ACP, 0, fileName, -1, wide, GF_MAX_HANDLE_PATH);
        if (length > 1 && gf_is_target_path(wide))
            gf_track_handle(result, wide);
    }
    return result;
}

static BOOL WINAPI gf_close_handle(HANDLE handle)
{
    gf_untrack_handle(handle);
    return g_realCloseHandle(handle);
}

static BOOL WINAPI gf_read_file(
    HANDLE file,
    LPVOID buffer,
    DWORD bytesToRead,
    LPDWORD bytesRead,
    LPOVERLAPPED overlapped)
{
    BOOL result = g_realReadFile(file, buffer, bytesToRead, bytesRead, overlapped);
    DWORD savedError = GetLastError();
    DWORD actual = bytesRead ? *bytesRead : 0;
    if (result && actual > 0 && !overlapped)
    {
        WCHAR path[GF_MAX_HANDLE_PATH];
        uint32_t pathLength = gf_find_handle_path(file, path, GF_MAX_HANDLE_PATH);
        if (pathLength > 0)
        {
            volatile uintptr_t anchor = 0;
            uintptr_t stackAddress = ((uintptr_t)&anchor + 64u + 15u) & ~(uintptr_t)15u;
            uint32_t stackLength = g_stackBytes;
            MEMORY_BASIC_INFORMATION memoryInfo;
            if (VirtualQuery((LPCVOID)stackAddress, &memoryInfo, sizeof(memoryInfo)) == 0 ||
                memoryInfo.State != MEM_COMMIT)
            {
                stackLength = 0;
            }
            else
            {
                uintptr_t regionEnd = (uintptr_t)memoryInfo.BaseAddress + memoryInfo.RegionSize;
                if (stackAddress >= regionEnd)
                    stackLength = 0;
                else if (stackAddress + stackLength > regionEnd)
                    stackLength = (uint32_t)(regionEnd - stackAddress);
            }
            if (stackLength >= 64)
            {
                gf_write_event(
                    1,
                    bytesToRead,
                    actual,
                    (uintptr_t)__builtin_return_address(0),
                    file,
                    buffer,
                    path,
                    pathLength,
                    stackAddress,
                    stackLength);
            }
        }
    }
    SetLastError(savedError);
    return result;
}

static int gf_is_api_address(ULONG_PTR value, ULONG_PTR first, ULONG_PTR second)
{
    return value == first || (second && value == second);
}

static void gf_patch_slot(ULONG_PTR* slot, ULONG_PTR expected, ULONG_PTR replacement)
{
    if (!slot || *slot != expected) return;
    AcquireSRWLockExclusive(&g_patchLock);
    int exists = 0;
    for (uint32_t i = 0; i < g_patchCount; i++)
    {
        if (g_patches[i].slot == slot)
        {
            exists = 1;
            break;
        }
    }
    if (!exists && g_patchCount < GF_MAX_PATCHES)
    {
        DWORD oldProtection;
        if (VirtualProtect(slot, sizeof(ULONG_PTR), PAGE_READWRITE, &oldProtection))
        {
            if (*slot == (ULONG_PTR)expected &&
                InterlockedCompareExchangePointer((PVOID volatile*)slot, (PVOID)replacement, (PVOID)expected) ==
                    (PVOID)expected)
            {
                g_patches[g_patchCount].slot = slot;
                g_patches[g_patchCount].original = (ULONG_PTR)expected;
                g_patchCount++;
            }
            VirtualProtect(slot, sizeof(ULONG_PTR), oldProtection, &oldProtection);
        }
    }
    ReleaseSRWLockExclusive(&g_patchLock);
}

static void gf_hook_image(HMODULE module)
{
    if (!module || module == g_module) return;
    BYTE* base = (BYTE*)module;
    IMAGE_DOS_HEADER* dos = (IMAGE_DOS_HEADER*)base;
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0) return;
    IMAGE_NT_HEADERS* nt = (IMAGE_NT_HEADERS*)(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE ||
        nt->OptionalHeader.Magic != GF_IMAGE_NT_MAGIC ||
        nt->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_IMPORT)
        return;
    IMAGE_DATA_DIRECTORY directory = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (directory.VirtualAddress == 0 || directory.Size == 0) return;
    IMAGE_IMPORT_DESCRIPTOR* descriptor = (IMAGE_IMPORT_DESCRIPTOR*)(base + directory.VirtualAddress);
    while (descriptor->Name != 0 || descriptor->FirstThunk != 0)
    {
        ULONG_PTR* thunk = (ULONG_PTR*)(base + descriptor->FirstThunk);
        if (!descriptor->FirstThunk) break;
        while (*thunk)
        {
            ULONG_PTR value = *thunk;
            if (gf_is_api_address(value, (ULONG_PTR)g_realReadFile, (ULONG_PTR)g_altReadFile))
                gf_patch_slot(thunk, value, (ULONG_PTR)gf_read_file);
            else if (gf_is_api_address(value, (ULONG_PTR)g_realCreateFileW, (ULONG_PTR)g_altCreateFileW))
                gf_patch_slot(thunk, value, (ULONG_PTR)gf_create_file_w);
            else if (gf_is_api_address(value, (ULONG_PTR)g_realCreateFileA, (ULONG_PTR)g_altCreateFileA))
                gf_patch_slot(thunk, value, (ULONG_PTR)gf_create_file_a);
            else if (gf_is_api_address(value, (ULONG_PTR)g_realCloseHandle, (ULONG_PTR)g_altCloseHandle))
                gf_patch_slot(thunk, value, (ULONG_PTR)gf_close_handle);
            thunk++;
        }
        descriptor++;
    }
}

static void gf_hook_all_modules(void)
{
    HMODULE modules[512];
    DWORD needed = 0;
    if (!EnumProcessModules(GetCurrentProcess(), modules, sizeof(modules), &needed)) return;
    DWORD count = needed / sizeof(HMODULE);
    if (count > 512) count = 512;
    for (DWORD i = 0; i < count; i++) gf_hook_image(modules[i]);
}

static void gf_restore_all_hooks(void)
{
    AcquireSRWLockExclusive(&g_patchLock);
    for (uint32_t i = 0; i < g_patchCount; i++)
    {
        DWORD oldProtection;
        ULONG_PTR* slot = g_patches[i].slot;
        if (VirtualProtect(slot, sizeof(ULONG_PTR), PAGE_READWRITE, &oldProtection))
        {
            InterlockedExchangePointer(
                (PVOID volatile*)slot,
                (PVOID)g_patches[i].original);
            VirtualProtect(slot, sizeof(ULONG_PTR), oldProtection, &oldProtection);
        }
    }
    g_patchCount = 0;
    ReleaseSRWLockExclusive(&g_patchLock);
}

static DWORD WINAPI gf_worker(LPVOID parameter)
{
    (void)parameter;
    WCHAR modulePath[GF_PATH_CAPACITY];
    DWORD pathLength = GetModuleFileNameW(g_module, modulePath, GF_PATH_CAPACITY);
    if (pathLength == 0 || pathLength >= GF_PATH_CAPACITY - 32) return 0;
    uint32_t directoryLength = pathLength;
    while (directoryLength > 0 && modulePath[directoryLength - 1] != L'\\' && modulePath[directoryLength - 1] != L'/')
        directoryLength--;
    const WCHAR configName[] = L"galforge-probe.cfg";
    if (directoryLength + (sizeof(configName) / sizeof(WCHAR)) >= GF_PATH_CAPACITY) return 0;
    for (uint32_t i = 0; configName[i]; i++) modulePath[directoryLength + i] = configName[i];
    modulePath[directoryLength + (sizeof(configName) / sizeof(WCHAR)) - 1] = 0;

    HANDLE config = CreateFileW(
        modulePath,
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        0,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        0);
    if (config != INVALID_HANDLE_VALUE)
    {
        HANDLE heap = GetProcessHeap();
        WCHAR* data = (WCHAR*)HeapAlloc(heap, 0, 256 * 1024);
        if (data)
        {
            DWORD bytesRead = 0;
            if (ReadFile(config, data, 256 * 1024 - 2, &bytesRead, 0) && bytesRead >= 2)
            {
                uint32_t chars = bytesRead / 2;
                data[chars] = 0;
                gf_parse_config(data, chars);
            }
            HeapFree(heap, 0, data);
        }
        CloseHandle(config);
    }
    if (!g_eventPath[0]) return 0;

    HMODULE kernelBase = GetModuleHandleW(L"kernelbase.dll");
    HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
    if (!kernelBase) kernelBase = kernel32;
    g_realReadFile = (ReadFileFunction)GetProcAddress(kernelBase, "ReadFile");
    g_realCreateFileW = (CreateFileWFunction)GetProcAddress(kernelBase, "CreateFileW");
    g_realCreateFileA = (CreateFileAFunction)GetProcAddress(kernelBase, "CreateFileA");
    g_realCloseHandle = (CloseHandleFunction)GetProcAddress(kernelBase, "CloseHandle");
    g_altReadFile = (ReadFileFunction)GetProcAddress(kernel32, "ReadFile");
    g_altCreateFileW = (CreateFileWFunction)GetProcAddress(kernel32, "CreateFileW");
    g_altCreateFileA = (CreateFileAFunction)GetProcAddress(kernel32, "CreateFileA");
    g_altCloseHandle = (CloseHandleFunction)GetProcAddress(kernel32, "CloseHandle");
    if (!g_realReadFile || !g_realCreateFileW || !g_realCreateFileA || !g_realCloseHandle) return 0;

    g_log = CreateFileW(
        g_eventPath,
        GENERIC_WRITE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        0,
        CREATE_ALWAYS,
        FILE_ATTRIBUTE_TEMPORARY,
        0);
    if (g_log == INVALID_HANDLE_VALUE) return 0;
    uint32_t header[2] = { 0x31504647u, 1u };
    DWORD written = 0;
    WriteFile(g_log, header, sizeof(header), &written, 0);

    ULONGLONG start = GetTickCount64();
    while (GetTickCount64() - start < (ULONGLONG)g_lifetimeSeconds * 1000ull)
    {
        gf_hook_all_modules();
        Sleep(100);
    }
    gf_restore_all_hooks();
    AcquireSRWLockExclusive(&g_logLock);
    if (g_log != INVALID_HANDLE_VALUE)
    {
        CloseHandle(g_log);
        g_log = INVALID_HANDLE_VALUE;
    }
    ReleaseSRWLockExclusive(&g_logLock);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
        HANDLE thread = CreateThread(0, 0, gf_worker, 0, 0, 0);
        if (thread) CloseHandle(thread);
    }
    return TRUE;
}
