// rpa-inject-{x86,x64}.exe <pid> <dll-path>
//
// Loads the GDI hook DLL into a running process and calls its GdiHook_InstallThread export.
// One build per architecture: the injector must match the target's bitness so that the address
// of LoadLibraryW (kernel32 is mapped at the same base in every process of one architecture)
// is valid in the target.
//
// Output, one line:  OK <remote-module-base-hex> <install-status>   (exit 0)
//                    ERR <step> <win32-error>                      (exit 1..9)

#define UNICODE
#define _UNICODE
#define PSAPI_VERSION 2
#include <windows.h>
#include <psapi.h>
#include <stdio.h>
#include <wchar.h>

static int Fail(const char *step, int code) {
    printf("ERR %s %lu\n", step, (unsigned long)GetLastError());
    return code;
}

static int SameArch(HANDLE process) {
    BOOL selfWow = FALSE, targetWow = FALSE;
    IsWow64Process(GetCurrentProcess(), &selfWow);
    IsWow64Process(process, &targetWow);
    return selfWow == targetWow;
}

/// Base address of a module with this file name in the target, or NULL.
static HMODULE FindRemoteModule(HANDLE process, const wchar_t *fileName) {
    HMODULE mods[1024];
    DWORD needed = 0;
    if (!EnumProcessModulesEx(process, mods, sizeof mods, &needed, LIST_MODULES_ALL)) return NULL;
    for (DWORD i = 0; i < needed / sizeof(HMODULE) && i < 1024; i++) {
        wchar_t name[MAX_PATH];
        if (GetModuleBaseNameW(process, mods[i], name, MAX_PATH) && _wcsicmp(name, fileName) == 0) return mods[i];
    }
    return NULL;
}

/// Runs fn(arg) on a new thread in the target and returns the thread's exit code.
static BOOL RunRemote(HANDLE process, LPTHREAD_START_ROUTINE fn, LPVOID arg, DWORD *exitCode) {
    HANDLE th = CreateRemoteThread(process, NULL, 0, fn, arg, 0, NULL);
    if (!th) return FALSE;
    BOOL ok = WaitForSingleObject(th, 15000) == WAIT_OBJECT_0 && GetExitCodeThread(th, exitCode);
    CloseHandle(th);
    return ok;
}

int wmain(int argc, wchar_t **argv) {
    if (argc != 3) {
        printf("usage: rpa-inject <pid> <dll-path>\n");
        return 9;
    }
    DWORD pid = (DWORD)wcstoul(argv[1], NULL, 10);
    wchar_t dll[MAX_PATH];
    if (!GetFullPathNameW(argv[2], MAX_PATH, dll, NULL)) return Fail("path", 2);
    const wchar_t *fileName = wcsrchr(dll, L'\\') ? wcsrchr(dll, L'\\') + 1 : dll;

    // Offset of the install export, from a local copy loaded without running its code.
    HMODULE local = LoadLibraryExW(dll, NULL, DONT_RESOLVE_DLL_REFERENCES);
    if (!local) return Fail("load-local", 2);
    FARPROC localInstall = GetProcAddress(local, "GdiHook_InstallThread");
    if (!localInstall) return Fail("export", 2);
    ULONG_PTR installOffset = (ULONG_PTR)localInstall - (ULONG_PTR)local;

    HANDLE process = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION |
                                 PROCESS_VM_WRITE | PROCESS_VM_READ, FALSE, pid);
    if (!process) return Fail("open-process", 3);
    if (!SameArch(process)) { SetLastError(ERROR_BAD_EXE_FORMAT); return Fail("architecture-mismatch", 4); }

    HMODULE remote = FindRemoteModule(process, fileName);
    if (!remote) {
        size_t bytes = (wcslen(dll) + 1) * sizeof(wchar_t);
        LPVOID mem = VirtualAllocEx(process, NULL, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        if (!mem) return Fail("alloc", 5);
        if (!WriteProcessMemory(process, mem, dll, bytes, NULL)) return Fail("write", 5);
        LPTHREAD_START_ROUTINE loadLibrary =
            (LPTHREAD_START_ROUTINE)(void *)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW");
        DWORD loaded = 0;
        BOOL ran = RunRemote(process, loadLibrary, mem, &loaded);
        VirtualFreeEx(process, mem, 0, MEM_RELEASE);
        if (!ran) return Fail("load-remote", 6);
        // The exit code holds only the low 32 bits of the HMODULE on x64, so look the module up instead.
        remote = FindRemoteModule(process, fileName);
        if (!remote) { SetLastError(ERROR_MOD_NOT_FOUND); return Fail("load-remote", 6); }
    }

    DWORD status = 0;
    if (!RunRemote(process, (LPTHREAD_START_ROUTINE)(void *)((ULONG_PTR)remote + installOffset), NULL, &status))
        return Fail("install", 7);

    printf("OK %p %lu\n", (void *)remote, (unsigned long)status);
    CloseHandle(process);
    return status == 0 ? 0 : 8;
}
