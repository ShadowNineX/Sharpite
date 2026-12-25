// Build with the adapter in the same translation unit so tests can inspect its
// private view hierarchy without exporting a production diagnostics API.
#import "../../native/macos/sharpite.m"
#include <assert.h>
#include "macos-notch.inc"

int main(void) {
  @autoreleasepool {
    [NSApplication sharedApplication];
    testNotch();
    for (int credential = 0; credential <= 1; credential++) {
      int hardware = -1;
      int result = sp_mac_auth_status(credential, &hardware);
      assert(result >= 0 && result <= 4);
      assert(hardware == 0 || hardware == 1);
    }
    assert(sp_mac_auth_start(0, "", NULL) == NULL);
    puts("PASS: LocalAuthentication readiness without a prompt");
    SPWindow *host = [SPWindow new];
    host.window = [[NSWindow alloc] initWithContentRect:NSMakeRect(0, 0, 480, 300)
        styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskResizable
        backing:NSBackingStoreBuffered defer:NO];
    host.window.releasedWhenClosed = NO;
    host.window.opaque = NO;
    host.window.backgroundColor = NSColor.clearColor;
    host.view = [[WKWebView alloc] initWithFrame:host.window.contentView.bounds
                                  configuration:[WKWebViewConfiguration new]];
    host.window.contentView = host.view;
    windows = [@{ @1: host } mutableCopy];

    assert(sp_extra(1, SP_BACKDROP, 1, "7") == 1);
    assert(host.backdrop && host.backdrop.material == NSVisualEffectMaterialSidebar);
    assert(host.backdrop.blendingMode == NSVisualEffectBlendingModeBehindWindow);
    assert(host.view.superview == host.window.contentView);
    assert(host.backdrop.superview == host.view.superview);
    [host.window setContentSize:NSMakeSize(640, 420)];
    [host.window.contentView layoutSubtreeIfNeeded];
    assert(NSEqualRects(host.view.frame, host.window.contentView.bounds));
    assert(NSEqualRects(host.backdrop.frame, host.window.contentView.bounds));
    assert(sp_extra(1, SP_BACKDROP, 1, "8") == 0);
    assert(host.backdrop.material == NSVisualEffectMaterialSidebar);
    assert(sp_extra(1, SP_BACKDROP, 1, "12") == 1);
    assert(host.backdrop.material == NSVisualEffectMaterialWindowBackground);
    assert(sp_extra(1, SP_BACKDROP, 0, "") == 1);
    assert(!host.backdrop && host.window.contentView == host.view);
    assert(sp_extra(1, SP_BACKDROP, 1, "0") == 1);
    assert(host.backdrop.material == [NSVisualEffectView new].material);
    assert(sp_extra(1, SP_BACKDROP, 0, "") == 1);
    assert(!host.backdrop && host.window.contentView == host.view);
    [host.window close];
    windows = nil;
    puts("PASS: AppKit material selection, WebKit resizing and backdrop removal");
  }
  return 0;
}
