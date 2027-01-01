#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dcomp.h>
#include <WebView2.h>
#include <wrl.h>

#include <array>
#include <chrono>
#include <cmath>
#include <format>
#include <iostream>
#include <memory>
#include <optional>
#include <stdexcept>

using Microsoft::WRL::Callback;
using Microsoft::WRL::ComPtr;

namespace {
constexpr LONG Width = 300;
constexpr LONG Height = 150;
constexpr wchar_t WindowClass[] = L"SharpiteWebViewCompositionProbe";

void Check(HRESULT result, const char* operation)
{
    if (FAILED(result))
        throw std::runtime_error(std::format("{} failed (0x{:08X})", operation, static_cast<unsigned>(result)));
}

void Win32(bool succeeded, const char* operation)
{
    if (!succeeded)
        throw std::runtime_error(std::format("{} failed (Win32 {})", operation, GetLastError()));
}

template<class Ready>
void WaitFor(const char* operation, Ready ready)
{
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(15);
    for (;;) {
        MSG message{};
        while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) {
            TranslateMessage(&message);
            DispatchMessageW(&message);
        }
        if (ready()) return;
        if (std::chrono::steady_clock::now() >= deadline)
            throw std::runtime_error(std::format("Timed out waiting for {}", operation));
        MsgWaitForMultipleObjectsEx(0, nullptr, 25, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
    }
}

template<class Interface, class Handler, class Start>
ComPtr<Interface> AwaitObject(const char* operation, Start start)
{
    struct Result {
        ComPtr<Interface> object;
        HRESULT error = E_PENDING;
    };
    auto result = std::make_shared<Result>();
    auto callback = Callback<Handler>([result](HRESULT error, Interface* object) -> HRESULT {
        result->object = object;
        result->error = error;
        return S_OK;
    });
    Check(start(callback.Get()), operation);
    WaitFor(operation, [&] { return result->error != E_PENDING; });
    Check(result->error, operation);
    if (!result->object) throw std::runtime_error(std::format("{} returned no object", operation));
    return result->object;
}

class FixtureWindow {
public:
    FixtureWindow()
    {
        WNDCLASSW type{};
        type.hInstance = GetModuleHandleW(nullptr);
        type.lpfnWndProc = [](HWND window, UINT message, WPARAM wp, LPARAM lp) -> LRESULT {
            return message == WM_NCHITTEST ? HTCLIENT : DefWindowProcW(window, message, wp, lp);
        };
        type.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        type.lpszClassName = WindowClass;
        Win32(RegisterClassW(&type) != 0, "RegisterClassW");
        RECT area{};
        Win32(SystemParametersInfoW(SPI_GETWORKAREA, 0, &area, 0) != FALSE, "Get work area");
        const int x = (area.left + area.right - Width) / 2;
        const int y = (area.top + area.bottom - Height) / 2;
        window = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST, WindowClass, L"Owned WebView2 visual probe",
            WS_POPUP, x, y, Width, Height, nullptr, nullptr, type.hInstance, nullptr);
        Win32(window != nullptr, "CreateWindowExW");
        Win32(SetWindowPos(window, HWND_TOPMOST, x, y, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW) != FALSE, "SetWindowPos");
        UpdateWindow(window);
    }

    ~FixtureWindow()
    {
        if (window) DestroyWindow(window);
        UnregisterClassW(WindowClass, GetModuleHandleW(nullptr));
    }

    HWND window{};
};

