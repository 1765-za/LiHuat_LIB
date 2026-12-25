#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <vector>
#include "NativeAuthority.h"

namespace {
std::atomic<HWND> gameWindow{nullptr};
DWORD ownerThread;
HWINEVENTHOOK visibilityEvents;
HWINEVENTHOOK boundsEvents;
std::vector<HWND> overlays;
UINT_PTR positionTimer;
std::atomic<uint64_t> hidden{0};

bool InGameProcess(HWND window) {
    DWORD pid = 0;
    return window && GetWindowThreadProcessId(window, &pid) != 0 && pid == GetCurrentProcessId();
}

bool IsSystemPopup(HWND window) {
    wchar_t name[64]{};
    if (!GetClassNameW(window, name, ARRAYSIZE(name))) return true;
    return lstrcmpiW(name, L"#32768") == 0 || lstrcmpiW(name, L"#32770") == 0
        || lstrcmpiW(name, L"tooltips_class32") == 0 || lstrcmpiW(name, L"ComboLBox") == 0
        || lstrcmpiW(name, L"SysShadow") == 0 || lstrcmpiW(name, L"IME") == 0
        || lstrcmpiW(name, L"MSCTFIME UI") == 0;
}

bool ExtendsBeyondGame(HWND window, HWND main) {
    if (IsIconic(main)) return true;
    RECT client{}, bounds{};
    if (!GetClientRect(main, &client) || !GetWindowRect(window, &bounds)) return false;
    POINT origin{};
    if (!ClientToScreen(main, &origin)) return false;
    OffsetRect(&client, origin.x, origin.y);
    return bounds.left < client.left || bounds.top < client.top
        || bounds.right > client.right || bounds.bottom > client.bottom;
}

enum class Surface { Ordinary, Contained, Detached };

Surface Classify(HWND window) {
    const HWND main = gameWindow.load();
    if (!main || window == main) return Surface::Ordinary;
    const LONG_PTR style = GetWindowLongPtrW(window, GWL_STYLE);
    if ((style & WS_CHILD) || IsSystemPopup(window)) return Surface::Ordinary;
    const LONG_PTR extended = GetWindowLongPtrW(window, GWL_EXSTYLE);
    const bool frameless = (style & WS_CAPTION) != WS_CAPTION;
    const bool passiveLayer = (extended & WS_EX_LAYERED)
        && (extended & (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE));
    if (!frameless && !passiveLayer) return Surface::Ordinary;
    return (extended & WS_EX_TOPMOST) || passiveLayer || ExtendsBeyondGame(window, main)
        ? Surface::Detached : Surface::Contained;
}

void CALLBACK CheckPositions(HWND, UINT, UINT_PTR, DWORD) noexcept;

void Forget(HWND window) {
    overlays.erase(std::remove(overlays.begin(), overlays.end(), window), overlays.end());
    if (overlays.empty() && positionTimer) {
        KillTimer(nullptr, positionTimer);
        positionTimer = 0;
    }
}

void Inspect(HWND window) {
    const Surface kind = InGameProcess(window) && IsWindowVisible(window) ? Classify(window) : Surface::Ordinary;
    if (kind == Surface::Ordinary) {
        Forget(window);
        return;
    }
    if (std::find(overlays.begin(), overlays.end(), window) == overlays.end()) overlays.push_back(window);
    // Z-order alone need not produce a location event. Only watch visible projection candidates.
    if (!positionTimer) positionTimer = SetTimer(nullptr, 0, 33, CheckPositions);
    if (kind == Surface::Contained) return;

    // A window can belong to a different UI thread. Never wait for its message loop.
    if (window != gameWindow.load() && InGameProcess(window) && ShowWindowAsync(window, SW_HIDE))
        hidden.fetch_add(1, std::memory_order_relaxed);
}

void CALLBACK CheckPositions(HWND, UINT, UINT_PTR id, DWORD) noexcept {
    if (id != positionTimer || !gameWindow.load() || ownerThread != GetCurrentThreadId()) return;
    try {
        const auto snapshot = overlays;
        for (HWND window : snapshot) Inspect(window);
    } catch (...) { }
}

void CALLBACK OnWindowEvent(HWINEVENTHOOK, DWORD event, HWND window, LONG object, LONG child, DWORD, DWORD) noexcept {
    if (!gameWindow.load() || !window || object != OBJID_WINDOW || child != CHILDID_SELF
        || ownerThread != GetCurrentThreadId()) return;
    try {
        if (window == gameWindow.load()) {
            if (event == EVENT_OBJECT_LOCATIONCHANGE || event == EVENT_OBJECT_STATECHANGE) {
                CheckPositions(nullptr, 0, positionTimer, 0);
            }
        } else if (event == EVENT_OBJECT_DESTROY || event == EVENT_OBJECT_HIDE) {
            Forget(window);
        } else {
            Inspect(window);
        }
    } catch (...) {
        // Exceptions must not escape a WinEvent callback.
    }
}

BOOL CALLBACK InspectExisting(HWND window, LPARAM) noexcept {
    try { Inspect(window); }
    catch (...) { return FALSE; }
    return TRUE;
}

void Stop() {
    gameWindow = nullptr;
    if (positionTimer) KillTimer(nullptr, positionTimer);
    positionTimer = 0;
    if (visibilityEvents) UnhookWinEvent(visibilityEvents);
    if (boundsEvents) UnhookWinEvent(boundsEvents);
    visibilityEvents = boundsEvents = nullptr;
    ownerThread = 0;
    overlays.clear();
}
}

extern "C" __declspec(dllexport) int __cdecl LihuatNative_OffscreenRenderStart(
    uint64_t authority, HWND window, const DWORD* threads, uint32_t count) {
    if (!lihuat::Authorized(authority) || !InGameProcess(window)
        || GetWindowThreadProcessId(window, nullptr) != GetCurrentThreadId() || (!threads && count)) return 0;
    if (gameWindow.load()) return gameWindow.load() == window ? 1 : 0;
    gameWindow = window;
    ownerThread = GetCurrentThreadId();
    const DWORD process = GetCurrentProcessId();
    visibilityEvents = SetWinEventHook(EVENT_OBJECT_DESTROY, EVENT_OBJECT_REORDER, nullptr,
        OnWindowEvent, process, 0, WINEVENT_OUTOFCONTEXT);
    boundsEvents = SetWinEventHook(EVENT_OBJECT_STATECHANGE, EVENT_OBJECT_LOCATIONCHANGE, nullptr,
        OnWindowEvent, process, 0, WINEVENT_OUTOFCONTEXT);
    if (!visibilityEvents || !boundsEvents) {
        Stop();
        return 0;
    }
    for (uint32_t i = 0; i < count; ++i) {
        if (threads[i] != 0) EnumThreadWindows(threads[i], InspectExisting, 0);
    }
    return 1;
}

extern "C" __declspec(dllexport) void __cdecl LihuatNative_OffscreenRenderStop(uint64_t authority) {
    if (ownerThread == GetCurrentThreadId() && lihuat::Authorized(authority)) Stop();
}

extern "C" __declspec(dllexport) uint64_t __cdecl LihuatNative_OffscreenHiddenCount() {
    return hidden.load(std::memory_order_relaxed);
}

extern "C" __declspec(dllexport) int __cdecl LihuatNative_IsGameRenderWindow(HWND window) {
    return InGameProcess(window) && window != GetDesktopWindow() && Classify(window) != Surface::Detached ? 1 : 0;
}
