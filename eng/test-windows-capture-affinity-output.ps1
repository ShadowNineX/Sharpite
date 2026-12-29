#Requires -Version 7.3
param(
    [ValidateSet('x64', 'x86', 'arm64')] [string] $Architecture,
    [string] $OutputDirectory,
    [switch] $BuildOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$IsWindows -or !(Get-Command cl.exe -CommandType Application -ErrorAction Ignore) -or
    !$env:WindowsSdkDir -or !$env:WindowsSDKVersion -or !$env:VSCMD_ARG_TGT_ARCH) {
    throw 'Use an MSVC developer PowerShell with a Windows SDK that includes C++/WinRT.'
}
if (!$Architecture) { $Architecture = $env:VSCMD_ARG_TGT_ARCH }
if ($Architecture -cne $env:VSCMD_ARG_TGT_ARCH) {
    throw "Select the $Architecture target in your MSVC developer PowerShell."
}
if (!$OutputDirectory) { $OutputDirectory = Join-Path $PSScriptRoot '../artifacts' }
$fixture = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) "capture-output-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$source = Join-Path $fixture 'CaptureAffinityOutput.cpp'
$exe = Join-Path $fixture 'CaptureAffinityOutput.exe'
$headers = Join-Path $env:WindowsSdkDir "Include/$($env:WindowsSDKVersion.TrimEnd('\'))/cppwinrt"
if (!(Test-Path -LiteralPath (Join-Path $headers 'winrt/Windows.Graphics.Capture.h') -PathType Leaf)) {
    throw 'Windows.Graphics.Capture C++/WinRT headers are missing.'
}

Set-Content -LiteralPath $source -Encoding utf8 @'
#include <windows.h>
#include <dwmapi.h>
#include <d3d11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <winrt/Windows.Foundation.Metadata.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <chrono>
#include <cstdio>
#include <stdexcept>

namespace capture = winrt::Windows::Graphics::Capture;
namespace graphics = winrt::Windows::Graphics::DirectX;
namespace metadata = winrt::Windows::Foundation::Metadata;
using ::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess;
using namespace std::chrono_literals;

#if defined(_M_IX86)
constexpr char architecture[] = "x86";
#elif defined(_M_X64)
constexpr char architecture[] = "x64";
#elif defined(_M_ARM64)
constexpr char architecture[] = "arm64";
#endif

constexpr COLORREF left_color = RGB(237, 29, 181);
constexpr COLORREF right_color = RGB(21, 211, 79);

void require(bool condition, char const* message)
{
    if (!condition) throw std::runtime_error(message);
}

struct TestWindow
{
    HWND handle{};

    static LRESULT CALLBACK procedure(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
    {
        if (message == WM_NCCREATE)
        {
            auto create = reinterpret_cast<CREATESTRUCTW*>(lparam);
            SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create->lpCreateParams));
        }
        if (message == WM_PAINT)
        {
            PAINTSTRUCT paint{};
            HDC dc = BeginPaint(window, &paint);
            RECT area{};
            GetClientRect(window, &area);
            auto left = area;
            left.right /= 2;
            area.left = left.right;
            HBRUSH left_brush = CreateSolidBrush(left_color), right_brush = CreateSolidBrush(right_color);
            FillRect(dc, &left, left_brush);
            FillRect(dc, &area, right_brush);
            DeleteObject(left_brush);
            DeleteObject(right_brush);
            EndPaint(window, &paint);
            return 0;
        }
        return DefWindowProcW(window, message, wparam, lparam);
    }

    bool owns_handle() const
    {
        DWORD process = 0;
        return handle && GetWindowThreadProcessId(handle, &process) == GetCurrentThreadId()
            && process == GetCurrentProcessId()
            && GetWindowLongPtrW(handle, GWLP_USERDATA) == reinterpret_cast<LONG_PTR>(this);
    }

    void show()
    {
        WNDCLASSW fixture_class{};
        fixture_class.lpfnWndProc = procedure;
        fixture_class.hInstance = GetModuleHandleW(nullptr);
        fixture_class.lpszClassName = L"SharpiteCaptureAffinityFixture";
        winrt::check_bool(RegisterClassW(&fixture_class) != 0);
        handle = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, fixture_class.lpszClassName,
            L"Sharpite capture-affinity test pattern", WS_POPUP, 24, 24, 160, 112,
            nullptr, nullptr, fixture_class.hInstance, this);
        require(owns_handle(), "The fixture did not create its own top-level HWND.");
        ShowWindow(handle, SW_SHOWNOACTIVATE);
        repaint();
    }

    void repaint() const
    {
        require(owns_handle(), "The fixture HWND no longer belongs to this process and thread.");
        MSG message{};
        while (PeekMessageW(&message, handle, 0, 0, PM_REMOVE)) DispatchMessageW(&message);
        require(owns_handle(), "The fixture HWND closed during capture.");
        InvalidateRect(handle, nullptr, FALSE);
        UpdateWindow(handle);
    }

    void check_affinity(DWORD expected) const
    {
        require(owns_handle(), "Capture affinity target ownership changed.");
        DWORD actual{};
        winrt::check_bool(GetWindowDisplayAffinity(handle, &actual));
        require(actual == expected, "The fixture HWND had unexpected native affinity.");
    }

    void set_affinity(DWORD value) const
    {
        require(owns_handle(), "Capture affinity target ownership changed.");
        winrt::check_bool(SetWindowDisplayAffinity(handle, value));
        check_affinity(value);
        repaint();
        winrt::check_hresult(DwmFlush());
    }

    ~TestWindow()
    {
        if (!owns_handle()) return;
        SetWindowDisplayAffinity(handle, WDA_NONE);
        DestroyWindow(handle);
    }
};

