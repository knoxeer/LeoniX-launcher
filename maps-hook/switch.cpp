// LeoniX map switch: F4 goes between the city and the map while the game is running.
// The map is an ordinary hot mod (lxmap.dll), so this asks the loader to load or unload it,
// the same way the launcher swaps a mod, and puts the player back where they were.
#include "sdk.h"

#include <cstdio>
#include <string>

// The runtime's functions, bound by name from the module that loads us.
#define RUNTIME(X)                                                                       \
    X(void, scriptRegister, (HMODULE module, void (*main)()), (module, main))            \
    X(void, scriptUnregister, (HMODULE module), (module))                                \
    X(void, scriptWait, (DWORD ms), (ms))                                                \
    X(void, nativeInit, (uint64_t id), (id))                                             \
    X(void, nativePush64, (uint64_t cell), (cell))                                       \
    X(uint64_t*, nativeCall, (), ())                                                     \
    X(void, keyboardHandlerRegister, (KeyboardHandler handler), (handler))               \
    X(void, keyboardHandlerUnregister, (KeyboardHandler handler), (handler))             \
    X(void, showNotification, (const char* utf8), (utf8))                                \
    X(void, logLine, (const char* utf8), (utf8))

#define POINTER(ret, name, params, args) static ret(*p_##name) params = nullptr;
RUNTIME(POINTER)
#define THUNK(ret, name, params, args) extern "C" ret name params { return p_##name args; }
RUNTIME(THUNK)

namespace {
volatile bool pressed = false, stopping = false, stopped = false;
int slot = 0;  // the loader's slot of the loaded map; 0 while in the city
Vector3 home;
bool have_home = false;

std::wstring variable(const wchar_t* name)
{
    wchar_t value[4096];
    const DWORD length = GetEnvironmentVariableW(name, value, 4096);
    return length && length < 4096 ? std::wstring(value, length) : std::wstring();
}

std::string utf8(const std::wstring& text)
{
    if (text.empty()) return {};
    std::string out(WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), static_cast<int>(out.size()), nullptr, nullptr);
    return out;
}

std::string quoted(const std::string& text)
{
    std::string out = "\"";
    for (char c : text) {
        if (c == '"' || c == '\\') out += '\\';
        out += c;
    }
    return out + "\"";
}

// Sends one request to the loader and waits for its answer (frames keep running).
std::string ask(const std::string& body)
{
    static unsigned long long counter = 0;
    const std::wstring folder = variable(L"LEONIX_ADMIN_DIR");
    if (folder.empty()) return {};
    char id[33];
    snprintf(id, sizeof id, "%08lx%08llx%016llx", GetCurrentProcessId(), GetTickCount64() & 0xFFFFFFFFull, ++counter);
    const std::wstring name(id, id + 32);
    const std::wstring request = folder + L"\\request-" + name + L".json";
    const std::wstring response = folder + L"\\response-" + name + L".json";
    const std::wstring temporary = request + L".tmp";
    const std::string text = "{\"id\":\"" + std::string(id) + "\"," + body + "}";
    FILE* file = nullptr;
    if (_wfopen_s(&file, temporary.c_str(), L"wb") || !file) return {};
    fwrite(text.data(), 1, text.size(), file);
    fclose(file);
    if (!MoveFileExW(temporary.c_str(), request.c_str(), MOVEFILE_REPLACE_EXISTING)) return {};
    const ULONGLONG deadline = GetTickCount64() + 30000;
    while (GetTickCount64() < deadline && !stopping) {
        WAIT(0);
        if (_wfopen_s(&file, response.c_str(), L"rb") || !file) continue;
        char answer[4096];
        const size_t read = fread(answer, 1, sizeof answer - 1, file);
        fclose(file);
        DeleteFileW(response.c_str());
        return std::string(answer, read);
    }
    return {};
}

void freeze(Entity ped, bool on) { ENTITY::FREEZE_ENTITY_POSITION(ped, on ? TRUE : FALSE); }