class PixelSampler {
public:
    explicit PixelSampler(HWND window) : window(window)
    {
        screen = GetDC(nullptr);
        Win32(screen != nullptr, "GetDC");
        dc = CreateCompatibleDC(screen);
        Win32(dc != nullptr, "CreateCompatibleDC");
        BITMAPINFO info{};
        info.bmiHeader.biSize = sizeof(info.bmiHeader);
        info.bmiHeader.biWidth = 1;
        info.bmiHeader.biHeight = -1;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = 32;
        bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &pixels, nullptr, 0);
        Win32(bitmap != nullptr, "CreateDIBSection");
        previous = SelectObject(dc, bitmap);
        Win32(previous != nullptr && previous != HGDI_ERROR, "SelectObject");
    }

    ~PixelSampler()
    {
        if (previous && previous != HGDI_ERROR) SelectObject(dc, previous);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
        if (screen) ReleaseDC(nullptr, screen);
    }

    std::optional<std::array<COLORREF, 2>> Read() const
    {
        RECT bounds{};
        Win32(GetWindowRect(window, &bounds) != FALSE, "GetWindowRect");
        POINT left{bounds.left + 75, bounds.top + 75}, right{bounds.left + 225, bounds.top + 75};
        if (GetAncestor(WindowFromPhysicalPoint(left), GA_ROOT) != window ||
            GetAncestor(WindowFromPhysicalPoint(right), GA_ROOT) != window)
            return std::nullopt;
        return std::array{ReadAt(left), ReadAt(right)};
    }

    void Report() const
    {
        RECT bounds{};
        GetWindowRect(window, &bounds);
        auto describe = [&](POINT point) {
            HWND hit = WindowFromPhysicalPoint(point);
            if (!hit) return "no hit";
            if (hit == window) return "host";
            if (GetAncestor(hit, GA_ROOT) == window) return "child";
            DWORD process{};
            GetWindowThreadProcessId(hit, &process);
            return process == GetCurrentProcessId() ? "same process" : "another process";
        };
        std::cerr << std::format("Owned host visible={}, topmost={}, first point={}, second point={}\n",
            IsWindowVisible(window) != FALSE, (GetWindowLongW(window, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0,
            describe({bounds.left + 75, bounds.top + 75}), describe({bounds.left + 225, bounds.top + 75}));
    }

private:
    COLORREF ReadAt(POINT point) const
    {
        Win32(BitBlt(dc, 0, 0, 1, 1, screen, point.x, point.y, SRCCOPY | CAPTUREBLT) != FALSE, "BitBlt");
        Win32(GdiFlush() != FALSE, "GdiFlush");
        auto value = *static_cast<const DWORD*>(pixels);
        return RGB((value >> 16) & 255, (value >> 8) & 255, value & 255);
    }

    HWND window;
    HDC screen{}, dc{};
    HBITMAP bitmap{};
    HGDIOBJ previous{};
    void* pixels{};
};

bool Near(COLORREF observed, COLORREF expected)
{
    return std::abs(GetRValue(observed) - GetRValue(expected)) <= 4 &&
        std::abs(GetGValue(observed) - GetGValue(expected)) <= 4 &&
        std::abs(GetBValue(observed) - GetBValue(expected)) <= 4;
}

bool Dimmed(COLORREF observed, bool red)
{
    auto channel = red ? GetRValue(observed) : GetGValue(observed);
    auto other = red ? GetGValue(observed) : GetRValue(observed);
    return channel >= 32 && channel <= 223 && other <= 4 && GetBValue(observed) <= 4;
}

template<class Matches>
void ExpectPixels(const PixelSampler& sampler, const char* stage, Matches matches)
{
    std::array<COLORREF, 2> sampled{};
    bool owned = false;
    try {
        WaitFor(stage, [&] {
            auto pixel = sampler.Read();
            if (!pixel) return false;
            owned = true;
            sampled = *pixel;
            return matches(sampled[0], sampled[1]);
        });
    } catch (const std::exception&) {
        if (owned)
            std::cerr << std::format("Last {} samples (COLORREF) {:06X}/{:06X}\n", stage, sampled[0], sampled[1]);
        else sampler.Report();
        throw;
    }
    std::cout << std::format("{} (COLORREF) {:06X}/{:06X}\n", stage, sampled[0], sampled[1]);
}

void Probe(const wchar_t* profile)
{
    FixtureWindow fixture;
    PixelSampler sampler(fixture.window);
    ComPtr<IDCompositionDevice> device;
    ComPtr<IDCompositionTarget> target;
    ComPtr<IDCompositionVisual> root, content;
    ComPtr<IDCompositionEffectGroup> effect;
    Check(DCompositionCreateDevice(nullptr, IID_PPV_ARGS(&device)), "DCompositionCreateDevice");
    Check(device->CreateTargetForHwnd(fixture.window, TRUE, &target), "CreateTargetForHwnd");
    Check(device->CreateVisual(&root), "CreateVisual(root)");
    Check(device->CreateVisual(&content), "CreateVisual(content)");
    Check(device->CreateEffectGroup(&effect), "CreateEffectGroup");
    Check(root->AddVisual(content.Get(), FALSE, nullptr), "AddVisual");
    Check(root->SetEffect(effect.Get()), "SetEffect");
    Check(target->SetRoot(root.Get()), "SetRoot");

    auto environment = AwaitObject<ICoreWebView2Environment, ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler>(
        "CreateCoreWebView2EnvironmentWithOptions",
        [&](auto callback) { return CreateCoreWebView2EnvironmentWithOptions(nullptr, profile, nullptr, callback); });
    ComPtr<ICoreWebView2Environment3> environment3;
    Check(environment.As(&environment3), "Query ICoreWebView2Environment3");
    auto composition = AwaitObject<ICoreWebView2CompositionController,
        ICoreWebView2CreateCoreWebView2CompositionControllerCompletedHandler>(
        "CreateCoreWebView2CompositionController",
        [&](auto callback) { return environment3->CreateCoreWebView2CompositionController(fixture.window, callback); });
    ComPtr<ICoreWebView2Controller> controller;
    Check(composition.As(&controller), "Query ICoreWebView2Controller");
    Check(controller->put_Bounds({0, 0, Width, Height}), "SetBounds");
    Check(composition->put_RootVisualTarget(content.Get()), "SetRootVisualTarget");
    Check(controller->put_IsVisible(TRUE), "SetVisible");
    Check(device->Commit(), "Commit baseline visual");
    ComPtr<ICoreWebView2> page;
    Check(controller->get_CoreWebView2(&page), "GetCoreWebView2");
    Check(page->NavigateToString(L"<!doctype html><title>Owned composition test</title><style>html{background:#00ff00}</style>"),
        "NavigateToString");
    Win32(SetWindowPos(fixture.window, HWND_TOPMOST, 0, 0, 0, 0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE) != FALSE, "Reestablish owned host z-order");

    ExpectPixels(sampler, "baseline green", [](auto left, auto right) {
        return Near(left, RGB(0, 255, 0)) && Near(right, RGB(0, 255, 0));
    });
    Check(effect->SetOpacity(0.5f), "SetOpacity");
    Check(root->SetClip(D2D_RECT_F{0, 0, Width / 2.0f, Height}), "SetClip");
    Check(device->Commit(), "Commit clip and opacity");
    ExpectPixels(sampler, "dim green and black clip", [](auto left, auto right) {
        return Dimmed(left, false) && Near(right, RGB(0, 0, 0));
    });

    auto scriptResult = std::make_shared<HRESULT>(E_PENDING);
    Check(page->ExecuteScript(L"document.documentElement.style.backgroundColor = '#ff0000'",
        Callback<ICoreWebView2ExecuteScriptCompletedHandler>([scriptResult](HRESULT value, LPCWSTR) -> HRESULT {
            *scriptResult = value;
            return S_OK;
        }).Get()), "ExecuteScript");
    WaitFor("the DOM color change", [&] { return *scriptResult != E_PENDING; });
    Check(*scriptResult, "Apply DOM color change");
    ExpectPixels(sampler, "live dim red and black clip", [](auto left, auto right) {
        return Dimmed(left, true) && Near(right, RGB(0, 0, 0));
    });

    Check(effect->SetOpacity(1.0f), "ClearOpacity");
    Check(root->SetClip(static_cast<IDCompositionClip*>(nullptr)), "ClearClip");
    Check(device->Commit(), "Commit restored visual");
    ExpectPixels(sampler, "restored full red", [](auto left, auto right) {
        return Near(left, RGB(255, 0, 0)) && Near(right, RGB(255, 0, 0));
    });
    Check(composition->put_RootVisualTarget(nullptr), "DetachRootVisualTarget");
    Check(controller->Close(), "CloseController");
    std::cout << "PASS: DirectComposition clip and opacity applied to live WebView2 DOM changes and restored\n";
}
}

int wmain(int argc, wchar_t** argv)
{
    if (argc != 2) {
        std::cerr << "Pass an isolated WebView2 profile directory.\n";
        return 2;
    }
    HRESULT initialized = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    if (FAILED(initialized)) return 2;
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    int status = 0;
    try { Probe(argv[1]); }
    catch (const std::exception& exception) {
        std::cerr << exception.what() << '\n';
        status = 1;
    }
    CoUninitialize();
    return status;
}
