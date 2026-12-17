#pragma once

#include <cstdint>
#include <cstdio>
#include <mutex>
#include <string>

// Wire format shared with ChromiumHost.cs. Only the browser process has access
// to this channel. Renderers talk to their owning CefClient via CEF IPC.
namespace wire {
enum Kind : int32_t {
  Ready = 3, Message = 4, Committed = 11, Failed = 12, Provisional = 13, Lost = 19,
  Open = 100, Asset = 101, Resize, Close, Send, Reload, Zoom, Back, Forward,
  Print, Inspect, Clear, History, Fatal, Finalizing
};

struct Frame {
  int32_t kind, window, number;
  std::string text, data;
};

inline bool ValidLengths(int32_t first, int32_t second) {
  return first >= 0 && first <= 4 * 1024 * 1024 &&
         second >= 0 && second <= 64 * 1024 * 1024;
}

inline bool ReadFrame(Frame& frame) {
  int32_t header[5];
  if (fread(header, sizeof(header), 1, stdin) != 1 ||
      !ValidLengths(header[3], header[4])) return false;
  frame.kind = header[0];
  frame.window = header[1];
  frame.number = header[2];
  frame.text.resize(header[3]);
  frame.data.resize(header[4]);
  return fread(frame.text.data(), 1, frame.text.size(), stdin) == frame.text.size() &&
         fread(frame.data.data(), 1, frame.data.size(), stdin) == frame.data.size();
}

inline void Emit(Kind kind, int window, const std::string& text = {},
                 const std::string& data = {}, int number = 0) {
  if (text.size() > 4194304 || data.size() > 67108864) return;
  static std::mutex writer;
  std::lock_guard lock(writer);
  const int32_t header[] = {kind, window, number, static_cast<int32_t>(text.size()),
                           static_cast<int32_t>(data.size())};
  fwrite(header, sizeof(header), 1, stdout);
  fwrite(text.data(), 1, text.size(), stdout);
  fwrite(data.data(), 1, data.size(), stdout);
  fflush(stdout);
}
}  // namespace wire
