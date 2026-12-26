#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#if defined(_M_IX86)
// MSI looks up custom actions by their undecorated names; x86 stdcall exports
// otherwise include the argument-byte suffix.
#pragma comment(linker, "/EXPORT:CheckWebView2Minimum=_CheckWebView2Minimum@4")
#pragma comment(linker, "/EXPORT:VerifyWebView2Minimum=_VerifyWebView2Minimum@4")
#endif
#include <msiquery.h>
#include <array>
#include <cstdint>
#include <string_view>

namespace {
  using version = std::array<std::uint16_t, 4>;
  constexpr auto registry_key =
      L"Software\\Microsoft\\EdgeUpdate\\Clients\\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

  constexpr bool parse_version(std::wstring_view text, version &result) {
    std::size_t next = 0;
    bool positive = false;
    for (std::size_t component = 0; component < result.size(); ++component) {
      const auto start = next;
      std::uint32_t number = 0;
      while (next < text.size() && text[next] >= L'0' && text[next] <= L'9') {
        number = number * 10 + static_cast<std::uint32_t>(text[next++] - L'0');
        if (number > UINT16_MAX) return false;
      }
      if (next == start) return false;
      result[component] = static_cast<std::uint16_t>(number);
      positive = positive || number != 0;
      if (component + 1 == result.size()) return positive && next == text.size();
      if (next == text.size() || text[next++] != L'.') return false;
    }
    return false;
  }

  constexpr bool at_least(std::wstring_view text, const version &floor) {
    version installed{};
    if (!parse_version(text, installed)) return false;
    for (std::size_t i = 0; i < installed.size(); ++i)
      if (installed[i] != floor[i]) return installed[i] > floor[i];
    return true;
  }

  static_assert(at_least(L"100.0.10.2", {99, 99, 99, 99}));
  static_assert(at_least(L"100.00.010.002", {100, 0, 10, 2}));
  static_assert(!at_least(L"99.0.9999.99", {100, 0, 0, 0}));
  static_assert(!at_least(L"100.0.9.100", {100, 0, 10, 0}));
  static_assert(!at_least(L"120.1.2.preview", {99, 0, 0, 0}));
  static_assert(!at_least(L"65536.0.0.0", {1, 0, 0, 0}));
  static_assert(!at_least(L"120.1.2", {1, 0, 0, 0}));
  static_assert(!at_least(L"0.0.0.0", {0, 0, 0, 0}));

  bool meets_registration(HKEY root, DWORD view, const version &minimum) {
    wchar_t value[64]{};
    DWORD size = sizeof(value);
    const auto flags = RRF_RT_REG_SZ | RRF_NOEXPAND | RRF_ZEROONFAILURE | view;
    return RegGetValueW(root, registry_key, L"pv", flags, nullptr, value, &size) == ERROR_SUCCESS &&
           at_least(value, minimum);
  }

  bool meets_requirement(std::wstring_view scope, const version &minimum) {
    return meets_registration(HKEY_LOCAL_MACHINE, RRF_SUBKEY_WOW6432KEY, minimum) ||
           (scope == L"user" && meets_registration(HKEY_CURRENT_USER, 0, minimum));
  }

  bool valid_scope(std::wstring_view scope) { return scope == L"machine" || scope == L"user"; }

  template<DWORD N>
  bool read_property(MSIHANDLE session, const wchar_t *property, wchar_t (&value)[N]) {
    DWORD capacity = N;
    return MsiGetPropertyW(session, property, value, &capacity) == ERROR_SUCCESS;
  }

  UINT below_minimum(MSIHANDLE session) {
    const auto message = MsiCreateRecord(1);
    if (message) {
      MsiRecordSetStringW(message, 0, L"[1]");
      MsiRecordSetStringW(message, 1, L"The required Microsoft Edge WebView2 Runtime version is still missing after setup. "
                                      L"Install or update the Runtime, then retry this application setup.");
      MsiProcessMessage(session, INSTALLMESSAGE_ERROR, message);
      MsiCloseHandle(message);
    }
    return ERROR_INSTALL_FAILURE;
  }
}

extern "C" __declspec(dllexport) UINT __stdcall CheckWebView2Minimum(MSIHANDLE session) {
  wchar_t scope[8]{};
  wchar_t minimum_text[24]{};
  version minimum{};
  if (!read_property(session, L"SharpiteWebView2Scope", scope) || !valid_scope(scope) ||
      !read_property(session, L"SharpiteWebView2Minimum", minimum_text) || !parse_version(minimum_text, minimum))
    return ERROR_INSTALL_FAILURE;
  const wchar_t *ready = meets_requirement(scope, minimum) ? L"1" : nullptr;
  return MsiSetPropertyW(session, L"SharpiteWebView2Ready", ready) == ERROR_SUCCESS
      ? ERROR_SUCCESS : ERROR_INSTALL_FAILURE;
}

extern "C" __declspec(dllexport) UINT __stdcall VerifyWebView2Minimum(MSIHANDLE session) {
  wchar_t raw[32]{};
  if (!read_property(session, L"CustomActionData", raw)) return ERROR_INSTALL_FAILURE;
  const std::wstring_view data(raw);
  const auto separator = data.find(L'|');
  if (separator == std::wstring_view::npos) return ERROR_INSTALL_FAILURE;
  const auto scope = data.substr(0, separator);
  version minimum{};
  if (!valid_scope(scope) || !parse_version(data.substr(separator + 1), minimum)) return ERROR_INSTALL_FAILURE;
  return meets_requirement(scope, minimum) ? ERROR_SUCCESS : below_minimum(session);
}
