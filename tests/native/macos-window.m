// Build with the adapter in the same translation unit so tests can inspect its
// private view hierarchy without exporting a production diagnostics API.
#import "../../native/macos/sharpite.m"
#include <assert.h>
#include "macos-notch.inc"

@interface SPUploadTestTask : NSObject <WKURLSchemeTask>
@property(nonatomic, strong) NSURLRequest *request;
@property NSInteger status;
@property BOOL finished;
@property BOOL failed;
@end
@implementation SPUploadTestTask
- (void)didReceiveResponse:(NSURLResponse *)response { self.status = [(NSHTTPURLResponse *)response statusCode]; }
- (void)didReceiveData:(NSData *)data { (void)data; }
- (void)didFinish { self.finished = YES; }
- (void)didFailWithError:(NSError *)error { (void)error; self.failed = YES; }
@end

static int uploadCalls;
static int accept_test_upload(int window, const char *url, void *context, sp_read_body_fn read) {
  uploadCalls++;
  if (window != 42 || strcmp(url, "sharpite://localhost/_sharpite/upload/ticket") != 0) return 0;
  unsigned char bytes[3];
  return read(context, bytes, 3) && memcmp(bytes, "abc", 3) == 0;
}

static void testUpload(void) {
  NSMutableURLRequest *request = [NSMutableURLRequest requestWithURL:[NSURL URLWithString:@"sharpite://localhost/_sharpite/upload/ticket"]];
  request.HTTPMethod = @"POST";
  request.HTTPBody = [@"abc" dataUsingEncoding:NSUTF8StringEncoding];
  unsigned char bytes[3];
  assert(read_upload((__bridge void *)request, bytes, 3) && !memcmp(bytes, "abc", 3));
  assert(!read_upload((__bridge void *)request, bytes, 2));
  assert(!read_upload((__bridge void *)request, bytes, -1));
  assert(!read_upload((__bridge void *)request, bytes, SP_ASSET_REQUEST_BODY_LIMIT + 1));
  assert(!read_upload((__bridge void *)request, NULL, 3));
  request.HTTPBody = [NSMutableData dataWithLength:SP_ASSET_REQUEST_BODY_LIMIT + 1];
  assert(!read_upload((__bridge void *)request, bytes, 3));
  request.HTTPBody = nil;
  request.HTTPBodyStream = [NSInputStream inputStreamWithData:[@"abc" dataUsingEncoding:NSUTF8StringEncoding]];
  assert(read_upload((__bridge void *)request, bytes, 3) && !memcmp(bytes, "abc", 3));
  request.HTTPBodyStream = [NSInputStream inputStreamWithData:[@"abcd" dataUsingEncoding:NSUTF8StringEncoding]];
  assert(!read_upload((__bridge void *)request, bytes, 3));
  request.HTTPBodyStream = [NSInputStream inputStreamWithData:[@"ab" dataUsingEncoding:NSUTF8StringEncoding]];
  assert(!read_upload((__bridge void *)request, bytes, 3));
  request.HTTPBodyStream = nil;
  assert(read_upload((__bridge void *)request, NULL, 0));
  assert(!read_upload((__bridge void *)request, bytes, 3));
  request.HTTPBody = [@"abc" dataUsingEncoding:NSUTF8StringEncoding];
  SPWindow *owner = [SPWindow new]; owner.ident = 42;
  SPUploadTestTask *task = [SPUploadTestTask new]; task.request = request;
  uploads = accept_test_upload; uploadCalls = 0;
  [owner webView:nil startURLSchemeTask:task];
  assert(uploadCalls == 1 && task.finished && task.status == 200);
  request.HTTPMethod = @"GET";
  task = [SPUploadTestTask new]; task.request = request;
  [owner webView:nil startURLSchemeTask:task];
  assert(uploadCalls == 1 && task.finished && task.status == 404);
  request.HTTPMethod = @"POST";
  request.URL = [NSURL URLWithString:@"sharpite://localhost/_sharpite/upload/invalid"];
  task = [SPUploadTestTask new]; task.request = request;
  [owner webView:nil startURLSchemeTask:task];
  assert(uploadCalls == 2 && task.finished && task.status == 404);
  request.URL = [NSURL URLWithString:@"sharpite://otherhost/_sharpite/upload/ticket"];
  task = [SPUploadTestTask new]; task.request = request;
  [owner webView:nil startURLSchemeTask:task];
  assert(uploadCalls == 2 && task.failed);
  uploads = NULL;
  puts("PASS: macOS upload exact body, stream, route and rejection checks");
}

int main(void) {
  @autoreleasepool {
    [NSApplication sharedApplication];
    testNotch();
    testUpload();
    for (int credential = 0; credential <= 1; credential++) {
      int hardware = -1;
      int result = sp_mac_auth_status(credential, &hardware);
      assert(result >= 0 && result <= 4);
      assert(hardware == 0 || hardware == 1);
    }
    assert(sp_mac_auth_start(0, "", NULL) == NULL);
    puts("PASS: LocalAuthentication readiness without a prompt");
    SPWindow *host = [SPWindow new];
    host.window = [[SPNativeWindow alloc] initWithContentRect:NSMakeRect(0, 0, 480, 300)
        styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskResizable
        backing:NSBackingStoreBuffered defer:NO];
    host.window.releasedWhenClosed = NO;
    host.window.opaque = NO;
    host.window.backgroundColor = NSColor.clearColor;
    host.view = [[WKWebView alloc] initWithFrame:host.window.contentView.bounds
                                  configuration:[WKWebViewConfiguration new]];
    host.window.contentView = host.view;
    windows = [@{ @1: host } mutableCopy];

    assert(host.window.canBecomeKeyWindow && host.window.canBecomeMainWindow);
    assert(sp_extra(1, SP_FOCUSABLE, 0, "") == 1);
    assert(!host.window.canBecomeKeyWindow && !host.window.canBecomeMainWindow);
    assert(sp_extra(1, SP_FOCUSABLE, 2, "") == 0);
    assert(sp_extra(1, SP_FOCUSABLE, 1, "") == 1);
    assert(host.window.canBecomeKeyWindow && host.window.canBecomeMainWindow);
    assert(sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 1, "") == 1 && host.window.ignoresMouseEvents);
    assert(sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 2, "") == 0 && host.window.ignoresMouseEvents);
    assert(sp_extra(1, SP_IGNORE_CURSOR_EVENTS, 0, "") == 1 && !host.window.ignoresMouseEvents);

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
