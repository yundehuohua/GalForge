#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <psapi.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

static void report_error(const wchar_t* what, DWORD error)
{
    fwprintf(stderr, L"%ls: Win32 error %lu\n", what, error);
}

static int same_name(const WCHAR* left, const WCHAR* right)
{
    while (*left && *right)
    {
        WCHAR a = *left++, b = *right++;
        if (a >= 'A' && a <= 'Z') a = (WCHAR)(a + 32);
        if (b >= 'A' && b <= 'Z') b = (WCHAR)(b + 32);
        if (a != b) return 0;
    }
    return *left == 0 && *right == 0;
}

static void* find_remote_proc(HANDLE process, void* localProc)
{
    HMODULE localModules[512];
    DWORD localNeeded = 0;
    if (!EnumProcessModules(GetCurrentProcess(), localModules, sizeof(localModules), &localNeeded))
        return NULL;
    DWORD localCount = localNeeded / sizeof(HMODULE);
    if (localCount > 512) localCount = 512;

    WCHAR moduleName[256];
    WCHAR targetName[256];
    HMODULE remoteModules[1024];
    DWORD remoteNeeded = 0;
    if (!EnumProcessModulesEx(process, remoteModules, sizeof(remoteModules), &remoteNeeded, 0x03))
        return NULL;
    DWORD remoteCount = remoteNeeded / sizeof(HMODULE);
    if (remoteCount > 1024) remoteCount = 1024;

    for (DWORD i = 0; i < localCount; i++)
    {
        MODULEINFO info;
        if (!GetModuleInformation(GetCurrentProcess(), localModules[i], &info, sizeof(info))) continue;
        uintptr_t base = (uintptr_t)info.lpBaseOfDll;
        uintptr_t proc = (uintptr_t)localProc;
        if (proc < base || proc >= base + info.SizeOfImage) continue;
        DWORD nameLength = GetModuleBaseNameW(GetCurrentProcess(), localModules[i], moduleName, 256);
        if (nameLength == 0) return NULL;
        for (DWORD j = 0; j < remoteCount; j++)
        {
            if (GetModuleBaseNameW(process, remoteModules[j], targetName, 256) == 0) continue;
            if (!same_name(moduleName, targetName)) continue;
            return (BYTE*)remoteModules[j] + (proc - base);
        }
        return NULL;
    }
    return NULL;
}

static int inject_into(DWORD processId, const WCHAR* dllPath)
{
    HANDLE process = OpenProcess(
        PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION |
        PROCESS_VM_READ | PROCESS_VM_WRITE,
        FALSE,
        processId);
    if (!process)
    {
        report_error(L"OpenProcess", GetLastError());
        return 3;
    }

    SIZE_T bytes = (wcslen(dllPath) + 1) * sizeof(WCHAR);
    void* remoteBuffer = VirtualAllocEx(process, NULL, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!remoteBuffer)
    {
        report_error(L"VirtualAllocEx", GetLastError());
        CloseHandle(process);
        return 4;
    }

    int exitCode = 0;
    if (!WriteProcessMemory(process, remoteBuffer, dllPath, bytes, NULL))
    {
        report_error(L"WriteProcessMemory", GetLastError());
        exitCode = 5;
    }

    if (exitCode == 0)
    {
        HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll");
        void* localLoadLibrary = kernel32 ? (void*)GetProcAddress(kernel32, "LoadLibraryW") : NULL;
        void* remoteLoadLibrary = localLoadLibrary ? find_remote_proc(process, localLoadLibrary) : NULL;
        if (!remoteLoadLibrary)
        {
            fwprintf(stderr, L"unable to resolve remote LoadLibraryW\n");
            exitCode = 6;
        }
        else
        {
            HANDLE thread = CreateRemoteThread(
                process,
                NULL,
                0,
                (LPTHREAD_START_ROUTINE)remoteLoadLibrary,
                remoteBuffer,
                0,
                NULL);
            if (!thread)
            {
                report_error(L"CreateRemoteThread", GetLastError());
                exitCode = 7;
            }
            else
            {
                DWORD wait = WaitForSingleObject(thread, 15000);
                if (wait != WAIT_OBJECT_0)
                {
                    fwprintf(stderr, L"injection thread timed out\n");
                    exitCode = 8;
                }
                else
                {
                    DWORD remoteResult = 0;
                    if (!GetExitCodeThread(thread, &remoteResult) || remoteResult == 0)
                    {
                        fwprintf(stderr, L"remote LoadLibraryW failed\n");
                        exitCode = 9;
                    }
                }
                CloseHandle(thread);
            }
        }
    }

    VirtualFreeEx(process, remoteBuffer, 0, MEM_RELEASE);
    CloseHandle(process);
    return exitCode;
}

int wmain(int argc, wchar_t** argv)
{
    if (argc < 3)
    {
        fwprintf(stderr, L"usage: GalForge.Inject32 <pid> <dll-path>\n");
        return 2;
    }

    DWORD processId = (DWORD)wcstoul(argv[1], NULL, 10);
    if (processId == 0)
    {
        fwprintf(stderr, L"invalid process id\n");
        return 2;
    }
    return inject_into(processId, argv[2]);
}
