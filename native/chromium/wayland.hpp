#pragma once

#include "transport.hpp"
#include "include/cef_browser.h"
#include "include/cef_task.h"
#include "include/cef_render_handler.h"
#include "include/cef_display_handler.h"
#include <algorithm>
#include <cstring>
#include <sstream>
#include <vector>

namespace wayland {
inline bool Enabled() {
#if defined(OS_LINUX)
  const char* value = getenv("SHARPITE_CEF_WAYLAND");
  return value && std::string(value) == "1";
#else
  return false;
#endif
}

inline bool ValidSize(int width, int height, int scale) {
  // cairo_image_surface_create also limits each axis to 32767 pixels.
  return width > 0 && height > 0 && scale > 0 && width <= 32767 / scale &&
         height <= 32767 / scale && static_cast<int64_t>(width) * height * scale * scale <= 64LL * 1024 * 1024;
}

class Surface final : public CefRenderHandler, public CefDisplayHandler {
 public:
  Surface(int id, int width, int height, int scale)
      : id_(id), width_(std::max(1, width)), height_(std::max(1, height)), scale_(std::max(1, scale)) {}
  void Stop() {
    view_.clear(); popup_.clear(); pending_ = {}; active_ = {};
  }
  void Resize(int width, int height, int scale) {
    width_ = width; height_ = height; scale_ = std::max(1, scale);
    Stop(); popup_visible_ = false;
  }
  void GetViewRect(CefRefPtr<CefBrowser>, CefRect& rect) override { rect = CefRect(0, 0, width_, height_); }
  bool GetScreenInfo(CefRefPtr<CefBrowser>, CefScreenInfo& info) override {
    info.device_scale_factor = static_cast<float>(scale_);
    info.rect = info.available_rect = CefRect(0, 0, width_, height_);
    return true;
  }
  void OnPopupShow(CefRefPtr<CefBrowser>, bool show) override {
    if (!show && popup_visible_) {
      popup_visible_ = false;
      EmitRect(static_cast<int64_t>(popup_rect_.x) * scale_, static_cast<int64_t>(popup_rect_.y) * scale_, popup_width_, popup_height_);
      popup_.clear();
    } else {
      popup_visible_ = show;
    }
  }
  void OnPopupSize(CefRefPtr<CefBrowser>, const CefRect& rect) override {
    if (popup_visible_ && !popup_.empty()) {
      popup_visible_ = false;
      EmitRect(static_cast<int64_t>(popup_rect_.x) * scale_, static_cast<int64_t>(popup_rect_.y) * scale_, popup_width_, popup_height_);
      popup_visible_ = true;
      popup_.clear();
    }
    popup_rect_ = rect;
  }
  void OnPaint(CefRefPtr<CefBrowser>, PaintElementType type, const RectList& dirty,
               const void* buffer, int width, int height) override {
    if (!buffer || !ValidSize(width, height, 1)) {
      wire::Emit(wire::Fatal, id_, "Chromium returned an unsupported Wayland surface size.");
      return;
    }
    const size_t size = static_cast<size_t>(width) * static_cast<size_t>(height) * 4;
    auto& target = type == PET_VIEW ? view_ : popup_;
    int& target_width = type == PET_VIEW ? view_width_ : popup_width_;
    int& target_height = type == PET_VIEW ? view_height_ : popup_height_;
    const bool full = target.empty() || target_width != width || target_height != height;
    target_width = width; target_height = height;
    const auto* source = static_cast<const char*>(buffer);
    if (full) {
      target.assign(source, source + size);
      if (type == PET_VIEW) {
        active_ = {}; pending_ = {};
        EmitRect(0, 0, width, height);
      }
      else EmitRect(static_cast<int64_t>(popup_rect_.x) * scale_, static_cast<int64_t>(popup_rect_.y) * scale_, width, height);
      return;
    }
    for (const auto& rect : dirty) {
      if (rect.width <= 0 || rect.height <= 0) continue;
      const int64_t left = std::max<int64_t>(0, rect.x);
      const int64_t top = std::max<int64_t>(0, rect.y);
      const int64_t right = std::min<int64_t>(width, static_cast<int64_t>(rect.x) + rect.width);
      const int64_t bottom = std::min<int64_t>(height, static_cast<int64_t>(rect.y) + rect.height);
      if (right <= left || bottom <= top) continue;
      const size_t bytes = static_cast<size_t>(right - left) * 4;
      for (int64_t y = top; y < bottom; ++y) {
        const size_t offset = (static_cast<size_t>(y) * width + static_cast<size_t>(left)) * 4;
        std::memcpy(target.data() + offset, source + offset, bytes);
      }
      const int64_t x = left + (type == PET_POPUP ? static_cast<int64_t>(popup_rect_.x) * scale_ : 0);
      const int64_t y = top + (type == PET_POPUP ? static_cast<int64_t>(popup_rect_.y) * scale_ : 0);
      EmitRect(x, y, right - left, bottom - top);
    }
  }
  bool OnCursorChange(CefRefPtr<CefBrowser>, CefCursorHandle, cef_cursor_type_t type, const CefCursorInfo&) override {
    const char* name = "default";
    switch (type) {
      case CT_CROSS: name = "crosshair"; break; case CT_HAND: name = "pointer"; break;
      case CT_IBEAM: name = "text"; break; case CT_WAIT: name = "wait"; break;
      case CT_HELP: name = "help"; break; case CT_MOVE: name = "move"; break;
      case CT_EASTRESIZE: name = "e-resize"; break; case CT_WESTRESIZE: name = "w-resize"; break;
      case CT_NORTHRESIZE: name = "n-resize"; break; case CT_SOUTHRESIZE: name = "s-resize"; break;
      case CT_NORTHEASTRESIZE: name = "ne-resize"; break; case CT_NORTHWESTRESIZE: name = "nw-resize"; break;
      case CT_SOUTHEASTRESIZE: name = "se-resize"; break; case CT_SOUTHWESTRESIZE: name = "sw-resize"; break;
      case CT_NORTHSOUTHRESIZE: name = "ns-resize"; break; case CT_EASTWESTRESIZE: name = "ew-resize"; break;
      default: break;
    }
    wire::Emit(wire::Cursor, id_, name); return true;
  }
  void Input(CefRefPtr<CefBrowserHost> host, const std::string& text) {
    if (text.starts_with("10 ")) {
      CefKeyEvent key;
      key.type = KEYEVENT_CHAR;
      for (char16_t ch : CefString(text.substr(3)).ToString16()) {
        key.windows_key_code = ch;
        key.character = ch;
        key.unmodified_character = ch;
        host->SendKeyEvent(key);
      }
      return;
    }
    int kind, x, y, modifiers, a, b;
    std::istringstream input(text);
    if (!(input >> kind >> x >> y >> modifiers >> a >> b)) return;
    CefMouseEvent mouse; mouse.x = x; mouse.y = y; mouse.modifiers = modifiers;
    switch (kind) {
      case 1: host->SendMouseMoveEvent(mouse, a != 0); break;
      case 2: case 3:
        if (a >= 0 && a <= 2) host->SendMouseClickEvent(mouse, static_cast<cef_mouse_button_type_t>(a), kind == 3, std::max(1, b));
        break;
      case 4: host->SendMouseWheelEvent(mouse, a, b); break;
      case 5: case 6: {
        CefKeyEvent key; key.type = kind == 5 ? KEYEVENT_RAWKEYDOWN : KEYEVENT_KEYUP;
        key.modifiers = modifiers; key.windows_key_code = a; key.native_key_code = b;
        host->SendKeyEvent(key); break;
      }
      case 7: {
        if (a <= 0 || a > 0x10ffff || (a >= 0xd800 && a <= 0xdfff)) break;
        CefKeyEvent key; key.type = KEYEVENT_CHAR; key.modifiers = modifiers;
        auto send = [&](int c) { key.windows_key_code = c; key.character = c; key.unmodified_character = c; host->SendKeyEvent(key); };
        if (a <= 0xffff) send(a); else { a -= 0x10000; send(0xd800 + (a >> 10)); send(0xdc00 + (a & 0x3ff)); }
        break;
      }
      case 8: host->SetFocus(a != 0); break;
      case 9: host->WasHidden(a == 0); break;
    }
  }
 private:
  void EmitRect(int64_t x, int64_t y, int64_t width, int64_t height) {
    if (view_.empty() || width <= 0 || height <= 0) return;
    const int64_t left = std::max<int64_t>(0, x), top = std::max<int64_t>(0, y);
    const int64_t right = std::min<int64_t>(view_width_, x + width);
    const int64_t bottom = std::min<int64_t>(view_height_, y + height);
    if (right <= left || bottom <= top) return;
    // Merge damage while stdout is busy. Keep the current stripe separate so
    // continuous updates at the top cannot starve the rest of a large window.
    const int l = static_cast<int>(left), t = static_cast<int>(top);
    const int r = static_cast<int>(right), b = static_cast<int>(bottom);
    if (pending_.IsEmpty()) pending_ = CefRect(l, t, r - l, b - t);
    else {
      int x0 = std::min(pending_.x, l), y0 = std::min(pending_.y, t);
      pending_ = CefRect(x0, y0, std::max(pending_.x + pending_.width, r) - x0,
                         std::max(pending_.y + pending_.height, b) - y0);
    }
    if (!scheduled_) Flush();
  }

