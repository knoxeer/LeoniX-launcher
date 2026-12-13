// LeoniX map hook. Sits beside larp.exe as hid.dll and forwards every call to Windows' own hid.dll.
// larp.exe loads winmm.dll late and takes only timeBeginPeriod from it. A map (lxmap.dll) has to run at that
// call, so when the launcher sets LEONIX_MAP we point larp's import slot at the map. Without it: no change.
#include <windows.h>
#include <delayimp.h>
#include <string.h>
#include "names.h"

extern "C" FARPROC real[NAME_COUNT] = {};
typedef UINT (WINAPI *Period)(UINT);

static FARPROC System(const wchar_t *library, const char *name) {
    wchar_t path[MAX_PATH];
    UINT length = GetSystemDirectoryW(path, MAX_PATH);
    if (!length || length + wcslen(library) + 2 > MAX_PATH) return nullptr;
    wcscat_s(path, L"\\");
    wcscat_s(path, library);
    HMODULE module = LoadLibraryW(path);
    return module ? GetProcAddress(module, name) : nullptr;
}

static UINT WINAPI MapPeriod(UINT period) {
    static Period target = nullptr;
    if (!target) {
        wchar_t path[1024];
        DWORD length = GetEnvironmentVariableW(L"LEONIX_MAP", path, 1024);
        if (length && length < 1024) {
            HMODULE map = LoadLibraryW(path);
            if (map) target = reinterpret_cast<Period>(GetProcAddress(map, "timeBeginPeriod"));
        }
        if (!target) target = reinterpret_cast<Period>(System(L"winmm.dll", "timeBeginPeriod"));
    }
    return target ? target(period) : 0;
}

static void Hook() {
    if (!GetEnvironmentVariableW(L"LEONIX_MAP", nullptr, 0)) return;
    BYTE *base = reinterpret_cast<BYTE *>(GetModuleHandleW(nullptr));
    auto dos = reinterpret_cast<IMAGE_DOS_HEADER *>(base);
    auto nt = reinterpret_cast<IMAGE_NT_HEADERS *>(base + dos->e_lfanew);
    auto directory = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DELAY_IMPORT];
    if (!directory.VirtualAddress) return;
    for (auto item = reinterpret_cast<ImgDelayDescr *>(base + directory.VirtualAddress); item->rvaDLLName; ++item) {
        if (!(item->grAttrs & dlattrRva) || _stricmp(reinterpret_cast<char *>(base + item->rvaDLLName), "winmm.dll")) continue;
        auto lookup = reinterpret_cast<IMAGE_THUNK_DATA *>(base + item->rvaINT);
        auto slot = reinterpret_cast<IMAGE_THUNK_DATA *>(base + item->rvaIAT);
        for (; lookup->u1.AddressOfData; ++lookup, ++slot) {
            if (IMAGE_SNAP_BY_ORDINAL(lookup->u1.Ordinal)) continue;
            auto name = reinterpret_cast<IMAGE_IMPORT_BY_NAME *>(base + lookup->u1.AddressOfData);
            if (strcmp(reinterpret_cast<char *>(name->Name), "timeBeginPeriod")) continue;
            DWORD protection;
            if (!VirtualProtect(slot, sizeof(*slot), PAGE_READWRITE, &protection)) return;
            slot->u1.Function = reinterpret_cast<ULONGLONG>(&MapPeriod);
            VirtualProtect(slot, sizeof(*slot), protection, &protection);
        }
    }
}

BOOL WINAPI DllMain(HINSTANCE, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        for (int i = 0; i < NAME_COUNT; ++i) real[i] = System(L"hid.dll", names[i]);
        Hook();
    }
    return TRUE;
}
