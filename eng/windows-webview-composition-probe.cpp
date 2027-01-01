#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dcomp.h>
#include <WebView2.h>
#include <wrl.h>
#ifdef SHARPITE_PNG_MASK
#include <DispatcherQueue.h>
#include <UIAutomationCore.h>
#include <commctrl.h>
#include <d2d1_1.h>
#include <d3d11.h>
#include <windowsx.h>
#include <windows.ui.composition.interop.h>
#include <wincodec.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.System.h>
#include <winrt/Windows.UI.Composition.Desktop.h>
#endif

#include <array>
#include <chrono>
#include <cmath>
#include <format>
#include <iostream>
#include <memory>
#include <optional>
#include <span>
#include <stdexcept>
#include <string>
#include <type_traits>
#include <vector>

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
    explicit FixtureWindow(bool useBackdrop = false)
    {
        WNDCLASSW type{};
        type.hInstance = GetModuleHandleW(nullptr);
        type.lpfnWndProc = [](HWND window, UINT message, WPARAM wp, LPARAM lp) -> LRESULT {
            if (message == WM_NCCREATE) {
                auto create = reinterpret_cast<const CREATESTRUCTW*>(lp);
                SetWindowLongPtrW(window, GWLP_USERDATA, create->lpCreateParams ? 1 : 0);
            }
            if (message == WM_PAINT && GetWindowLongPtrW(window, GWLP_USERDATA) != 0) {
                PAINTSTRUCT paint{};
                HDC dc = BeginPaint(window, &paint);
                SetDCBrushColor(dc, RGB(0, 0, 255));
                FillRect(dc, &paint.rcPaint, static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
                EndPaint(window, &paint);
                return 0;
            }
            return message == WM_NCHITTEST ? HTCLIENT : DefWindowProcW(window, message, wp, lp);
        };
        type.hbrBackground = static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH));
        type.lpszClassName = WindowClass;
        Win32(RegisterClassW(&type) != 0, "RegisterClassW");
        RECT area{};
        Win32(SystemParametersInfoW(SPI_GETWORKAREA, 0, &area, 0) != FALSE, "Get work area");
        const int x = (area.left + area.right - Width) / 2;
        const int y = (area.top + area.bottom - Height) / 2;
        constexpr DWORD Style = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
        if (useBackdrop) {
            backdrop = CreateWindowExW(Style, WindowClass, L"Owned blue composition backdrop",
                WS_POPUP, x, y, Width, Height, nullptr, nullptr, type.hInstance, this);
            Win32(backdrop != nullptr, "Create backdrop window");
            Win32(SetWindowPos(backdrop, HWND_TOPMOST, x, y, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW) != FALSE,
                "Show backdrop window");
            UpdateWindow(backdrop);
        }
        DWORD style = Style | (useBackdrop ? WS_EX_NOREDIRECTIONBITMAP : 0);
        window = CreateWindowExW(style, WindowClass, L"Owned WebView2 visual probe",
            WS_POPUP, x, y, Width, Height, nullptr, nullptr, type.hInstance, nullptr);
        Win32(window != nullptr, "CreateWindowExW");
        Win32(SetWindowPos(window, HWND_TOPMOST, x, y, Width, Height, SWP_NOACTIVATE | SWP_SHOWWINDOW) != FALSE, "SetWindowPos");
        UpdateWindow(window);
    }

    ~FixtureWindow()
    {
        if (window) DestroyWindow(window);
        if (backdrop) DestroyWindow(backdrop);
        UnregisterClassW(WindowClass, GetModuleHandleW(nullptr));
    }

    HWND window{}, backdrop{};
};

class PixelSampler {
public:
    explicit PixelSampler(HWND window, HWND backdrop = nullptr) : window(window), backdrop(backdrop)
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

    std::optional<std::array<COLORREF, 3>> Read(LONG y) const
    {
        RECT bounds{};
        Win32(GetWindowRect(window, &bounds) != FALSE, "GetWindowRect");
        POINT left{bounds.left + 50, bounds.top + y}, middle{bounds.left + 150, bounds.top + y},
            right{bounds.left + 250, bounds.top + y};
        auto isOwned = [&](POINT point) {
            HWND root = GetAncestor(WindowFromPhysicalPoint(point), GA_ROOT);
            return root == window || (backdrop && root == backdrop);
        };
        if (!isOwned(left) || !isOwned(middle) || !isOwned(right))
            return std::nullopt;
        return std::array{ReadAt(left), ReadAt(middle), ReadAt(right)};
    }

