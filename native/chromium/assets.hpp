#pragma once

#include <algorithm>
#include <atomic>
#include <charconv>
#include <map>
#include <string_view>
#include "include/cef_request.h"
#include "include/cef_resource_handler.h"
#include "transport.hpp"

namespace assets {
inline constexpr char file_origin[] = "https://sharpite-assets.localhost/";

inline bool IsUpload(const std::string& url) {
  return url.rfind("https://sharpite.localhost/_sharpite/upload/", 0) == 0;
}
inline bool IsBinary(const std::string& url) {
  return IsUpload(url) || url.rfind("https://sharpite.localhost/_sharpite/binary/", 0) == 0;
}

inline bool ReadHeaders(CefRefPtr<CefRequest> request, std::string& headers) {
  CefRequest::HeaderMap values;
  request->GetHeaderMap(values);
  for (const auto& entry : values) {
    auto key = entry.first.ToString();
    auto value = entry.second.ToString();
    if (key.size() + value.size() + headers.size() + 2 > 32 * 1024 ||
        key.find_first_of("\r\n:") != std::string::npos ||
        value.find_first_of("\r\n") != std::string::npos) return false;
    headers += key + ':' + value + '\n';
  }
  return true;
}

inline bool ReadBody(CefRefPtr<CefPostData> post, std::string& body) {
  constexpr size_t limit = 16 * 1024 * 1024;
  if (!post) return true;
  if (post->HasExcludedElements()) return false;
  CefPostData::ElementVector elements;
  post->GetElements(elements);
  for (const auto& element : elements) {
    if (element->GetType() != PDE_TYPE_BYTES) return false;
    const auto length = element->GetBytesCount();
    const auto offset = body.size();
    if (length > limit - offset) return false;
    body.resize(offset + length);
    if (length && element->GetBytes(length, body.data() + offset) != length) return false;
  }
  return true;
}

// Never wait for the desktop thread on a Chromium IO or UI thread. A response
// resumes only the request that allocated the ticket, even across a reload.
class Resource final : public CefResourceHandler {
 public:
  explicit Resource(int window, bool file = false, bool middleware = false)
      : window_(window), file_(file), middleware_(middleware) {}
  ~Resource() override {
    if (Streaming()) ReleaseBody();
  }

  bool Open(CefRefPtr<CefRequest> request, bool& handle,
            CefRefPtr<CefCallback> callback) override {
    handle = false;
    const auto url = request->GetURL().ToString();
    const bool upload = IsUpload(url);
    std::string data;
    std::string metadata = url;
    if (middleware_) {
      std::string headers;
      auto method = request->GetMethod().ToString();
      if (url.size() > 65536 || method.size() > 32 ||
          method.find_first_of("\r\n") != std::string::npos ||
          !ReadHeaders(request, headers) || !ReadBody(request->GetPostData(), data)) {
        status_ = 413;
        handle = true;
        return true;
      }
      metadata += '\n' + method + '\n' + headers;
    } else if (upload && !ReadBody(request->GetPostData(), data)) return false;
    if (file_) {
      auto method = request->GetMethod().ToString();
      auto range = request->GetHeaderByName("Range").ToString();
      auto origin = request->GetHeaderByName("Origin").ToString();
      if (method.size() + range.size() + origin.size() + 2 > 8192 ||
          method.find_first_of("\r\n") != std::string::npos ||
          range.find_first_of("\r\n") != std::string::npos ||
          origin.find_first_of("\r\n") != std::string::npos) return false;
      data = method + '\n' + range + '\n' + origin;
    }
    {
      std::lock_guard lock(gate_);
      if (pending_.size() >= 256) return false;
      ticket_ = ++next_;
      callback_ = callback;
      pending_.emplace(ticket_, this);
    }
    auto kind = middleware_ ? wire::AssetMiddleware : file_ ? wire::FileAsset : upload ? wire::Upload : wire::Asset;
    if (!wire::Emit(kind, window_, metadata,
                    std::move(data), ticket_)) {
      Cancel();
      return false;
    }
    return true;
  }

  static void Complete(wire::Frame response) {
    CefRefPtr<CefCallback> callback;
    CefRefPtr<Resource> resource;
    {
      std::lock_guard lock(gate_);
      auto it = pending_.find(response.number);
      if (it == pending_.end() || it->second->window_ != response.window) return;
      resource = it->second;
      if (resource->file_ || resource->middleware_) resource->FileResponse(response.text);
      else resource->mime_ = std::move(response.text);
      resource->content_ = std::move(response.data);
      callback.swap(resource->callback_);
      pending_.erase(it);
    }
    callback->Continue();
  }

  static void CompleteRead(wire::Frame response) {
    CefRefPtr<CefResourceReadCallback> callback;
    CefRefPtr<Resource> resource;
    int count = ERR_FAILED;
    {
      std::lock_guard lock(gate_);
      auto it = reads_.find(response.number);
      if (it == reads_.end() || it->second->window_ != response.window) return;
      resource = it->second;
      if (response.text.empty() && response.data.size() <= resource->read_size_) {
        count = static_cast<int>(response.data.size());
        if (count) memcpy(resource->read_buffer_, response.data.data(), count);
        resource->offset_ += count;
      }
      resource->read_buffer_ = nullptr;
      callback.swap(resource->read_callback_);
      reads_.erase(it);
    }
    if (count <= 0 || resource->offset_ == resource->length_) resource->ReleaseBody();
    callback->Continue(count);
  }

