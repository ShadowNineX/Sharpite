#pragma once

#include <condition_variable>
#include <cstdint>
#include <deque>
#include <thread>
#include <cstdio>
#include <mutex>
#include <string>

// Wire format shared with ChromiumHost.cs. Only the browser process has access
// to this channel. Renderers talk to their owning CefClient via CEF IPC.
namespace wire {
enum Kind : int32_t {
  Ready = 3, Message = 4, Committed = 11, Failed = 12, Provisional = 13, Lost = 19,
  Open = 100, Asset = 101, Resize, Close, Send, Reload, Zoom, Back, Forward,
  Print, Inspect, Clear, History, Fatal, Finalizing, Paint, Input, Cursor, Upload, FileAsset,
  AssetBodyRead, AssetBodyRelease, AssetMiddleware, AssetMiddlewareCancel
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

inline void Write(const Frame& frame) {
  const int32_t header[] = {frame.kind, frame.window, frame.number, static_cast<int32_t>(frame.text.size()),
                           static_cast<int32_t>(frame.data.size())};
  fwrite(header, sizeof(header), 1, stdout);
  fwrite(frame.text.data(), 1, frame.text.size(), stdout);
  fwrite(frame.data.data(), 1, frame.data.size(), stdout);
  fflush(stdout);
}

// Only the windowless backend streams pixels. Keep large pipe writes away from
// the CEF UI thread and reserve queue space for non-droppable control messages.
class Output {
 public:
  Output() : writer_([this] { Drain(); }) {}
  ~Output() {
    {
      std::lock_guard lock(gate_);
      done_ = true;
    }
    changed_.notify_all();
    writer_.join();
  }

  bool Push(Frame frame) {
    std::unique_lock lock(gate_);
    const size_t size = frame.text.size() + frame.data.size();
    if (frame.kind == Paint) {
      if (queue_.size() >= 32 || bytes_ + size > 64 * 1024 * 1024) return false;
    } else {
      changed_.wait(lock, [&] { return queue_.size() < 256 && bytes_ < 96 * 1024 * 1024; });
    }
    bytes_ += size;
    queue_.push_back(std::move(frame));
    changed_.notify_all();
    return true;
  }

 private:
  void Drain() {
    std::unique_lock lock(gate_);
    for (;;) {
      changed_.wait(lock, [&] { return done_ || !queue_.empty(); });
      if (queue_.empty()) return;
      Frame frame = std::move(queue_.front());
      queue_.pop_front();
      bytes_ -= frame.text.size() + frame.data.size();
      changed_.notify_all();
      lock.unlock();
      Write(frame);
      lock.lock();
    }
  }

  std::mutex gate_;
  std::condition_variable changed_;
  std::deque<Frame> queue_;
  size_t bytes_ = 0;
  bool done_ = false;
  std::thread writer_;
};

inline Output* output = nullptr;

inline bool Emit(Kind kind, int window, const std::string& text = {},
                 std::string data = {}, int number = 0) {
  if (text.size() > 4194304 || data.size() > 67108864) return false;
  Frame frame{kind, window, number, text, std::move(data)};
  if (output) return output->Push(std::move(frame));
  static std::mutex writer;
  std::lock_guard lock(writer);
  Write(frame);
  return true;
}
}  // namespace wire