    void Report(LONG y) const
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
        std::cerr << std::format("Owned host visible={}, topmost={}, left={}, middle={}, right={}\n",
            IsWindowVisible(window) != FALSE, (GetWindowLongW(window, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0,
            describe({bounds.left + 50, bounds.top + y}), describe({bounds.left + 150, bounds.top + y}),
            describe({bounds.left + 250, bounds.top + y}));
    }

private:
    COLORREF ReadAt(POINT point) const
    {
        Win32(BitBlt(dc, 0, 0, 1, 1, screen, point.x, point.y, SRCCOPY | CAPTUREBLT) != FALSE, "BitBlt");
        Win32(GdiFlush() != FALSE, "GdiFlush");
        auto value = *static_cast<const DWORD*>(pixels);
        return RGB((value >> 16) & 255, (value >> 8) & 255, value & 255);
    }

    HWND window, backdrop;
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

#ifndef SHARPITE_PNG_MASK
bool Dimmed(COLORREF observed, bool red)
{
    auto channel = red ? GetRValue(observed) : GetGValue(observed);
    auto other = red ? GetGValue(observed) : GetRValue(observed);
    return channel >= 32 && channel <= 223 && other <= 4 && GetBValue(observed) <= 4;
}
#endif

template<class Matches>
void ExpectPixels(const PixelSampler& sampler, const char* stage, Matches matches, LONG y = Height / 2)
{
    std::array<COLORREF, 3> sampled{};
    bool owned = false;
    try {
        WaitFor(stage, [&] {
            auto pixel = sampler.Read(y);
            if (!pixel) return false;
            owned = true;
            sampled = *pixel;
            return matches(sampled[0], sampled[1], sampled[2]);
        });
    } catch (const std::exception&) {
        if (owned)
            std::cerr << std::format("Last {} samples (COLORREF) {:06X}/{:06X}/{:06X}\n", stage, sampled[0], sampled[1], sampled[2]);
        else sampler.Report(y);
        throw;
    }
    std::cout << std::format("{} (COLORREF) {:06X}/{:06X}/{:06X}\n", stage, sampled[0], sampled[1], sampled[2]);
}

struct BrowserView {
    ComPtr<ICoreWebView2Environment> environment;
    ComPtr<ICoreWebView2CompositionController> composition;
    ComPtr<ICoreWebView2Controller> controller;
    ComPtr<ICoreWebView2> page;

    void Close() const
    {
        Check(composition->put_RootVisualTarget(nullptr), "DetachRootVisualTarget");
        Check(controller->Close(), "CloseController");
    }
};

BrowserView StartBrowser(HWND window, const wchar_t* profile, IUnknown* visual, bool loadColorPage = true)
{
    BrowserView browser;
    browser.environment = AwaitObject<ICoreWebView2Environment, ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler>(
        "CreateCoreWebView2EnvironmentWithOptions",
        [&](auto callback) { return CreateCoreWebView2EnvironmentWithOptions(nullptr, profile, nullptr, callback); });
    ComPtr<ICoreWebView2Environment3> environment3;
    Check(browser.environment.As(&environment3), "Query ICoreWebView2Environment3");
    browser.composition = AwaitObject<ICoreWebView2CompositionController,
        ICoreWebView2CreateCoreWebView2CompositionControllerCompletedHandler>(
        "CreateCoreWebView2CompositionController",
        [&](auto callback) { return environment3->CreateCoreWebView2CompositionController(window, callback); });
    Check(browser.composition.As(&browser.controller), "Query ICoreWebView2Controller");
    Check(browser.controller->put_Bounds({0, 0, Width, Height}), "SetBounds");
    Check(browser.composition->put_RootVisualTarget(visual), "SetRootVisualTarget");
    Check(browser.controller->put_IsVisible(TRUE), "SetVisible");
    Check(browser.controller->get_CoreWebView2(&browser.page), "GetCoreWebView2");
    if (loadColorPage)
        Check(browser.page->NavigateToString(L"<!doctype html><title>Owned composition test</title><style>html{background:#00ff00}</style>"),
            "NavigateToString");
    Win32(SetWindowPos(window, HWND_TOPMOST, 0, 0, 0, 0,
        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE) != FALSE, "Reestablish owned host z-order");
    return browser;
}

std::wstring ExecuteScript(ICoreWebView2* page, LPCWSTR script)
{
    struct Result {
        HRESULT error = E_PENDING;
        std::wstring json;
    };
    auto result = std::make_shared<Result>();
    Check(page->ExecuteScript(script,
        Callback<ICoreWebView2ExecuteScriptCompletedHandler>([result](HRESULT error, LPCWSTR json) -> HRESULT {
            if (json) result->json = json;
            result->error = error;
            return S_OK;
        }).Get()), "ExecuteScript");
    WaitFor("the fixture script result", [&] { return result->error != E_PENDING; });
    Check(result->error, "Read fixture script result");
    return result->json;
}

void SetRed(ICoreWebView2* page)
{
    ExecuteScript(page, L"document.documentElement.style.backgroundColor = '#ff0000'");
}

#ifndef SHARPITE_PNG_MASK
void VerifyCaptureDenial(const BrowserView& browser, const wchar_t* assets)
{
    constexpr wchar_t Host[] = L"sharpite-display-capture.example.test";
    constexpr wchar_t Page[] = L"https://sharpite-display-capture.example.test/index.html";
    struct FrameObservation {
        UINT32 id = 0;
        COREWEBVIEW2_FRAME_KIND kind = COREWEBVIEW2_FRAME_KIND_UNKNOWN;
        std::wstring name, source;
    };
    struct CaptureRequests {
        size_t count = 0;
        std::array<FrameObservation, 2> frames;
        std::string error;
    };
    auto requests = std::make_shared<CaptureRequests>();
    ComPtr<ICoreWebView2_27> capture;
    Check(browser.page.As(&capture), "Query WebView2 screen capture support");
    EventRegistrationToken token{};
    Check(capture->add_ScreenCaptureStarting(Callback<ICoreWebView2ScreenCaptureStartingEventHandler>(
        [requests](ICoreWebView2*, ICoreWebView2ScreenCaptureStartingEventArgs* args) -> HRESULT {
            auto canceled = args->put_Cancel(TRUE);
            if (FAILED(canceled)) return canceled;
            size_t index = requests->count++;
            if (index >= requests->frames.size()) return S_OK;

            try {
                auto& frame = requests->frames[index];
                ComPtr<ICoreWebView2FrameInfo> info;
                Check(args->get_OriginalSourceFrameInfo(&info), "Read requesting frame");
                if (!info) throw std::runtime_error("WebView2 returned no requesting frame");
                ComPtr<ICoreWebView2FrameInfo2> info2;
                Check(info.As(&info2), "Query requesting frame extensions");
                Check(info2->get_FrameId(&frame.id), "Read requesting frame ID");
                Check(info2->get_FrameKind(&frame.kind), "Read requesting frame kind");
                auto readText = [](auto read) {
                    LPWSTR raw = nullptr;
                    auto result = read(&raw);
                    std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> text(raw, CoTaskMemFree);
                    Check(result, "Read requesting frame text");
                    return std::wstring(text ? text.get() : L"");
                };
                frame.name = readText([&](LPWSTR* text) { return info->get_Name(text); });
                frame.source = readText([&](LPWSTR* text) { return info->get_Source(text); });
            } catch (const std::exception& exception) {
                requests->error = exception.what();
            }
            return S_OK;
        }).Get(), &token), "Register screen capture denial");
    auto expectedChildId = std::make_shared<UINT32>();
    EventRegistrationToken frameToken{};
    Check(capture->add_FrameCreated(Callback<ICoreWebView2FrameCreatedEventHandler>(
        [expectedChildId](ICoreWebView2*, ICoreWebView2FrameCreatedEventArgs* args) -> HRESULT {
            ComPtr<ICoreWebView2Frame> frame;
            auto result = args->get_Frame(&frame);
            if (FAILED(result)) return result;
            if (!frame) return E_UNEXPECTED;
            ComPtr<ICoreWebView2Frame5> frame5;
            result = frame.As(&frame5);
            return FAILED(result) ? result : frame5->get_FrameId(expectedChildId.get());
        }).Get(), &frameToken), "Observe the owned child frame ID");

    ComPtr<ICoreWebView2_3> localAssets;
    Check(browser.page.As(&localAssets), "Query virtual asset host support");
    Check(localAssets->SetVirtualHostNameToFolderMapping(Host, assets, COREWEBVIEW2_HOST_RESOURCE_ACCESS_KIND_DENY),
        "Map only the owned fixture documents");
    Check(browser.page->Navigate(Page), "Load the secure fixture document");
    WaitFor("secure fixture documents in both frames", [&] {
        return ExecuteScript(browser.page.Get(), L"window.captureReady && frames[0]?.captureReady") == L"true";
    });
    UINT32 expectedMainId{};
    Check(capture->get_FrameId(&expectedMainId), "Read the owned main frame ID");
    if (!expectedMainId || !*expectedChildId || expectedMainId == *expectedChildId)
        throw std::runtime_error("The fixture did not establish distinct live frame IDs");

    for (size_t index = 0; index < requests->frames.size(); ++index) {
        POINT point{Width / 2, static_cast<LONG>(Height * (index * 2 + 1) / 4)};
        auto hovered = index == 0 ? L"window.captureHover" : L"frames[0].captureHover";
        WaitFor("the fixture button's trusted pointer target", [&] {
            if (ExecuteScript(browser.page.Get(), hovered) == L"true") return true;
            Check(browser.composition->SendMouseInput(COREWEBVIEW2_MOUSE_EVENT_KIND_MOVE,
                COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE, 0, point), "Move inside the owned controller");
            return false;
        });
        Check(browser.composition->SendMouseInput(COREWEBVIEW2_MOUSE_EVENT_KIND_LEFT_BUTTON_DOWN,
            COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_LEFT_BUTTON, 0, point), "Press the fixture capture button");
        Check(browser.composition->SendMouseInput(COREWEBVIEW2_MOUSE_EVENT_KIND_LEFT_BUTTON_UP,
            COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS_NONE, 0, point), "Release the fixture capture button");
        auto stage = std::format(L"window.captureReports.length === {}", index + 1);
        try {
            WaitFor("the denied fixture request", [&] { return ExecuteScript(browser.page.Get(), stage.c_str()) == L"true"; });
        } catch (const std::exception&) {
            std::wcerr << L"Fixture state: " << ExecuteScript(browser.page.Get(),
                L"({ captureClicks, captureReports, width: innerWidth, height: innerHeight, devicePixelRatio })") << L'\n';
            std::cerr << std::format("Capture callbacks observed: {}\n", requests->count);
            throw;
        }
        auto expected = std::format(L"captureReports[{}].child === {} && captureReports[{}].secure && "
            L"captureReports[{}].result === 'NotAllowedError'", index, index == 1, index, index);
        if (ExecuteScript(browser.page.Get(), expected.c_str()) != L"true" || requests->count != index + 1) {
            std::wcerr << L"Fixture reports: " << ExecuteScript(browser.page.Get(), L"captureReports") << L'\n';
            throw std::runtime_error(std::format("Expected a denied request and one native callback, got {} callbacks", requests->count));
        }
        if (!requests->error.empty()) throw std::runtime_error(requests->error);
    }

    const auto& main = requests->frames[0];
    const auto& child = requests->frames[1];
    if (main.kind != COREWEBVIEW2_FRAME_KIND_MAIN_FRAME || main.source != Page || main.id != expectedMainId ||
        child.kind != COREWEBVIEW2_FRAME_KIND_IFRAME || child.source != std::wstring(Page) + L"?child" ||
        child.name != L"display-capture-child" || child.id != *expectedChildId) {
        for (const auto& frame : requests->frames)
            std::wcerr << std::format(L"Capture frame kind={}, id={}, name={}, source={}\n",
                static_cast<int>(frame.kind), frame.id, frame.name, frame.source);
        throw std::runtime_error("The capture permission callback did not identify both exact source frames");
    }

    Check(capture->remove_FrameCreated(frameToken), "Remove frame observer");
    Check(capture->remove_ScreenCaptureStarting(token), "Remove screen capture handler");
    std::cout << "PASS: canceled trusted main-frame and child-frame display capture requests with exact native frame identity\n";
}

void Probe(const wchar_t* profile, const wchar_t* captureAssets)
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
    auto browser = StartBrowser(fixture.window, profile, content.Get(), captureAssets == nullptr);
    Check(device->Commit(), "Commit baseline visual");
    if (captureAssets) {
        VerifyCaptureDenial(browser, captureAssets);
        browser.Close();
        return;
    }

    ExpectPixels(sampler, "baseline green", [](auto left, auto, auto right) {
        return Near(left, RGB(0, 255, 0)) && Near(right, RGB(0, 255, 0));
    });
    Check(effect->SetOpacity(0.5f), "SetOpacity");
    Check(root->SetClip(D2D_RECT_F{0, 0, Width / 2.0f, Height}), "SetClip");
    Check(device->Commit(), "Commit clip and opacity");
    ExpectPixels(sampler, "dim green and black clip", [](auto left, auto, auto right) {
        return Dimmed(left, false) && Near(right, RGB(0, 0, 0));
    });

    SetRed(browser.page.Get());
    ExpectPixels(sampler, "live dim red and black clip", [](auto left, auto, auto right) {
        return Dimmed(left, true) && Near(right, RGB(0, 0, 0));
    });

    Check(effect->SetOpacity(1.0f), "ClearOpacity");
    Check(root->SetClip(static_cast<IDCompositionClip*>(nullptr)), "ClearClip");
    Check(device->Commit(), "Commit restored visual");
    ExpectPixels(sampler, "restored full red", [](auto left, auto, auto right) {
        return Near(left, RGB(255, 0, 0)) && Near(right, RGB(255, 0, 0));
    });
    browser.Close();
    std::cout << "PASS: DirectComposition clip and opacity applied to live WebView2 DOM changes and restored\n";
}
#else
struct MaskImage {
    UINT width{}, height{};
    std::vector<BYTE> pixels;
};

MaskImage DecodeMask(std::span<BYTE> png)
{
    constexpr size_t MaxEncodedBytes = 16 * 1024 * 1024;
    constexpr UINT MaxDimension = 4096;
    if (png.empty() || png.size() > MaxEncodedBytes)
        throw std::runtime_error("The mask is empty or exceeds the PNG size limit");
    ComPtr<IWICImagingFactory> factory;
    Check(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory)), "Create WIC factory");
    ComPtr<IWICStream> stream;
    Check(factory->CreateStream(&stream), "Create PNG stream");
    Check(stream->InitializeFromMemory(png.data(), static_cast<DWORD>(png.size())), "Initialize PNG stream");
    ComPtr<IWICBitmapDecoder> decoder;
    Check(factory->CreateDecoder(GUID_ContainerFormatPng, nullptr, &decoder), "Create PNG decoder");
    Check(decoder->Initialize(stream.Get(), WICDecodeMetadataCacheOnLoad), "Initialize PNG decoder");
    ComPtr<IWICBitmapFrameDecode> frame;
    Check(decoder->GetFrame(0, &frame), "Get PNG frame");
    MaskImage image;
    Check(frame->GetSize(&image.width, &image.height), "Get PNG dimensions");
    if (image.width == 0 || image.height == 0 || image.width > MaxDimension || image.height > MaxDimension)
        throw std::runtime_error("The mask exceeds the PNG dimension limit");
    ComPtr<IWICFormatConverter> converter;
    Check(factory->CreateFormatConverter(&converter), "Create PNG format converter");
    Check(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppPBGRA, WICBitmapDitherTypeNone,
        nullptr, 0, WICBitmapPaletteTypeCustom), "Convert PNG to premultiplied BGRA");
    UINT stride = image.width * 4;
    UINT length = stride * image.height;
    image.pixels.resize(length);
    Check(converter->CopyPixels(nullptr, stride, length, image.pixels.data()), "Read PNG pixels");
    return image;
}

