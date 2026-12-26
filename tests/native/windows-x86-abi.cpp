#include "../../native/include/sharpite.hpp"
#include <windows.h>
#include <shellapi.h>
#include <cstddef>
#include <cstdio>

static_assert(sizeof(void*) == 4);
static_assert(sizeof(NOTIFYICONDATAW) == 956);
static_assert(sizeof(NOTIFYICONIDENTIFIER) == 28);
static_assert(offsetof(sp_asset_stream, ctx) == 0);
static_assert(offsetof(sp_asset_stream, length) == 8);
static_assert(offsetof(sp_asset_stream, read) == 16);
static_assert(offsetof(sp_asset_stream, close) == 20);
static_assert(offsetof(sp_asset_stream, cancel) == 24);
static_assert(sizeof(sp_asset_stream) == 32);

static int closed;
static void close_stream(void* ctx) { if (ctx == &closed) ++closed; }
static int event(int, int, const char*, const char*) { return 0; }
static void asset(int, const char*, const char*, const char*, const char*, void*, sp_asset_reply_fn) {}
static int upload(int, const char*, void*, sp_read_body_fn) { return 0; }

int wmain(int argc, wchar_t** argv) {
  if (argc != 3) return 2;
  HMODULE native = LoadLibraryW(argv[1]);
  HMODULE msi = LoadLibraryW(argv[2]);
  if (!native || !msi) return 3;
  auto version = reinterpret_cast<int (*)()>(GetProcAddress(native, "sp_abi_version"));
  auto init = reinterpret_cast<int (*)(sp_event_fn, sp_asset_fn, sp_upload_fn)>(GetProcAddress(native, "sp_init"));
  auto complete = reinterpret_cast<void (*)(int, int, int, const char*, const char*, const void*, int, const sp_asset_stream*)>(
      GetProcAddress(native, "sp_asset_complete"));
  if (!version || !init || !complete || version() != SP_ABI_VERSION ||
      !GetProcAddress(msi, "CheckWebView2Minimum") || !GetProcAddress(msi, "VerifyWebView2Minimum")) return 4;
  if (!init(event, asset, upload)) return 5;
  sp_asset_stream stream{};
  stream.ctx = &closed;
  stream.close = close_stream;
  for (int i = 0; i < 1000; ++i) complete(123, 123, 200, "", "", nullptr, 0, &stream);
  if (closed != 1000) return 6;
  FreeLibrary(msi);
  FreeLibrary(native);
  std::puts("PASS: x86 native exports, stream layout and cdecl callbacks");
  return 0;
}