  void GetResponseHeaders(CefRefPtr<CefResponse> response, int64_t& length,
                          CefString&) override {
    response->SetStatus(file_ || middleware_ ? status_ : mime_.empty() ? 404 : 200);
    response->SetMimeType(mime_.empty() ? "text/plain" : mime_.substr(0, mime_.find(';')));
    if (!middleware_) {
      if (file_ && !mime_.empty()) response->SetHeaderByName("Content-Type", mime_, true);
      response->SetHeaderByName("Cache-Control", "no-store", true);
      response->SetHeaderByName("X-Content-Type-Options", "nosniff", true);
      response->SetHeaderByName("Content-Security-Policy",
        "frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'", true);
    }
    if (file_ || middleware_) {
      CefResponse::HeaderMap fields;
      if (middleware_ && !mime_.empty()) fields.emplace("Content-Type", mime_);
      std::string_view remaining(headers_);
      while (!remaining.empty()) {
        const auto end = remaining.find("\r\n");
        if (end == std::string_view::npos) break;
        const auto line = remaining.substr(0, end);
        const auto split = line.find(": ");
        if (split != std::string_view::npos) {
          std::string name(line.substr(0, split)), value(line.substr(split + 2));
          if (middleware_) fields.emplace(name, value);
          else response->SetHeaderByName(name, value, true);
        }
        remaining.remove_prefix(end + 2);
      }
      if (middleware_) response->SetHeaderMap(fields);
    }
    // The host provides the HTTP representation length, including for HEAD.
    length = file_ || middleware_ ? -1 : static_cast<int64_t>(content_.size());
  }

  bool Skip(int64_t bytes, int64_t& skipped, CefRefPtr<CefResourceSkipCallback>) override {
    // A scoped file reply is already sliced by the host.
    if (((file_ && status_ != 200) || (middleware_ && status_ == 206)) && bytes >= 0) {
      skipped = bytes;
      return true;
    }
    const auto length = length_ == -2 ? INT64_MAX :
        length_ >= 0 ? length_ : static_cast<int64_t>(content_.size());
    if (bytes < 0 || bytes > length - offset_) {
      skipped = ERR_REQUEST_RANGE_NOT_SATISFIABLE;
      return false;
    }
    skipped = bytes;
    offset_ += bytes;
    return true;
  }

  bool Read(void* buffer, int size, int& count, CefRefPtr<CefResourceReadCallback> callback) override {
    if (Streaming()) {
      count = 0;
      const auto remaining = length_ < 0 ? INT64_MAX - offset_ : length_ - offset_;
      auto requested = static_cast<int>(std::min<int64_t>({size, 65536, remaining}));
      if (requested <= 0) return false;
      {
        std::lock_guard lock(gate_);
        if (released_ || !reads_.emplace(ticket_, this).second) {
          count = ERR_FAILED;
          return false;
        }
        read_buffer_ = buffer;
        read_size_ = requested;
        read_callback_ = callback;
      }
      if (wire::Emit(wire::AssetBodyRead, window_, std::to_string(offset_) + ' ' + std::to_string(requested), {}, ticket_))
        return true;
      Cancel();
      count = ERR_FAILED;
      return false;
    }
    count = static_cast<int>(std::min<int64_t>(size, static_cast<int64_t>(content_.size()) - offset_));
    if (!count) return false;
    memcpy(buffer, content_.data() + offset_, count);
    offset_ += count;
    return true;
  }

  void Cancel() override {
    bool pending;
    {
      std::lock_guard lock(gate_);
      pending = pending_.erase(ticket_) != 0;
      reads_.erase(ticket_);
      callback_ = nullptr;
      read_buffer_ = nullptr;
      read_callback_ = nullptr;
    }
    if ((file_ && pending) || Streaming()) ReleaseBody();
    if (middleware_ && pending) wire::Emit(wire::AssetMiddlewareCancel, window_, {}, {}, ticket_);
  }

 private:
  bool Streaming() const { return length_ != -1; }

  void ReleaseBody() {
    if (!released_.exchange(true))
      wire::Emit(wire::AssetBodyRelease, window_, {}, {}, ticket_);
  }

  void FileResponse(const std::string& text) {
    const auto first = text.find('\n');
    if (first == std::string::npos) return;
    const auto second = text.find('\n', first + 1);
    if (second == std::string::npos) return;
    const auto third = text.find('\n', second + 1);
    if (third == std::string::npos) return;
    int status;
    auto parsed = std::from_chars(text.data(), text.data() + first, status);
    if (parsed.ec != std::errc{} || parsed.ptr != text.data() + first || status < 200 || status > 599) return;
    int64_t length;
    parsed = std::from_chars(text.data() + second + 1, text.data() + third, length);
    if (parsed.ec != std::errc{} || parsed.ptr != text.data() + third || length < -2) return;
    status_ = status;
    mime_ = text.substr(first + 1, second - first - 1);
    length_ = length;
    headers_ = text.substr(third + 1);
  }

  inline static std::mutex gate_;
  inline static std::map<int, CefRefPtr<Resource>> pending_;
  inline static std::map<int, CefRefPtr<Resource>> reads_;
  inline static int next_ = 0;
  const int window_;
  const bool file_;
  const bool middleware_;
  int ticket_ = 0;
  int status_ = 404;
  CefRefPtr<CefCallback> callback_;
  CefRefPtr<CefResourceReadCallback> read_callback_;
  void* read_buffer_ = nullptr;
  size_t read_size_ = 0;
  std::atomic<bool> released_{false};
  std::string mime_, content_, headers_;
  int64_t length_ = -1;
  int64_t offset_ = 0;
  IMPLEMENT_REFCOUNTING(Resource);
};
}  // namespace assets