struct Device
{
    winrt::com_ptr<ID3D11Device> native;
    winrt::com_ptr<ID3D11DeviceContext> context;
    graphics::Direct3D11::IDirect3DDevice graphics_device{nullptr};

    Device()
    {
        auto create = [&](D3D_DRIVER_TYPE type)
        {
            return D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr,
                0, D3D11_SDK_VERSION, native.put(), nullptr, context.put());
        };
        auto status = create(D3D_DRIVER_TYPE_HARDWARE);
        if (FAILED(status)) status = create(D3D_DRIVER_TYPE_WARP);
        winrt::check_hresult(status);
        winrt::com_ptr<::IInspectable> value;
        winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(native.as<IDXGIDevice>().get(), value.put()));
        graphics_device = value.as<graphics::Direct3D11::IDirect3DDevice>();
    }
};

enum class Pixels { fixture, blank, unexpected };
enum class CaptureStatus { fixture, blank, no_frame, access_denied, unexpected };

bool channel_matches(unsigned char actual, BYTE expected)
{
    int difference = static_cast<int>(actual) - expected;
    return difference >= -8 && difference <= 8;
}

Pixels sample(Device const& device, capture::Direct3D11CaptureFrame const& frame)
{
    auto content = frame.ContentSize();
    require(content.Width >= 32 && content.Height >= 32 && content.Width <= 320 && content.Height <= 224,
        "Unexpected fixture capture dimensions.");
    winrt::com_ptr<ID3D11Texture2D> texture;
    auto surface = frame.Surface().as<IDirect3DDxgiInterfaceAccess>();
    winrt::check_hresult(surface->GetInterface(__uuidof(ID3D11Texture2D), texture.put_void()));
    D3D11_TEXTURE2D_DESC description{};
    texture->GetDesc(&description);
    require(description.Width >= static_cast<UINT>(content.Width)
        && description.Height >= static_cast<UINT>(content.Height)
        && description.Width <= 320 && description.Height <= 224
        && description.Format == DXGI_FORMAT_B8G8R8A8_UNORM && description.SampleDesc.Count == 1,
        "Unexpected fixture capture texture.");
    description.Usage = D3D11_USAGE_STAGING;
    description.BindFlags = 0;
    description.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    description.MiscFlags = 0;
    winrt::com_ptr<ID3D11Texture2D> staging;
    winrt::check_hresult(device.native->CreateTexture2D(&description, nullptr, staging.put()));
    device.context->CopyResource(staging.get(), texture.get());
    D3D11_MAPPED_SUBRESOURCE mapped{};
    winrt::check_hresult(device.context->Map(staging.get(), 0, D3D11_MAP_READ, 0, &mapped));
    bool pattern = true, blank = true;
    for (int row : {1, 2, 3})
    {
        auto data = static_cast<unsigned char const*>(mapped.pData) + mapped.RowPitch * (content.Height * row / 4);
        for (int column : {1, 2, 6, 7})
        {
            auto pixel = data + 4 * (content.Width * column / 8);
            auto intended = column < 4 ? left_color : right_color;
            pattern &= channel_matches(pixel[0], GetBValue(intended)) && channel_matches(pixel[1], GetGValue(intended))
                && channel_matches(pixel[2], GetRValue(intended));
            blank &= pixel[0] <= 8 && pixel[1] <= 8 && pixel[2] <= 8;
        }
    }
    device.context->Unmap(staging.get(), 0);
    return pattern ? Pixels::fixture : blank ? Pixels::blank : Pixels::unexpected;
}

struct Session
{
    capture::Direct3D11CaptureFramePool pool{nullptr};
    capture::GraphicsCaptureSession session{nullptr};

    ~Session()
    {
        try { if (session) session.Close(); } catch (...) {}
        try { if (pool) pool.Close(); } catch (...) {}
    }
};