void toCity()
{
    // Hold the player while the floor disappears, then put them back and keep them there
    // until the streets around have loaded.
    freeze(PLAYER::PLAYER_PED_ID(), true);
    const std::string answer = ask("\"op\":\"unload\",\"slot\":" + std::to_string(slot));
    if (answer.find("\"ok\":true") == std::string::npos) {
        logLine(("[LeoniX switch] unload failed: " + answer).c_str());
        showNotification("LeoniX: could not leave the map");
        freeze(PLAYER::PLAYER_PED_ID(), false);
        return;
    }
    slot = 0;
    if (have_home) {
        // Move once and hold still while the streets load. Setting the position every frame makes the
        // character shake, so it is set again only if something has carried the player away.
        const ULONGLONG until = GetTickCount64() + 1000;
        bool placed = false;
        while (GetTickCount64() < until && !stopping) {
            const Entity ped = PLAYER::PLAYER_PED_ID();
            const Vector3 at = ENTITY::GET_ENTITY_COORDS(ped, TRUE);
            const float dx = at.x - home.x, dy = at.y - home.y, dz = at.z - home.z;
            if (!placed || dx * dx + dy * dy + dz * dz > 9.f) {
                ENTITY::SET_ENTITY_COORDS_NO_OFFSET(ped, home, FALSE, FALSE, FALSE, 0.f);
                placed = true;
            }
            freeze(ped, true);
            WAIT(0);
        }
    }
    freeze(PLAYER::PLAYER_PED_ID(), false);
    showNotification("LeoniX: city");
}

void toMap()
{
    const std::wstring map = variable(L"LEONIX_MAP");
    const std::string hash = utf8(variable(L"LEONIX_MAP_SHA256"));
    if (map.empty() || hash.empty()) return;
    home = ENTITY::GET_ENTITY_COORDS(PLAYER::PLAYER_PED_ID(), TRUE);
    have_home = true;
    showNotification("LeoniX: loading the map...");
    const std::string answer = ask("\"op\":\"load\",\"file\":" + quoted(utf8(map)) + ",\"sha256\":" + quoted(hash) + ",\"role\":\"mod\"");
    const size_t at = answer.find("\"slot\":");
    if (answer.find("\"ok\":true") == std::string::npos || at == std::string::npos) {
        logLine(("[LeoniX switch] load failed: " + answer).c_str());
        showNotification("LeoniX: could not load the map");
        return;
    }
    slot = atoi(answer.c_str() + at + 7);
}

void keyboard(DWORD key, WORD, BYTE, BOOL, BOOL isWithAlt, BOOL wasDownBefore, BOOL isUpNow)
{
    if (key == VK_F4 && !isWithAlt && !wasDownBefore && !isUpNow) pressed = true;
}

void script()
{
    bool greeted = false;
    for (;;) {
        if (stopping) {
            if (!stopped) keyboardHandlerUnregister(keyboard);
            stopped = true;
        } else {
            if (!greeted) {
                showNotification("LeoniX: F4 - city / map");
                greeted = true;
            }
            if (pressed) {
                if (slot) toCity(); else toMap();
                pressed = false;  // presses made while switching are ignored
            }
        }
        WAIT(0);
    }
}
}  // namespace

extern "C" __declspec(dllexport) int leonixHotAttach(HMODULE runtime, HMODULE self)
{
    bool complete = true;
#define BIND(ret, name, params, args)                                                                      \
    p_##name = reinterpret_cast<decltype(p_##name)>(reinterpret_cast<void*>(GetProcAddress(runtime, #name))); \
    complete = complete && p_##name;
    RUNTIME(BIND)
    if (!complete) return 0;
    stopping = stopped = false;
    scriptRegister(self, script);
    keyboardHandlerRegister(keyboard);
    return 1;
}
extern "C" __declspec(dllexport) void leonixHotStop() { stopping = true; }
extern "C" __declspec(dllexport) int leonixHotStopped() { return stopped ? 1 : 0; }