  class Retry final : public CefTask {
   public:
    explicit Retry(CefRefPtr<Surface> surface) : surface_(surface) {}
    void Execute() override { surface_->Flush(); }
   private:
    CefRefPtr<Surface> surface_;
    IMPLEMENT_REFCOUNTING(Retry);
  };

  void Flush() {
    scheduled_ = false;
    if (active_.IsEmpty()) {
      active_ = pending_;
      pending_ = {};
    }
    if (active_.IsEmpty() || view_.empty()) return;
    const int tx = active_.x, ty = active_.y, w = active_.width;
    const int h = std::min(active_.height, (4 * 1024 * 1024) / w);
    std::string data(static_cast<size_t>(w * h * 4), '\0');
    const int64_t px = static_cast<int64_t>(popup_rect_.x) * scale_;
    const int64_t py = static_cast<int64_t>(popup_rect_.y) * scale_;
    for (int row = 0; row < h; ++row) {
      char* dest = data.data() + static_cast<size_t>(row * w * 4);
      std::memcpy(dest, view_.data() + static_cast<size_t>(((ty + row) * view_width_ + tx) * 4), static_cast<size_t>(w * 4));
      if (!popup_visible_ || popup_.empty() || ty + row < py || ty + row >= py + popup_height_) continue;
      const int64_t pl = std::max<int64_t>(tx, px), pr = std::min<int64_t>(tx + w, px + popup_width_);
      if (pr > pl)
        std::memcpy(dest + static_cast<size_t>((pl - tx) * 4),
          popup_.data() + static_cast<size_t>(((ty + row - py) * popup_width_ + pl - px) * 4),
          static_cast<size_t>((pr - pl) * 4));
    }
    bool sent = wire::Emit(wire::Paint, id_, std::to_string(view_height_) + " " + std::to_string(tx) + " " +
        std::to_string(ty) + " " + std::to_string(w) + " " + std::to_string(h), std::move(data), view_width_);
    if (sent) {
      active_.y += h;
      active_.height -= h;
    }
    if (!active_.IsEmpty() || !pending_.IsEmpty())
      scheduled_ = CefPostDelayedTask(TID_UI, new Retry(this), sent ? 1 : 16);
  }
  CefRect pending_, active_;
  bool scheduled_ = false;
  int id_, width_, height_, scale_, view_width_ = 0, view_height_ = 0, popup_width_ = 0, popup_height_ = 0;
  bool popup_visible_ = false;
  CefRect popup_rect_;
  std::vector<char> view_, popup_;
  IMPLEMENT_REFCOUNTING(Surface);
};
}