winrt::Windows::UI::Composition::CompositionGraphicsDevice CreateGraphicsDevice(
    const winrt::Windows::UI::Composition::Compositor& compositor)
{
    ComPtr<ID3D11Device> d3d;
    auto createDevice = [&](D3D_DRIVER_TYPE type) {
        return D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0,
            D3D11_SDK_VERSION, d3d.ReleaseAndGetAddressOf(), nullptr, nullptr);
    };
    if (FAILED(createDevice(D3D_DRIVER_TYPE_HARDWARE)))
        Check(createDevice(D3D_DRIVER_TYPE_WARP), "Create software D3D11 device");
    ComPtr<IDXGIDevice> dxgi;
    Check(d3d.As(&dxgi), "Query DXGI device");
    ComPtr<ID2D1Device> d2d;
    Check(D2D1CreateDevice(dxgi.Get(), nullptr, &d2d), "Create Direct2D device");
    winrt::Windows::UI::Composition::CompositionGraphicsDevice graphics{nullptr};
    Check(compositor.as<ABI::Windows::UI::Composition::ICompositorInterop>()->CreateGraphicsDevice(d2d.Get(),
        reinterpret_cast<ABI::Windows::UI::Composition::ICompositionGraphicsDevice**>(winrt::put_abi(graphics))),
        "Create composition graphics device");
    return graphics;
}

