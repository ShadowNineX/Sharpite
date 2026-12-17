#pragma once

#include <algorithm>
#include <map>
#include "include/cef_resource_handler.h"
#include "transport.hpp"

namespace assets {
// Never wait for the desktop thread on a Chromium IO or UI thread. A response
// resumes only the request that allocated the ticket, even across a reload.
class Resource final : public CefResourceHandler {
 public:
  explicit Resource(int window) : window_(window) {}

  bool Open(CefRefPtr<CefRequest> request, bool& handle,
            CefRefPtr<CefCallback> callback) override {
    handle = false;
    {
      std::lock_guard lock(gate_);
      if (pending_.size() >= 256) return false;
      ticket_ = ++next_;
      callback_ = callback;
      pending_.emplace(ticket_, this);
    }
    wire::Emit(wire::Asset, window_, request->GetURL(), {}, ticket_);
    return true;
  }

  static void Complete(wire::Frame response) {
    CefRefPtr<CefCallback> callback;
    {
      std::lock_guard lock(gate_);
      auto it = pending_.find(response.number);
      if (it == pending_.end() || it->second->window_ != response.window) return;
      auto resource = it->second;
      resource->mime_ = std::move(response.text);
      resource->content_ = std::move(response.data);
      callback.swap(resource->callback_);
      pending_.erase(it);
    }
    callback->Continue();
  }

  void GetResponseHeaders(CefRefPtr<CefResponse> response, int64_t& length,
                          CefString&) override {
    response->SetStatus(mime_.empty() ? 404 : 200);
    response->SetMimeType(mime_.empty() ? "text/plain" : mime_);
    response->SetHeaderByName("Cache-Control", "no-store", true);
    response->SetHeaderByName("X-Content-Type-Options", "nosniff", true);
    response->SetHeaderByName("Content-Security-Policy",
      "frame-src 'none'; child-src 'none'; object-src 'none'; frame-ancestors 'none'", true);
    length = static_cast<int64_t>(content_.size());
  }

  bool Skip(int64_t bytes, int64_t& skipped, CefRefPtr<CefResourceSkipCallback>) override {
    if (bytes < 0 || static_cast<uint64_t>(bytes) > content_.size() - offset_) {
      skipped = ERR_REQUEST_RANGE_NOT_SATISFIABLE;
      return false;
    }
    skipped = bytes;
    offset_ += static_cast<size_t>(bytes);
    return true;
  }

  bool Read(void* buffer, int size, int& count, CefRefPtr<CefResourceReadCallback>) override {
    count = static_cast<int>(std::min(static_cast<size_t>(size), content_.size() - offset_));
    if (!count) return false;
    memcpy(buffer, content_.data() + offset_, count);
    offset_ += count;
    return true;
  }

  void Cancel() override {
    std::lock_guard lock(gate_);
    pending_.erase(ticket_);
    callback_ = nullptr;
  }

 private:
  inline static std::mutex gate_;
  inline static std::map<int, CefRefPtr<Resource>> pending_;
  inline static int next_ = 0;
  const int window_;
  int ticket_ = 0;
  CefRefPtr<CefCallback> callback_;
  std::string mime_, content_;
  size_t offset_ = 0;
  IMPLEMENT_REFCOUNTING(Resource);
};
}  // namespace assets
