#include "include/cef_app.h"

#include <cstdio>
#include <fcntl.h>
#include <string>

int RunBrowser(const CefMainArgs& args, void* sandbox_info, const std::string& directory);

#if defined(OS_WIN)
#include "include/cef_sandbox_win.h"
#include <io.h>

// CEF's bootstrap calls this for both the browser and its sandboxed children.
CEF_BOOTSTRAP_EXPORT int RunWinMain(HINSTANCE instance, LPWSTR, int, void* sandbox_info,
                                    cef_version_info_t*) {
  if (!sandbox_info) return 1;

  // Only the browser owns the host pipes. Child processes may have no streams.
  for (auto* stream : {stdin, stdout}) {
    int descriptor = _fileno(stream);
    if (descriptor < 0) continue;
    auto handle = reinterpret_cast<HANDLE>(_get_osfhandle(descriptor));
    if (GetFileType(handle) == FILE_TYPE_PIPE &&
        !SetHandleInformation(handle, HANDLE_FLAG_INHERIT, 0)) return 1;
    if (_setmode(descriptor, _O_BINARY) == -1) return 1;
  }

  wchar_t path[32768];
  DWORD length = GetModuleFileNameW(nullptr, path, ARRAYSIZE(path));
  if (!length || length == ARRAYSIZE(path)) return 1;
  std::wstring directory(path, length);
  const auto separator = directory.find_last_of(L"\\/");
  if (separator == std::wstring::npos) return 1;
  directory.resize(separator == 2 ? 3 : separator);
  return RunBrowser(CefMainArgs(instance), sandbox_info, CefString(directory).ToString());
}
#else
#include <cerrno>
#include <limits.h>
#include <unistd.h>

static std::string ExecutableDirectory() {
  char path[PATH_MAX];
  auto length = readlink("/proc/self/exe", path, sizeof(path));
  if (length <= 0 || static_cast<size_t>(length) == sizeof(path)) return {};
  std::string directory(path, length);
  const auto separator = directory.find_last_of('/');
  if (separator == std::string::npos) return {};
  directory.resize(separator == 0 ? 1 : separator);
  return directory;
}

// Linux resets its stack canary in forked renderers inside CefExecuteProcess.
// Only annotate frames that remain on the stack across that call.
NO_STACK_PROTECTOR int main(int argc, char** argv) {
  // Chromium launches its zygote and GPU processes by executing this helper.
  for (int descriptor : {STDIN_FILENO, STDOUT_FILENO}) {
    if (fcntl(descriptor, F_SETFD, FD_CLOEXEC) == -1 && errno != EBADF) return 1;
  }

  auto directory = ExecutableDirectory();
  if (directory.empty()) return 1;
  return RunBrowser(CefMainArgs(argc, argv), nullptr, directory);
}
#endif
