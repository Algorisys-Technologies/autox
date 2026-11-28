// rpa-inject-{x86,x64}.exe <pid> <dll-path>
//
// Loads the GDI hook DLL into a running process and calls its GdiHook_InstallThread export.
// One build per architecture: the injector must match the target's bitness so that the address
// of LoadLibraryW (kernel32 is mapped at the same base in every process of one architecture)
// is valid in the target, and so that the remote PE headers have the injector's own layout.
//
// The install address is read from the export table of the module *loaded in the target*, not from
// the file on disk: if the file was rebuilt after an older copy was loaded, a local offset would point
// into the wrong code.
//
// Output, one line:  OK <remote-module-base-hex> <install-status>   (exit 0)
//                    ERR <step> <win32-error>                      (exit 1..9)
//                    ERR other-copy-loaded <path>                  (exit 4)
//                    ERR install-status <code>                     (exit 8)

#define UNICODE
#define _UNICODE
#define PSAPI_VERSION 2
#include <windows.h>
#include <psapi.h>
#include <stdio.h>
#include <string.h>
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

/// Module in the target with this file name. *pathOut receives its full path.
static HMODULE FindRemoteModule(HANDLE process, const wchar_t *fileName, wchar_t *pathOut) {
    HMODULE mods[1024];
    DWORD needed = 0;
    if (!EnumProcessModulesEx(process, mods, sizeof mods, &needed, LIST_MODULES_ALL)) return NULL;
    for (DWORD i = 0; i < needed / sizeof(HMODULE) && i < 1024; i++) {
        wchar_t name[MAX_PATH];
        if (GetModuleBaseNameW(process, mods[i], name, MAX_PATH) && _wcsicmp(name, fileName) == 0) {
            if (!GetModuleFileNameExW(process, mods[i], pathOut, MAX_PATH)) pathOut[0] = 0;
            return mods[i];
        }
    }
    return NULL;
}

static BOOL ReadRemote(HANDLE process, ULONG_PTR address, void *buffer, SIZE_T size) {
    SIZE_T read = 0;
    return ReadProcessMemory(process, (LPCVOID)address, buffer, size, &read) && read == size;
}

/// Address of an exported function in a module loaded in the target, from its in-memory export table. 0 if absent.
static ULONG_PTR RemoteExport(HANDLE process, HMODULE module, const char *name) {
    ULONG_PTR base = (ULONG_PTR)module;
    IMAGE_DOS_HEADER dos;
    IMAGE_NT_HEADERS nt;   // same layout as the target: the injector matches its architecture
    if (!ReadRemote(process, base, &dos, sizeof dos) || dos.e_magic != IMAGE_DOS_SIGNATURE) return 0;
    if (!ReadRemote(process, base + dos.e_lfanew, &nt, sizeof nt) || nt.Signature != IMAGE_NT_SIGNATURE) return 0;
    IMAGE_DATA_DIRECTORY dir = nt.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_EXPORT];
    if (!dir.VirtualAddress || !dir.Size) return 0;

    IMAGE_EXPORT_DIRECTORY exp;
    if (!ReadRemote(process, base + dir.VirtualAddress, &exp, sizeof exp)) return 0;
    const size_t want = strlen(name) + 1;
    for (DWORD i = 0; i < exp.NumberOfNames && i < 4096; i++) {
        DWORD nameRva = 0;
        char buf[64] = {0};
        if (!ReadRemote(process, base + exp.AddressOfNames + i * sizeof(DWORD), &nameRva, sizeof nameRva)) return 0;
        if (want > sizeof buf || !ReadRemote(process, base + nameRva, buf, want) || memcmp(buf, name, want) != 0) continue;
        WORD ordinal = 0;
        DWORD fnRva = 0;
        if (!ReadRemote(process, base + exp.AddressOfNameOrdinals + i * sizeof(WORD), &ordinal, sizeof ordinal)) return 0;
        if (ordinal >= exp.NumberOfFunctions) return 0;
        if (!ReadRemote(process, base + exp.AddressOfFunctions + ordinal * sizeof(DWORD), &fnRva, sizeof fnRva)) return 0;
        if (fnRva >= dir.VirtualAddress && fnRva < dir.VirtualAddress + dir.Size) return 0;   // forwarder, not code
        return base + fnRva;
    }
    return 0;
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

    HANDLE process = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION |
                                 PROCESS_VM_WRITE | PROCESS_VM_READ, FALSE, pid);
    if (!process) return Fail("open-process", 3);
    if (!SameArch(process)) { SetLastError(ERROR_BAD_EXE_FORMAT); return Fail("architecture-mismatch", 4); }

    wchar_t remotePath[MAX_PATH] = {0};
    HMODULE remote = FindRemoteModule(process, fileName, remotePath);
    if (remote && remotePath[0] && _wcsicmp(remotePath, dll) != 0) {
        // Same name, different file: an older robot's DLL. Do not call into it.
        printf("ERR other-copy-loaded %ls\n", remotePath);
        return 4;
    }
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
        remote = FindRemoteModule(process, fileName, remotePath);
        if (!remote) { SetLastError(ERROR_MOD_NOT_FOUND); return Fail("load-remote", 6); }
    }

    ULONG_PTR install = RemoteExport(process, remote, "GdiHook_InstallThread");
    if (!install) { SetLastError(ERROR_PROC_NOT_FOUND); return Fail("export", 6); }

    DWORD status = 0;
    if (!RunRemote(process, (LPTHREAD_START_ROUTINE)(void *)install, NULL, &status))
        return Fail("install", 7);

    CloseHandle(process);
    if (status != 0) {
        printf("ERR install-status %ld\n", (long)(int)status);   // MH_STATUS code, or -1 = pipe thread
        return 8;
    }
    printf("OK %p 0\n", (void *)remote);
    return 0;
}