winrt::Windows::UI::Composition::CompositionDrawingSurface UploadMask(
    const winrt::Windows::UI::Composition::CompositionGraphicsDevice& graphics, const MaskImage& image)
{
    using winrt::Windows::Graphics::DirectX::DirectXAlphaMode;
    using winrt::Windows::Graphics::DirectX::DirectXPixelFormat;
    auto surface = graphics.CreateDrawingSurface({static_cast<float>(image.width), static_cast<float>(image.height)},
        DirectXPixelFormat::B8G8R8A8UIntNormalized, DirectXAlphaMode::Premultiplied);
    auto interop = surface.as<ABI::Windows::UI::Composition::ICompositionDrawingSurfaceInterop>();
    ComPtr<ID2D1DeviceContext> context;
    POINT offset{};
    Check(interop->BeginDraw(nullptr, IID_PPV_ARGS(&context), &offset), "Begin writing the mask surface");
    auto properties = D2D1::BitmapProperties(D2D1::PixelFormat(DXGI_FORMAT_B8G8R8A8_UNORM, D2D1_ALPHA_MODE_PREMULTIPLIED), 96, 96);
    ComPtr<ID2D1Bitmap> bitmap;
    auto result = context->CreateBitmap(D2D1::SizeU(image.width, image.height), image.pixels.data(), image.width * 4,
        properties, &bitmap);
    if (SUCCEEDED(result)) {
        context->SetUnitMode(D2D1_UNIT_MODE_PIXELS);
        context->SetPrimitiveBlend(D2D1_PRIMITIVE_BLEND_COPY);
        auto bounds = D2D1::RectF(static_cast<float>(offset.x), static_cast<float>(offset.y),
            static_cast<float>(offset.x) + static_cast<float>(image.width),
            static_cast<float>(offset.y) + static_cast<float>(image.height));
        context->DrawBitmap(bitmap.Get(), bounds, 1, D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR);
        result = context->Flush();
    }
    auto end = interop->EndDraw();
    Check(result, "Write PNG pixels to the mask surface");
    Check(end, "End writing the mask surface");
    return surface;
}