CaptureStatus inspect(TestWindow const& window, Device const& device, DWORD affinity)
{
    window.check_affinity(affinity);
    auto factory = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
    capture::GraphicsCaptureItem item{nullptr};
    HRESULT status = factory->CreateForWindow(window.handle, winrt::guid_of<capture::GraphicsCaptureItem>(),
        winrt::put_abi(item));
    if (status == E_ACCESSDENIED) return CaptureStatus::access_denied;
    winrt::check_hresult(status);
    if (auto window_item = item.try_as<IWindowGraphicsCaptureItemInterop>())
    {
        HWND target{};
        winrt::check_hresult(window_item->GetWindow(&target));
        require(target == window.handle, "The capture item did not refer to the fixture HWND.");
    }
    auto size = item.Size();
    require(size.Width >= 32 && size.Height >= 32 && size.Width <= 320 && size.Height <= 224,
        "The capture item did not have fixture-sized bounds.");

    Session active{};
    active.pool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
        device.graphics_device, graphics::DirectXPixelFormat::B8G8R8A8UIntNormalized, 1, size);
    try { active.session = active.pool.CreateCaptureSession(item); }
    catch (winrt::hresult_error const& error) { if (error.code() == E_ACCESSDENIED) return CaptureStatus::access_denied; throw; }
    active.session.IsCursorCaptureEnabled(false);
    if (metadata::ApiInformation::IsPropertyPresent(L"Windows.Graphics.Capture.GraphicsCaptureSession", L"IncludeSecondaryWindows"))
        active.session.IncludeSecondaryWindows(false);
    try { active.session.StartCapture(); }
    catch (winrt::hresult_error const& error) { if (error.code() == E_ACCESSDENIED) return CaptureStatus::access_denied; throw; }

    auto deadline = std::chrono::steady_clock::now() + 2s;
    auto result = CaptureStatus::no_frame;
    while (std::chrono::steady_clock::now() < deadline)
    {
        window.repaint();
        if (auto frame = active.pool.TryGetNextFrame())
        {
            window.check_affinity(affinity);
            auto pixels = sample(device, frame);
            if (pixels == Pixels::fixture) return CaptureStatus::fixture;
            if (pixels == Pixels::unexpected) return CaptureStatus::unexpected;
            result = CaptureStatus::blank;
        }
        Sleep(25);
    }
    window.check_affinity(affinity);
    return result;
}

int main()
{
    try
    {
        winrt::init_apartment(winrt::apartment_type::multi_threaded);
        require(capture::GraphicsCaptureSession::IsSupported(), "Windows Graphics Capture is unavailable.");
        Device device;
        TestWindow window;
        window.show();
        require(inspect(window, device, WDA_NONE) == CaptureStatus::fixture,
            "Unprotected capture did not show the synthetic fixture pattern.");
        std::puts("Before protection: expected synthetic pixels in one HWND.");
        window.set_affinity(WDA_EXCLUDEFROMCAPTURE);
        auto protected_result = inspect(window, device, WDA_EXCLUDEFROMCAPTURE);
        window.check_affinity(WDA_EXCLUDEFROMCAPTURE);
        window.set_affinity(WDA_NONE);
        require(protected_result == CaptureStatus::blank || protected_result == CaptureStatus::no_frame
            || protected_result == CaptureStatus::access_denied, "Protected capture returned unexpected pixels or the fixture pattern.");
        std::printf("During protection: %s.\n", protected_result == CaptureStatus::blank ? "blank samples"
            : protected_result == CaptureStatus::no_frame ? "no frame in two seconds" : "access denied");
        require(inspect(window, device, WDA_NONE) == CaptureStatus::fixture,
            "Restored capture did not show the synthetic fixture pattern.");
        window.check_affinity(WDA_NONE);
        std::printf("PASS: %s single-HWND Windows Graphics Capture before, during and after exclusion.\n", architecture);
        return 0;
    }
    catch (winrt::hresult_error const& error)
    {
        std::fprintf(stderr, "Capture fixture HRESULT 0x%08lx.\n", static_cast<unsigned long>(error.code().value));
    }
    catch (std::exception const& error) { std::fprintf(stderr, "%s\n", error.what()); }
    return 1;
}
'@

$object = Join-Path $fixture 'CaptureAffinityOutput.obj'
cl.exe /nologo /std:c++20 /EHsc /W4 /WX /DNOMINMAX "/I$headers" "/Fo$object" "/Fe$exe" $source /link user32.lib gdi32.lib dwmapi.lib d3d11.lib windowsapp.lib
if ($BuildOnly) { $exe; return }
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = $fixture
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$process = [Diagnostics.Process]::Start($start)
try {
    $standardOutput = $process.StandardOutput.ReadToEndAsync()
    $standardError = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit(20000)) {
        $process.Kill()
        $process.WaitForExit()
        throw 'The single-window capture fixture exceeded its 20-second limit.'
    }
    $output = $standardOutput.GetAwaiter().GetResult().TrimEnd()
    $errors = $standardError.GetAwaiter().GetResult().TrimEnd()
    if ($output) { Write-Output $output }
    if ($errors) { Write-Warning $errors }
    if ($process.ExitCode) { throw "The single-window capture fixture exited with code $($process.ExitCode)." }
} finally {
    $process.Dispose()
}