void ApplyMaskHitRegion(HWND window, const MaskImage& image)
{
    RECT bounds{};
    Win32(GetClientRect(window, &bounds) != FALSE, "Get mask bounds");
    auto scaledBoundary = [](UINT position, LONG extent, UINT sourceSize) {
        // Match nearest-neighbor sampling at the center of each destination pixel.
        return static_cast<LONG>((2LL * position * extent + sourceSize - 1) / (2LL * sourceSize));
    };
    using Region = std::unique_ptr<std::remove_pointer_t<HRGN>, decltype(&DeleteObject)>;
    Region region(CreateRectRgn(0, 0, 0, 0), DeleteObject);
    Win32(region != nullptr, "Create mask region");
    constexpr UINT MaxRectangles = 1024;
    UINT rectangles = 0;
    for (UINT y = 0; y < image.height; y++) {
        LONG top = scaledBoundary(y, bounds.bottom, image.height);
        LONG bottom = scaledBoundary(y + 1, bounds.bottom, image.height);
        if (top == bottom) continue;
        auto visible = [&](UINT x) { return image.pixels[(y * image.width + x) * 4 + 3] != 0; };
        for (UINT x = 0; x < image.width;) {
            if (!visible(x)) { x++; continue; }
            UINT start = x++;
            while (x < image.width && visible(x)) x++;
            LONG left = scaledBoundary(start, bounds.right, image.width);
            LONG right = scaledBoundary(x, bounds.right, image.width);
            if (left == right) continue;
            if (++rectangles > MaxRectangles) throw std::runtime_error("The mask exceeds the native hit region limit");
            Region run(CreateRectRgn(left, top, right, bottom), DeleteObject);
            Win32(run != nullptr, "Create mask region row");
            Win32(CombineRgn(region.get(), region.get(), run.get(), RGN_OR) != ERROR, "Combine mask region row");
        }
    }
    Win32(SetWindowRgn(window, region.get(), TRUE) != 0, "Apply mask region");
    region.release(); // Windows owns the region after a successful call.
}

void ExpectMaskHits(const FixtureWindow& fixture, bool shaped)
{
    RECT bounds{};
    Win32(GetWindowRect(fixture.window, &bounds) != FALSE, "Get fixture bounds");
    auto hits = [&](int x, int y, HWND expected) {
        POINT point{bounds.left + x, bounds.top + y};
        return GetAncestor(WindowFromPhysicalPoint(point), GA_ROOT) == expected;
    };
    WaitFor("the owned mask host and backdrop hit targets", [&] {
        HWND zeroAlpha = shaped ? fixture.backdrop : fixture.window;
        return hits(50, Height * 2 / 5, zeroAlpha) && hits(150, Height * 3 / 4, zeroAlpha) &&
            hits(150, Height * 2 / 5, fixture.window) && hits(250, Height * 3 / 4, fixture.window) &&
            hits(250, Height * 2 / 5, fixture.window) && hits(50, Height * 3 / 4, fixture.window);
    });
}

class MouseMessageRoute {
public:
    MouseMessageRoute(HWND window, ICoreWebView2CompositionController& controller) : window(window), controller(controller)
    {
        Win32(SetWindowSubclass(window, RouteMessage, SubclassId, reinterpret_cast<DWORD_PTR>(this)) != FALSE,
            "Attach host mouse router");
    }

    ~MouseMessageRoute() { RemoveWindowSubclass(window, RouteMessage, SubclassId); }

    void ExpectForwarded(UINT count) const
    {
        Check(firstFailure, "Forward native mouse message");
        if (forwarded != count) throw std::runtime_error("Unexpected number of forwarded host mouse messages");
    }

    static void ExpectDetached(HWND window)
    {
        DWORD_PTR context{};
        if (GetWindowSubclass(window, RouteMessage, SubclassId, &context))
            throw std::runtime_error("The host mouse router remained attached after teardown");
    }

private:
    static LRESULT CALLBACK RouteMessage(HWND window, UINT message, WPARAM wp, LPARAM lp, UINT_PTR, DWORD_PTR context)
    {
        if (message != WM_MOUSEMOVE && message != WM_LBUTTONDOWN && message != WM_LBUTTONUP &&
            message != WM_MOUSEWHEEL && message != WM_MOUSEHWHEEL && message != WM_MOUSELEAVE)
            return DefSubclassProc(window, message, wp, lp);

        auto& self = *reinterpret_cast<MouseMessageRoute*>(context);
        POINT point{GET_X_LPARAM(lp), GET_Y_LPARAM(lp)};
        UINT32 data = 0;
        if (message == WM_MOUSEWHEEL || message == WM_MOUSEHWHEEL) {
            if (!ScreenToClient(window, &point)) {
                self.firstFailure = E_FAIL;
                return 0;
            }
            data = static_cast<UINT32>(GET_WHEEL_DELTA_WPARAM(wp));
        }
        auto result = self.controller.SendMouseInput(static_cast<COREWEBVIEW2_MOUSE_EVENT_KIND>(message),
            static_cast<COREWEBVIEW2_MOUSE_EVENT_VIRTUAL_KEYS>(GET_KEYSTATE_WPARAM(wp)), data, point);
        if (FAILED(result) && SUCCEEDED(self.firstFailure)) self.firstFailure = result;
        self.forwarded++;
        return 0;
    }

    static constexpr UINT_PTR SubclassId = 1;
    HWND window;
    ICoreWebView2CompositionController& controller;
    HRESULT firstFailure = S_OK;
    UINT forwarded = 0;
};

void VerifyMaskedMouseInput(const FixtureWindow& fixture, const BrowserView& browser)
{
    const wchar_t* setup = LR"js(
        (() => {
            const button = document.createElement('button');
            button.type = 'button';
            button.textContent = 'Input probe';
            button.style.cssText = 'position:fixed;left:40%;top:8%;width:20%;height:28%';
            document.body.append(button);
            const events = [];
            for (const kind of ['pointermove', 'pointerdown', 'pointerup', 'click', 'wheel']) {
                document.addEventListener(kind, event => {
                    events.push({ kind, trusted: event.isTrusted, hit: event.target === button,
                        x: event.clientX, y: event.clientY, buttons: event.buttons, delta: event.deltaY });
                });
            }
            window.maskInputEvents = events;
            window.checkMaskInput = (x, y) => {
                const tolerance = devicePixelRatio;
                const inside = event => event.trusted && event.hit &&
                    Math.abs(event.x * devicePixelRatio - x) <= tolerance &&
                    Math.abs(event.y * devicePixelRatio - y) <= tolerance;
                const moves = events.filter(event => event.kind === 'pointermove');
                const stages = events.filter(event => event.kind !== 'pointermove');
                return moves.some(inside) && stages.every(inside) &&
                    stages.map(event => event.kind).join() === 'pointerdown,pointerup,click,wheel' &&
                    stages[0].buttons === 1 && stages[1].buttons === 0 && stages[3].delta > 0;
            };
            return document.elementFromPoint(innerWidth / 2, innerHeight * 0.22) === button;
        })()
    )js";
    if (ExecuteScript(browser.page.Get(), setup) != L"true")
        throw std::runtime_error("The DOM button did not occupy the controller-local click position");

    auto sendToHitTarget = [&](POINT client, HWND expected, bool wheel) {
        POINT screen = client;
        Win32(ClientToScreen(fixture.window, &screen) != FALSE, "Map fixture input point to the desktop");
        HWND target = WindowFromPhysicalPoint(screen);
        if (target != expected) throw std::runtime_error("The fixture input point did not hit its expected owned window");
        LPARAM local = MAKELPARAM(client.x, client.y);
        SendMessageW(target, WM_MOUSEMOVE, 0, local);
        SendMessageW(target, WM_LBUTTONDOWN, MK_LBUTTON, local);
        SendMessageW(target, WM_LBUTTONUP, 0, local);
        if (wheel)
            SendMessageW(target, WM_MOUSEWHEEL, MAKEWPARAM(0, -WHEEL_DELTA), MAKELPARAM(screen.x, screen.y));
    };

    POINT inside{Width / 2, 33};
    {
        MouseMessageRoute route(fixture.window, *browser.composition.Get());
        // Send only to the fixture's hit-tested HWNDs. The system pointer stays in place.
        sendToHitTarget({Width / 6, 33}, fixture.backdrop, false);
        route.ExpectForwarded(0);
        sendToHitTarget(inside, fixture.window, true);
        route.ExpectForwarded(4);
    }
    MouseMessageRoute::ExpectDetached(fixture.window);
    auto check = std::format(L"window.checkMaskInput({}, {})", inside.x, inside.y);
    try {
        WaitFor("the trusted DOM click and wheel at the masked host coordinates", [&] {
            return ExecuteScript(browser.page.Get(), check.c_str()) == L"true";
        });
    } catch (const std::exception&) {
        std::wcerr << L"Observed masked input: " << ExecuteScript(browser.page.Get(), L"window.maskInputEvents") << L'\n';
        throw;
    }
    std::cout << "PASS: the HWND router delivered one trusted click and a signed wheel event at the half-alpha DOM button\n";
}

void VerifyAutomationProvider(const BrowserView& browser)
{
    ComPtr<ICoreWebView2CompositionController2> composition2;
    Check(browser.composition.As(&composition2), "Query ICoreWebView2CompositionController2");
    ComPtr<IUnknown> unknown;
    Check(composition2->get_AutomationProvider(&unknown), "Get WebView automation provider");
    if (!unknown) throw std::runtime_error("WebView2 returned no automation provider");
    ComPtr<IRawElementProviderSimple> provider;
    Check(unknown.As(&provider), "Query IRawElementProviderSimple");
    ProviderOptions options{};
    Check(provider->get_ProviderOptions(&options), "Read UI Automation provider options");
    if ((options & (ProviderOptions_ServerSideProvider | ProviderOptions_ClientSideProvider)) == 0)
        throw std::runtime_error("The WebView automation provider returned no provider type");
    std::cout << std::format("PASS: masked WebView2 exposed IRawElementProviderSimple (0x{:X})\n",
        static_cast<unsigned>(options));
}

void ProbeMask(const wchar_t* profile)
{
    using namespace winrt::Windows::UI::Composition;
    using winrt::Windows::UI::Composition::Desktop::DesktopWindowTarget;
    using ABI::Windows::UI::Composition::Desktop::ICompositorDesktopInterop;
    FixtureWindow fixture(true);
    PixelSampler sampler(fixture.window, fixture.backdrop);
    Compositor compositor;
    DesktopWindowTarget target{nullptr};
    Check(compositor.as<ICompositorDesktopInterop>()->CreateDesktopWindowTarget(fixture.window, TRUE,
        reinterpret_cast<ABI::Windows::UI::Composition::Desktop::IDesktopWindowTarget**>(winrt::put_abi(target))),
        "CreateDesktopWindowTarget");
    auto root = compositor.CreateContainerVisual();
    target.Root(root);
    auto content = compositor.CreateContainerVisual();
    root.Children().InsertAtTop(content);
    auto browser = StartBrowser(fixture.window, profile, winrt::get_unknown(content));

    ExpectPixels(sampler, "baseline green", [](auto left, auto middle, auto right) {
        return Near(left, RGB(0, 255, 0)) && Near(middle, RGB(0, 255, 0)) && Near(right, RGB(0, 255, 0));
    });

    // Two rows use different RGB values and permute the same three alpha levels.
    BYTE png[] = {
        0x89,0x50,0x4e,0x47,0x0d,0x0a,0x1a,0x0a,0x00,0x00,0x00,0x0d,0x49,0x48,0x44,0x52,
        0x00,0x00,0x00,0x03,0x00,0x00,0x00,0x02,0x08,0x06,0x00,0x00,0x00,0x9d,0x74,0x66,
        0x1a,0x00,0x00,0x00,0x20,0x49,0x44,0x41,0x54,0x78,0xda,0x63,0xf8,0xcf,0xf0,0x9f,
        0x81,0xa1,0xe1,0x7f,0xc3,0xff,0x55,0x0c,0x60,0xe6,0x7f,0xe3,0xf2,0x99,0x0c,0xab,
        0x76,0x9f,0x69,0x00,0x00,0xa3,0xa3,0x0c,0x98,0xd2,0xd2,0x7b,0xa0,0x00,0x00,0x00,
        0x00,0x49,0x45,0x4e,0x44,0xae,0x42,0x60,0x82,
    };
    auto graphics = CreateGraphicsDevice(compositor);
    auto image = DecodeMask(png);
    auto maskSurface = UploadMask(graphics, image);
    auto maskBrush = compositor.CreateSurfaceBrush(maskSurface);
    maskBrush.Stretch(CompositionStretch::Fill);
    maskBrush.BitmapInterpolationMode(CompositionBitmapInterpolationMode::NearestNeighbor);
    auto contentSurface = compositor.CreateVisualSurface();
    contentSurface.SourceVisual(content);
    contentSurface.SourceSize({Width, Height});
    auto brush = compositor.CreateMaskBrush();
    brush.Source(compositor.CreateSurfaceBrush(contentSurface));
    brush.Mask(maskBrush);
    auto masked = compositor.CreateSpriteVisual();
    masked.Size({Width, Height});
    masked.Brush(brush);
    root.Children().Remove(content);
    root.Children().InsertAtTop(masked);
    ExpectPixels(sampler, "PNG top row alpha applied to the live green page", [](auto left, auto middle, auto right) {
        return Near(left, RGB(0, 0, 255)) && Near(middle, RGB(0, 128, 127)) && Near(right, RGB(0, 255, 0));
    }, Height * 2 / 5);
    ExpectPixels(sampler, "PNG bottom row alpha applied to the live green page", [](auto left, auto middle, auto right) {
        return Near(left, RGB(0, 255, 0)) && Near(middle, RGB(0, 0, 255)) && Near(right, RGB(0, 128, 127));
    }, Height * 3 / 4);
    ExpectMaskHits(fixture, false);
    ApplyMaskHitRegion(fixture.window, image);
    ExpectMaskHits(fixture, true);
    std::cout << "PASS: zero-alpha points hit the owned backdrop while translucent and opaque points hit the browser host\n";
    VerifyMaskedMouseInput(fixture, browser);
    VerifyAutomationProvider(browser);
    SetRed(browser.page.Get());
    ExpectPixels(sampler, "PNG top row alpha applied after a live DOM update", [](auto left, auto middle, auto right) {
        return Near(left, RGB(0, 0, 255)) && Near(middle, RGB(128, 0, 127)) && Near(right, RGB(255, 0, 0));
    }, Height * 2 / 5);
    ExpectPixels(sampler, "PNG bottom row alpha applied after a live DOM update", [](auto left, auto middle, auto right) {
        return Near(left, RGB(255, 0, 0)) && Near(middle, RGB(0, 0, 255)) && Near(right, RGB(128, 0, 127));
    }, Height * 3 / 4);

    Check(browser.controller->put_IsVisible(FALSE), "Hide masked controller");
    ExpectPixels(sampler, "hidden masked controller exposes the backdrop", [](auto left, auto middle, auto right) {
        return Near(left, RGB(0, 0, 255)) && Near(middle, RGB(0, 0, 255)) && Near(right, RGB(0, 0, 255));
    }, Height * 2 / 5);
    Check(browser.controller->put_IsVisible(TRUE), "Show masked controller");
    ExpectPixels(sampler, "reshown controller restores its mask", [](auto left, auto middle, auto right) {
        return Near(left, RGB(0, 0, 255)) && Near(middle, RGB(128, 0, 127)) && Near(right, RGB(255, 0, 0));
    }, Height * 2 / 5);

    root.Children().Remove(masked);
    root.Children().InsertAtTop(content);
    Win32(SetWindowRgn(fixture.window, nullptr, TRUE) != 0, "Clear mask region");
    ExpectMaskHits(fixture, false);
    ExpectPixels(sampler, "unmasked red page", [](auto left, auto middle, auto right) {
        return Near(left, RGB(255, 0, 0)) && Near(middle, RGB(255, 0, 0)) && Near(right, RGB(255, 0, 0));
    });
    browser.Close();
}

void Probe(const wchar_t* profile)
{
    using winrt::Windows::System::DispatcherQueueController;
    DispatcherQueueOptions options{sizeof(options), DQTYPE_THREAD_CURRENT, DQTAT_COM_NONE};
    DispatcherQueueController queue{nullptr};
    Check(CreateDispatcherQueueController(options,
        reinterpret_cast<ABI::Windows::System::IDispatcherQueueController**>(winrt::put_abi(queue))),
        "CreateDispatcherQueueController");
    ProbeMask(profile);
    auto shutdown = queue.ShutdownQueueAsync();
    WaitFor("the fixture composition queue to shut down", [&] {
        return shutdown.Status() == winrt::Windows::Foundation::AsyncStatus::Completed;
    });
    std::cout << "PASS: decoded PNG alpha masked live WebView2 visual pixels and clearing the mask restored the page\n";
}
#endif
}

int wmain(int argc, wchar_t** argv)
{
#ifdef SHARPITE_PNG_MASK
    const bool validArguments = argc == 2;
#else
    const bool validArguments = argc == 2 || argc == 3;
#endif
    if (!validArguments) {
        std::cerr << "Pass an isolated WebView2 profile directory.\n";
        return 2;
    }
#ifdef SHARPITE_PNG_MASK
    HRESULT initialized = RoInitialize(RO_INIT_SINGLETHREADED);
#else
    HRESULT initialized = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
#endif
    if (FAILED(initialized)) return 2;
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    int status = 0;
    try {
#ifdef SHARPITE_PNG_MASK
        Probe(argv[1]);
#else
        Probe(argv[1], argc == 3 ? argv[2] : nullptr);
#endif
    }
    catch (const std::exception& exception) {
        std::cerr << exception.what() << '\n';
        status = 1;
    }
#ifdef SHARPITE_PNG_MASK
    catch (const winrt::hresult_error& exception) {
        std::wcerr << L"Windows Composition failed: " << exception.message().c_str() << L'\n';
        status = 1;
    }
    RoUninitialize();
#else
    CoUninitialize();
#endif
    return status;
}
