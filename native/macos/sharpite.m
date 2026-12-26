#include "../include/sharpite.hpp"
#include "../include/sharpite_file.h"
#import <Carbon/Carbon.h>
#import <Cocoa/Cocoa.h>
#import <CommonCrypto/CommonDigest.h>
#import <CoreGraphics/CoreGraphics.h>
#import <ImageIO/ImageIO.h>
#import <LocalAuthentication/LocalAuthentication.h>
#import <UserNotifications/UserNotifications.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#import <WebKit/WebKit.h>
#import <objc/runtime.h>
#include <limits.h>
#include <stdlib.h>
#include <string.h>
static sp_event_fn events;
static sp_asset_fn assets;
static sp_upload_fn uploads;
static sp_asset_request_fn asset_request;
static sp_asset_cancel_fn asset_cancel;
static BOOL asset_middleware;
static NSArray<NSString *> *resource_schemes;
static int next_asset_ticket;
static NSMutableDictionary<NSNumber *, id> *windows;
static NSStatusItem *tray;
static BOOL quitting;
static id mouseMonitor;
static NSEvent *lastMouseDown;
static NSString *str(const char *s) {
  return s ? [NSString stringWithUTF8String:s] : @"";
}
static int emit(int i, int k, NSString *v, NSString *s) {
  return events ? events(i, k, v.UTF8String, s.UTF8String) : 0;
}
static int setTitleBarTheme(NSWindow *window, int theme);
static void stopHotKeys(void);
@interface SPDockView : NSView
@property int progress;
@property int state;
@property CGFloat phase;
@end
@implementation SPDockView
- (void)drawRect:(NSRect)dirty {
  (void)dirty;
  [NSApp.applicationIconImage drawInRect:self.bounds];
  NSRect bar = NSMakeRect(self.bounds.size.width * .1, self.bounds.size.height * .08,
                          self.bounds.size.width * .8, self.bounds.size.height * .1);
  [[NSColor colorWithWhite:0 alpha:.75] setFill];
  [[NSBezierPath bezierPathWithRoundedRect:bar xRadius:bar.size.height / 2 yRadius:bar.size.height / 2] fill];
  bar = NSInsetRect(bar, 2, 2);
  if (self.progress < 0) {
    CGFloat width = bar.size.width;
    bar.size.width *= .35;
    bar.origin.x += (width - bar.size.width) * self.phase;
  } else {
    bar.size.width *= self.progress / 100.0;
  }
  [(self.state == 2 ? NSColor.systemRedColor : self.state == 1 ? NSColor.systemOrangeColor : NSColor.systemBlueColor) setFill];
  [[NSBezierPath bezierPathWithRoundedRect:bar xRadius:bar.size.height / 2 yRadius:bar.size.height / 2] fill];
}
@end
@interface SPDockDelegate : NSObject <NSApplicationDelegate>
@property(nonatomic, weak) id<NSApplicationDelegate> previous;
@property(nonatomic, strong) NSMenu *menu;
@end
@implementation SPDockDelegate
- (NSMenu *)applicationDockMenu:(NSApplication *)sender {
  if (self.menu) return self.menu;
  if ([self.previous respondsToSelector:@selector(applicationDockMenu:)])
    return [self.previous applicationDockMenu:sender];
  return nil;
}
- (void)application:(NSApplication *)sender openFiles:(NSArray<NSString *> *)paths {
  BOOL accepted = NO;
  if (!quitting)
    for (NSString *path in paths)
      if (path.isAbsolutePath && path.length <= 65536) {
        NSURL *url = [NSURL fileURLWithPath:path];
        if (emit(0, SP_OPEN_URL, url.absoluteString, nil)) accepted = YES;
      }
  if (!accepted && [self.previous respondsToSelector:_cmd])
    [self.previous application:sender openFiles:paths];
  else
    [sender replyToOpenOrPrint:accepted ? NSApplicationDelegateReplySuccess : NSApplicationDelegateReplyFailure];
}
- (void)action:(NSMenuItem *)item { if (!quitting) emit(0, SP_APP_ACTION, item.representedObject, nil); }
- (BOOL)respondsToSelector:(SEL)selector { return [super respondsToSelector:selector] || [self.previous respondsToSelector:selector]; }
- (id)forwardingTargetForSelector:(SEL)selector { return [self.previous respondsToSelector:selector] ? self.previous : [super forwardingTargetForSelector:selector]; }
@end
static SPDockDelegate *dockDelegate;
static SPDockView *dockView;
static NSView *previousDockView;
static NSTimer *dockTimer;
static void stopDockTimer(void) {
  [dockTimer invalidate];
  dockTimer = nil;
}
static int setDockActions(const char *text) {
  NSString *input = text ? [NSString stringWithUTF8String:text] : @"";
  if (!input) return 0;
  NSMenu *menu = [NSMenu new];
  NSArray<NSString *> *lines = input.length ? [input componentsSeparatedByString:@"\n"] : @[];
  if (lines.count > 10) return 0;
  NSCharacterSet *invalidId = [[NSCharacterSet characterSetWithCharactersInString:@"abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-"] invertedSet];
  NSMutableSet<NSString *> *ids = [NSMutableSet set];
  for (NSString *line in lines) {
    NSArray<NSString *> *parts = [line componentsSeparatedByString:@"\t"];
    if (parts.count != 2) return 0;
    NSString *ident = parts[0], *title = parts[1];
    if (!ident.length || ident.length > 64 || [ident rangeOfCharacterFromSet:invalidId].location != NSNotFound ||
        !title.length || title.length > 128 || [title rangeOfCharacterFromSet:NSCharacterSet.controlCharacterSet].location != NSNotFound ||
        ![title isEqualToString:[title stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceAndNewlineCharacterSet]] ||
        [ids containsObject:ident]) return 0;
    [ids addObject:ident];
    NSMenuItem *item = [[NSMenuItem alloc] initWithTitle:title action:@selector(action:) keyEquivalent:@""];
    item.target = dockDelegate;
    item.representedObject = ident;
    [menu addItem:item];
  }
  dockDelegate.menu = menu.numberOfItems ? menu : nil;
  return 1;
}
static BOOL local(NSURL *u) {
  return [u.scheme.lowercaseString isEqualToString:@"sharpite"] &&
         [u.host.lowercaseString isEqualToString:@"localhost"];
}
@interface SPURLHandler : NSObject
- (void)openURL:(NSAppleEventDescriptor *)event
          reply:(NSAppleEventDescriptor *)reply;
@end
@implementation SPURLHandler
- (void)openURL:(NSAppleEventDescriptor *)event
          reply:(NSAppleEventDescriptor *)reply {
  (void)reply;
  NSString *url =
      [[event paramDescriptorForKeyword:keyDirectObject] stringValue];
  if (!quitting && url && url.length <= 65536)
    emit(0, SP_OPEN_URL, url, nil);
}
@end
static SPURLHandler *urlHandler;
@interface SPWebView : WKWebView
@property int windowId;
@property BOOL acceptsFiles;
@end
@implementation SPWebView
- (NSDragOperation)draggingEntered:(id<NSDraggingInfo>)sender {
  if (self.acceptsFiles &&
      [sender.draggingPasteboard
          canReadObjectForClasses:@[ NSURL.class ]
                          options:@{
                            NSPasteboardURLReadingFileURLsOnlyKey : @YES
                          }])
    return NSDragOperationCopy;
  return [super draggingEntered:sender];
}
- (BOOL)performDragOperation:(id<NSDraggingInfo>)sender {
  if (!self.acceptsFiles)
    return [super performDragOperation:sender];
  NSArray *urls = [sender.draggingPasteboard
      readObjectsForClasses:@[ NSURL.class ]
                    options:@{NSPasteboardURLReadingFileURLsOnlyKey : @YES}];
  if (!urls.count)
    return [super performDragOperation:sender];
  for (NSURL *url in urls)
    if (url.isFileURL && url.path.isAbsolutePath)
      emit(self.windowId, SP_FILE_DROP, url.path, nil);
  return urls.count > 0;
}
@end
@interface SPNativeWindow : NSWindow
@property BOOL sharpiteFocusable;
@end
@implementation SPNativeWindow
- (instancetype)initWithContentRect:(NSRect)rect styleMask:(NSWindowStyleMask)style backing:(NSBackingStoreType)backing defer:(BOOL)defer {
  if ((self = [super initWithContentRect:rect styleMask:style backing:backing defer:defer]))
    _sharpiteFocusable = YES;
  return self;
}
- (BOOL)canBecomeKeyWindow { return self.sharpiteFocusable; }
- (BOOL)canBecomeMainWindow { return self.sharpiteFocusable; }
@end
@class SPAssetPump;
@interface SPWindow : NSObject <NSWindowDelegate, WKNavigationDelegate,
                                WKScriptMessageHandler, WKURLSchemeHandler>
@property int ident;
@property int titleBarTheme;
@property BOOL decorated;
@property BOOL fullscreenTransition;
@property(nonatomic, strong) NSWindow *window;
@property(nonatomic, strong) NSMenu *menu;
@property(nonatomic, strong) WKWebView *view;
@property(nonatomic, strong) NSVisualEffectView *backdrop;
@property(nonatomic, weak) NSWindow *dialog;
@property(nonatomic, strong) NSMapTable<id<WKURLSchemeTask>, SPAssetPump *> *assetPumps;
@property(nonatomic, strong) NSMutableDictionary<NSNumber *, id<WKURLSchemeTask>> *assetRequests;
- (void)applyDecorations;
@end

static BOOL SPNotchPrepared(int windowId);
static BOOL SPNotchIsWindow(SPWindow *owner);
static NSWindow *SPNotchCreate(int windowId, NSRect contentRect);
static void SPNotchAttach(SPWindow *owner);

// Each task has at most one scheduled read. WebKit callbacks and task
// removal are serialized on the main queue.
@interface SPAssetPump : NSObject
@property(nonatomic, weak) SPWindow *owner;
@property(nonatomic, strong) id<WKURLSchemeTask> task;
@property(nonatomic) sp_asset_stream source;
@property(nonatomic) int64_t position;
- (void)readNext;
- (void)cancel;
@end
@implementation SPAssetPump
- (void)readNext {
  int64_t offset = self.position;
  dispatch_async(dispatch_get_global_queue(QOS_CLASS_USER_INITIATED, 0), ^{
    int64_t length = self->_source.length;
    NSMutableData *chunk = [NSMutableData dataWithLength:length < 0 ? 65536 : (NSUInteger)MIN(length - offset, 65536)];
    int count = self->_source.read(self->_source.ctx, offset, chunk.mutableBytes, (int)chunk.length);
    dispatch_async(dispatch_get_main_queue(), ^{
      NSMapTable *pumps = self.owner.assetPumps;
      if ([pumps objectForKey:self.task] != self) return;
      if (count < 0 || (!count && length >= 0 && offset != length)) {
        [pumps removeObjectForKey:self.task];
        [self.task didFailWithError:[NSError errorWithDomain:NSURLErrorDomain code:NSURLErrorCannotDecodeContentData userInfo:nil]];
        return;
      }
      if (count) {
        chunk.length = (NSUInteger)count;
        self.position += count;
        [self.task didReceiveData:chunk];
      }
      if ([pumps objectForKey:self.task] != self) return;
      if (!count || self.position == length) {
        [pumps removeObjectForKey:self.task];
        [self.task didFinish];
      } else {
        [self readNext];
      }
    });
  });
}
- (void)cancel {
  if (_source.cancel) _source.cancel(_source.ctx);
}
- (void)dealloc {
  if (_source.ctx) _source.close(_source.ctx);
}
@end

typedef struct {
  __unsafe_unretained SPWindow *owner;
  __unsafe_unretained id<WKURLSchemeTask> task;
} SPAssetReply;

static void reply_asset(void *context, int status, const char *mime,
                        const char *extra, const void *bytes, int length,
                        const sp_asset_stream *body) {
  SPAssetReply *reply = context;
  id<WKURLSchemeTask> task = reply->task;
  if ((!extra && status != 200) || length < 0 || (!bytes && length)) {
    if (body) body->close(body->ctx);
    [task didFailWithError:[NSError errorWithDomain:@"Sharpite"
                                               code:status
                                           userInfo:nil]];
    return;
  }
  NSURLResponse *response;
  if (extra) {
    NSMutableDictionary *headers = [NSMutableDictionary dictionary];
    headers[@"Content-Type"] = str(mime);
    for (NSString *line in [str(extra) componentsSeparatedByString:@"\r\n"]) {
      NSRange separator = [line rangeOfString:@": "];
      if (separator.location != NSNotFound) {
        NSString *name = [line substringToIndex:separator.location];
        NSString *value = [line substringFromIndex:NSMaxRange(separator)];
        NSString *previous = headers[name];
        headers[name] = previous ? [NSString stringWithFormat:@"%@, %@", previous, value] : value;
      }
    }
    response = [[NSHTTPURLResponse alloc] initWithURL:task.request.URL statusCode:status
                                         HTTPVersion:@"HTTP/1.1" headerFields:headers];
  } else {
    response = [[NSURLResponse alloc] initWithURL:task.request.URL MIMEType:str(mime)
                          expectedContentLength:length textEncodingName:nil];
  }
  if (body) {
    SPWindow *owner = reply->owner;
    if (!owner.assetPumps)
      owner.assetPumps = [NSMapTable mapTableWithKeyOptions:NSPointerFunctionsStrongMemory | NSPointerFunctionsObjectPointerPersonality
                                              valueOptions:NSPointerFunctionsStrongMemory];
    SPAssetPump *pump = [SPAssetPump new];
    pump.owner = owner;
    pump.task = task;
    pump.source = *body;
    [owner.assetPumps setObject:pump forKey:task];
    [task didReceiveResponse:response];
    if ([owner.assetPumps objectForKey:task] == pump) [pump readNext];
    return;
  }
  [task didReceiveResponse:response];
  if (length) [task didReceiveData:[NSData dataWithBytes:bytes length:(NSUInteger)length]];
  [task didFinish];
}
SP void sp_asset_middleware(sp_asset_request_fn request, sp_asset_cancel_fn cancel,
                            int middleware, const char *names) {
  asset_request = request;
  asset_cancel = cancel;
  asset_middleware = middleware != 0;
  NSMutableArray<NSString *> *schemes = [NSMutableArray new];
  for (NSString *name in [str(names) componentsSeparatedByString:@"\n"])
    if (name.length) [schemes addObject:[@"sharpite-res-" stringByAppendingString:name]];
  resource_schemes = schemes;
}
SP void sp_asset_complete(int windowId, int ticket, int status, const char *mime,
                          const char *headers, const void *body, int length, const sp_asset_stream *stream) {
  SPWindow *owner = windows[@(windowId)];
  id<WKURLSchemeTask> task = owner.assetRequests[@(ticket)];
  if (!task) {
    if (stream) stream->close(stream->ctx);
    return;
  }
  [owner.assetRequests removeObjectForKey:@(ticket)];
  SPAssetReply reply = { owner, task };
  reply_asset(&reply, status, mime, headers, body, length, stream);
}

static NSData *asset_body(NSURLRequest *request) {
  NSData *data = request.HTTPBody;
  if (data) return data.length <= SP_ASSET_REQUEST_BODY_LIMIT ? data : nil;
  NSInputStream *stream = request.HTTPBodyStream;
  if (!stream) return [NSData data];
  NSMutableData *buffer = [NSMutableData new];
  [stream open];
  uint8_t bytes[16384];
  NSInteger count;
  while ((count = [stream read:bytes maxLength:sizeof(bytes)]) > 0) {
    if (buffer.length + (NSUInteger)count > SP_ASSET_REQUEST_BODY_LIMIT) break;
    [buffer appendBytes:bytes length:(NSUInteger)count];
  }
  [stream close];
  return count == 0 ? buffer : nil;
}

// The managed callback validates and consumes the document's single-use ticket
// before invoking this reader with the reserved exact byte count.
static int read_upload(void *context, void *bytes, int length) {
  if (!context || length < 0 || length > SP_ASSET_REQUEST_BODY_LIMIT || (length && !bytes)) return 0;
  NSURLRequest *request = (__bridge NSURLRequest *)context;
  NSData *data = request.HTTPBody;
  if (data) {
    if (data.length != (NSUInteger)length) return 0;
    if (length) memcpy(bytes, data.bytes, (size_t)length);
    return 1;
  }
  NSInputStream *stream = request.HTTPBodyStream;
  if (!stream) return length == 0;
  [stream open];
  uint8_t *destination = bytes;
  int remaining = length;
  while (remaining > 0) {
    NSInteger count = [stream read:destination maxLength:(NSUInteger)remaining];
    if (count <= 0 || count > remaining) { [stream close]; return 0; }
    destination += count;
    remaining -= (int)count;
  }
  uint8_t extra;
  NSInteger tail = [stream read:&extra maxLength:1];
  [stream close];
  return tail == 0;
}

static void begin_asset_request(SPWindow *owner, id<WKURLSchemeTask> task) {
  NSURLRequest *request = task.request;
  NSDictionary<NSString *, NSString *> *fields = request.allHTTPHeaderFields;
  NSMutableString *headers = [NSMutableString string];
  for (NSString *name in fields)
    [headers appendFormat:@"%@:%@\n", name, fields[name]];
  NSData *data = [headers lengthOfBytesUsingEncoding:NSUTF8StringEncoding] <= SP_ASSET_HEADER_LIMIT
      ? asset_body(request) : nil;
  if (!data) {
    SPAssetReply reply = { owner, task };
    reply_asset(&reply, 413, "text/plain", "Content-Length: 0\r\n", NULL, 0, NULL);
    return;
  }
  if (!owner.assetRequests) owner.assetRequests = [NSMutableDictionary new];
  int ticket = ++next_asset_ticket;
  owner.assetRequests[@(ticket)] = task;
  asset_request(owner.ident, ticket, request.URL.absoluteString.UTF8String, request.HTTPMethod.UTF8String,
                headers.UTF8String, data.bytes, (int)data.length);
}

@implementation SPWindow
- (void)observeValueForKeyPath:(NSString *)path
                      ofObject:(id)object
                        change:(NSDictionary *)change
                       context:(void *)context {
  if (object == self.view) {
    if (!quitting)
      emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
    return;
  }
  [super observeValueForKeyPath:path
                       ofObject:object
                         change:change
                        context:context];
}
- (void)webView:(WKWebView *)webView
    startURLSchemeTask:(id<WKURLSchemeTask>)task {
  (void)webView;
  NSURLRequest *request = task.request;
  SPAssetReply reply = { self, task };
  if ([request.URL.absoluteString hasPrefix:@"sharpite://localhost/_sharpite/upload/"]) {
    BOOL accepted = uploads && [request.HTTPMethod isEqualToString:@"POST"] &&
        uploads(self.ident, request.URL.absoluteString.UTF8String, (__bridge void *)request, read_upload);
    reply_asset(&reply, accepted ? 200 : 404, "text/plain", "Content-Length: 0\r\n", NULL, 0, NULL);
  } else if (assets && [request.URL.scheme.lowercaseString isEqualToString:@"sharpite-asset"])
    assets(self.ident, request.URL.absoluteString.UTF8String, request.HTTPMethod.UTF8String,
           [request valueForHTTPHeaderField:@"Range"].UTF8String, [request valueForHTTPHeaderField:@"Origin"].UTF8String,
           &reply, reply_asset);
  else if (asset_request && ((asset_middleware && local(request.URL)) ||
           [resource_schemes containsObject:request.URL.scheme.lowercaseString]))
    begin_asset_request(self, task);
  else if (assets && local(task.request.URL))
    assets(self.ident, task.request.URL.absoluteString.UTF8String,
           NULL, NULL, NULL, &reply, reply_asset);
  else
    reply_asset(&reply, 404, NULL, NULL, NULL, 0, NULL);
}
- (void)webView:(WKWebView *)webView
    stopURLSchemeTask:(id<WKURLSchemeTask>)task {
  (void)webView;
  [[self.assetPumps objectForKey:task] cancel];
  [self.assetPumps removeObjectForKey:task];
  for (NSNumber *ticket in self.assetRequests.allKeys) {
    if (self.assetRequests[ticket] != task) continue;
    [self.assetRequests removeObjectForKey:ticket];
    if (asset_cancel) asset_cancel(self.ident, ticket.intValue);
    break;
  }
}
- (void)windowDidMove:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)windowDidResize:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)windowDidBecomeKey:(NSNotification *)n {
  (void)n;
  if (!quitting)
    NSApp.mainMenu = self.menu;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)windowDidResignKey:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)windowDidMiniaturize:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)windowDidDeminiaturize:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)applyDecorations {
  NSWindow *win = self.window;
  NSWindowStyleMask previous = win.styleMask;
  if (self.fullscreenTransition || (previous & NSWindowStyleMaskFullScreen))
    return;
  const NSWindowStyleMask frame = NSWindowStyleMaskTitled | NSWindowStyleMaskClosable;
  NSWindowStyleMask next = self.decorated ? previous | frame : previous & ~frame;
  if (previous == next) return;

  // Keep the content dimensions and window top-left when the native frame changes.
  BOOL normal = !win.isZoomed && !win.isMiniaturized;
  NSRect oldFrame = win.frame;
  NSRect content = [win contentRectForFrameRect:oldFrame];
  win.styleMask = next;
  if (normal) {
    NSRect newFrame = [win frameRectForContentRect:content];
    newFrame.origin.x = NSMinX(oldFrame);
    newFrame.origin.y = NSMaxY(oldFrame) - NSHeight(newFrame);
    [win setFrame:newFrame display:win.isVisible];
  }
  if (self.decorated) setTitleBarTheme(win, self.titleBarTheme);
  else win.appearance = nil;
}
- (void)windowWillEnterFullScreen:(NSNotification *)n {
  (void)n;
  self.fullscreenTransition = YES;
}
- (void)finishFullscreenTransition {
  self.fullscreenTransition = NO;
  if (!quitting) {
    [self applyDecorations];
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
  }
}
- (void)windowDidEnterFullScreen:(NSNotification *)n {
  (void)n;
  [self finishFullscreenTransition];
}
- (void)windowWillExitFullScreen:(NSNotification *)n {
  (void)n;
  self.fullscreenTransition = YES;
}
- (void)windowDidExitFullScreen:(NSNotification *)n {
  (void)n;
  [self finishFullscreenTransition];
}
- (void)windowDidFailToEnterFullScreen:(NSWindow *)window {
  (void)window;
  [self finishFullscreenTransition];
}
- (void)windowDidFailToExitFullScreen:(NSWindow *)window {
  (void)window;
  [self finishFullscreenTransition];
}
- (BOOL)windowShouldClose:(id)sender {
  (void)sender;
  return quitting || !emit(self.ident, SP_CLOSING, nil, nil);
}
- (void)windowWillClose:(NSNotification *)n {
  if (self.dialog && self.dialog == NSApp.modalWindow)
    [NSApp abortModal];
  for (NSString *key in @[ @"canGoBack", @"canGoForward", @"pageZoom" ])
    [self.view removeObserver:self forKeyPath:key];
  (void)n;
  int i = self.ident;
  [self.view.configuration.userContentController
      removeScriptMessageHandlerForName:@"sharpite"];
  for (SPAssetPump *pump in self.assetPumps.objectEnumerator) [pump cancel];
  [self.assetPumps removeAllObjects];
  [self.assetRequests removeAllObjects];
  self.view.navigationDelegate = nil;
  self.window.contentView = nil;
  self.view = nil;
  [windows removeObjectForKey:@(i)];
  emit(i, SP_CLOSED, nil, nil);
}
- (void)webView:(WKWebView *)webView
    decidePolicyForNavigationAction:(WKNavigationAction *)action
                    decisionHandler:
                        (void (^)(WKNavigationActionPolicy))handler {
  (void)webView;
  if (!action.targetFrame) {
    handler(WKNavigationActionPolicyCancel);
    return;
  }
  if (action.targetFrame.mainFrame &&
      emit(self.ident, SP_NAVIGATING, action.request.URL.absoluteString, nil)) {
    handler(WKNavigationActionPolicyCancel);
    return;
  }
  handler(WKNavigationActionPolicyAllow);
}
- (void)webView:(WKWebView *)webView
    didCommitNavigation:(WKNavigation *)navigation {
  (void)navigation;
  emit(self.ident, SP_COMMITTED, webView.URL.absoluteString, nil);
}
- (void)webView:(WKWebView *)webView
    didFinishNavigation:(WKNavigation *)navigation {
  (void)navigation;
  emit(self.ident, SP_READY, webView.URL.absoluteString, nil);
}
- (void)reportLoadFailure:(NSError *)error kind:(int)kind {
  if (!quitting && windows[@(self.ident)] == self &&
      !([error.domain isEqualToString:NSURLErrorDomain] && error.code == NSURLErrorCancelled) &&
      !([error.domain isEqualToString:@"WebKitErrorDomain"] && error.code == 102))
    emit(self.ident, kind, error.localizedDescription, nil);
}
- (void)webView:(WKWebView *)webView
    didFailNavigation:(WKNavigation *)navigation withError:(NSError *)error {
  (void)webView; (void)navigation;
  [self reportLoadFailure:error kind:SP_LOAD_FAILED];
}
- (void)webView:(WKWebView *)webView
    didFailProvisionalNavigation:(WKNavigation *)navigation withError:(NSError *)error {
  (void)webView; (void)navigation;
  [self reportLoadFailure:error kind:SP_PROVISIONAL_FAILED];
}
- (void)webViewWebContentProcessDidTerminate:(WKWebView *)webView {
  (void)webView;
  if (!quitting && windows[@(self.ident)] == self)
    emit(self.ident, SP_PROCESS_LOST, @"WebKit web process terminated", nil);
}
- (void)userContentController:(WKUserContentController *)controller
      didReceiveScriptMessage:(WKScriptMessage *)message {
  (void)controller;
  if (!message.frameInfo.mainFrame ||
      ![message.body isKindOfClass:NSString.class])
    return;
  NSURL *sender = message.frameInfo.request.URL;
  NSURL *current = self.view.URL;
  if (!sender || !current ||
      ![sender.absoluteString isEqualToString:current.absoluteString])
    return;
  emit(self.ident, SP_MESSAGE, message.body, sender.absoluteString);
}
@end
@interface SPMenu : NSObject
@property int ident;
@property int kind;
- (void)click:(NSMenuItem *)item;
@end
@implementation SPMenu
- (void)click:(NSMenuItem *)item {
  emit(self.ident, self.kind,
       [NSString stringWithFormat:@"%ld", (long)item.tag], nil);
}
@end
static NSMenu *buildMenu(int windowId, const char *text, int kind) {
  NSMenu *root = [[NSMenu alloc] initWithTitle:@""];
  root.autoenablesItems = NO;
  NSMutableArray<NSMenu *> *levels = [NSMutableArray arrayWithObject:root];
  SPMenu *target = [SPMenu new];
  target.ident = windowId;
  target.kind = kind;
  objc_setAssociatedObject(root, @selector(click:), target,
                           OBJC_ASSOCIATION_RETAIN_NONATOMIC);
  NSArray *lines = [str(text) componentsSeparatedByString:@"\n"];
  for (NSUInteger i = 0; i < lines.count; i++) {
    NSString *line = lines[i];
    if (!line.length && i + 1 == lines.count)
      break;
    NSArray *parts = [line componentsSeparatedByString:@"\t"];
    BOOL structured = parts.count >= 5;
    NSInteger depth = structured ? [parts[0] integerValue] : 0,
              flags = structured ? [parts[1] integerValue]
                                 : ([line isEqualToString:@"-"] ? 1 : 0),
              mods = structured ? [parts[2] integerValue] : 0;
    if (depth < 0 || depth >= (NSInteger)levels.count || depth > 31)
      continue;
    while (levels.count > (NSUInteger)depth + 1)
      [levels removeLastObject];
    if (flags & 1) {
      [levels[depth] addItem:NSMenuItem.separatorItem];
      continue;
    }
    NSString *label = structured ? parts[4] : line,
             *key = structured ? [parts[3] lowercaseString] : @"";
    if ([key hasPrefix:@"f"] && key.length > 1) {
      NSInteger f = [[key substringFromIndex:1] integerValue];
      if (f >= 1 && f <= 24) {
        unichar c = NSF1FunctionKey + f - 1;
        key = [NSString stringWithCharacters:&c length:1];
      }
    }
    NSMenuItem *item =
        [[NSMenuItem alloc] initWithTitle:label
                                   action:(flags & 2) ? NULL : @selector(click:)
                            keyEquivalent:key.length == 1 ? key : @""];
    item.tag = i;
    item.target = target;
    item.enabled = !(flags & 16);
    item.state = (flags & 4) && (flags & 8) ? NSControlStateValueOn
                                            : NSControlStateValueOff;
    NSEventModifierFlags mask = 0;
    if (mods & 1)
      mask |= NSEventModifierFlagOption;
    if (mods & 2)
      mask |= NSEventModifierFlagControl;
    if (mods & 4)
      mask |= NSEventModifierFlagShift;
    if (mods & 8)
      mask |= NSEventModifierFlagCommand;
    item.keyEquivalentModifierMask = mask;
    [levels[depth] addItem:item];
    if (flags & 2) {
      NSMenu *sub = [[NSMenu alloc] initWithTitle:label];
      sub.autoenablesItems = NO;
      item.submenu = sub;
      [levels addObject:sub];
    }
  }
  return root;
}
static NSMenu *makeMenu(int windowId, const char *text) {
  return buildMenu(windowId, text, SP_MENU);
}
SP int sp_context_menu(int windowId, const char *text) {
  SPWindow *w = windows[@(windowId)];
  if (!w)
    return 0;
  NSMenu *menu = buildMenu(windowId, text, SP_CONTEXT);
  [menu popUpMenuPositioningItem:nil
                      atLocation:[w.view
                                     convertPoint:
                                         w.window
                                             .mouseLocationOutsideOfEventStream
                                         fromView:nil]
                          inView:w.view];
  return 1;
}
SP int sp_supports_upload(void) { return 1; }
@interface SPAuthentication : NSObject
@property(nonatomic, strong) LAContext *context;
@property(atomic) int result;
@end
@implementation SPAuthentication
@end

static LAPolicy authenticationPolicy(int credentials) {
  return credentials ? LAPolicyDeviceOwnerAuthentication : LAPolicyDeviceOwnerAuthenticationWithBiometrics;
}

SP int sp_mac_auth_status(int credentials, int *touch_id) {
  LAContext *context = [LAContext new];
  NSError *error = nil;
  BOOL available = [context canEvaluatePolicy:authenticationPolicy(credentials) error:&error];
  *touch_id = context.biometryType == LABiometryTypeTouchID;
  if (available) return 0;
  if (![error.domain isEqualToString:LAErrorDomain]) return 1;
  switch (error.code) {
  case LAErrorBiometryNotEnrolled: return 2;
  case LAErrorBiometryLockout: return 3;
  case LAErrorPasscodeNotSet: return 4;
  default: return 1;
  }
}

SP void *sp_mac_auth_start(int credentials, const char *reason, const char *cancel_title) {
  if (!NSApp.active || !reason || !*reason) return NULL;
  LAContext *context = [LAContext new];
  LAPolicy policy = authenticationPolicy(credentials);
  if (![context canEvaluatePolicy:policy error:NULL]) return NULL;
  if (cancel_title && *cancel_title) context.localizedCancelTitle = str(cancel_title);
  if (!credentials) context.localizedFallbackTitle = @"";
  SPAuthentication *request = [SPAuthentication new];
  request.context = context;
  __weak SPAuthentication *weakRequest = request;
  [context evaluatePolicy:policy localizedReason:str(reason) reply:^(BOOL success, NSError *error) {
    int result = 4;
    if (success) result = 1;
    else if ([error.domain isEqualToString:LAErrorDomain]) {
      switch (error.code) {
      case LAErrorUserCancel:
      case LAErrorUserFallback:
      case LAErrorSystemCancel:
      case LAErrorAppCancel: result = 2; break;
      case LAErrorAuthenticationFailed: result = 3; break;
      default: break;
      }
    }
    weakRequest.result = result;
  }];
  return (__bridge_retained void *)request;
}

SP int sp_mac_auth_result(void *request) {
  return [(__bridge SPAuthentication *)request result];
}

SP void sp_mac_auth_release(void *request) {
  @autoreleasepool {
    SPAuthentication *owned = (__bridge_transfer SPAuthentication *)request;
    [owned.context invalidate];
  }
}

SP int sp_init(sp_event_fn e, sp_asset_fn a, sp_upload_fn upload) {
  if (!e || !a || !upload || !NSThread.isMainThread)
    return 0;
  events = e;
  assets = a;
  uploads = upload;
  windows = [NSMutableDictionary new];
  [NSApplication sharedApplication];
  dockDelegate = [SPDockDelegate new];
  dockDelegate.previous = NSApp.delegate;
  NSApp.delegate = dockDelegate;
  [NSDistributedNotificationCenter.defaultCenter
      addObserverForName:@"AppleInterfaceThemeChangedNotification"
                  object:nil
                   queue:NSOperationQueue.mainQueue
              usingBlock:^(NSNotification *note) {
                (void)note;
                if (!quitting)
                  emit(0, SP_THEME_CHANGED, sp_theme() ? @"dark" : @"light",
                       nil);
              }];
  [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
  urlHandler = [SPURLHandler new];
  [NSAppleEventManager.sharedAppleEventManager
      setEventHandler:urlHandler
          andSelector:@selector(openURL:reply:)
        forEventClass:kInternetEventClass
           andEventID:kAEGetURL];
  [NSApp finishLaunching];
  // Dispatch launch events already queued by Launch Services before the first
  // webview is created. Later URL events are delivered by the normal loop.
  for (int i = 0; i < 64; i++) {
    NSEvent *event = [NSApp nextEventMatchingMask:NSEventMaskAny
                                        untilDate:NSDate.distantPast
                                           inMode:NSDefaultRunLoopMode
                                          dequeue:YES];
    if (!event)
      break;
    [NSApp sendEvent:event];
  }
  mouseMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:(NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp)
      handler:^NSEvent *(NSEvent *event) {
        lastMouseDown = event.type == NSEventTypeLeftMouseDown ? event : nil;
        return event;
      }];
  return 1;
}
SP void sp_app_icon(const char *entry_path, const void *image, int length) {
  (void)entry_path;
  NSDictionary *info = NSBundle.mainBundle.infoDictionary;
  if (info[@"CFBundleIconFile"] || info[@"CFBundleIconName"] || info[@"CFBundleIcons"])
    return;
  NSData *data = [NSData dataWithBytes:image length:length];
  NSImage *icon = [[NSImage alloc] initWithData:data];
  if (icon)
    NSApp.applicationIconImage = icon;
}
SP int sp_app_icon_file(const char *path) {
  if (!path)
    return 0;
  NSString *file = str(path);
  if (!file.isAbsolutePath ||
      [file.pathExtension caseInsensitiveCompare:@"png"] != NSOrderedSame)
    return 0;
  NSImage *icon = [[NSImage alloc] initWithContentsOfFile:file];
  if (!icon || !icon.isValid)
    return 0;
  NSApp.applicationIconImage = icon;
  return 1;
}
static int setTitleBarTheme(NSWindow *window, int theme) {
  if (!(window.styleMask & NSWindowStyleMaskTitled) ||
      theme < SP_THEME_SYSTEM || theme > SP_THEME_DARK)
    return 0;
  if (@available(macOS 10.14, *)) {
    window.appearance = theme == SP_THEME_SYSTEM ? nil :
        [NSAppearance appearanceNamed:(theme == SP_THEME_DARK ?
            NSAppearanceNameDarkAqua : NSAppearanceNameAqua)];
    return 1;
  }
  return 0;
}
SP int sp_create_window(int windowId, const char *title, int width, int height,
                        const char *url, const char *init_js, int transparent,
                        int borderless, const char *profile, int titleBarTheme) {
  if (!windows || windowId <= 0 || windows[@(windowId)])
    return 0;
  NSURL *u = [NSURL URLWithString:str(url)];
  if (!u)
    return 0;
  SPWindow *w = [SPWindow new];
  w.ident = windowId;
  WKWebViewConfiguration *config = [WKWebViewConfiguration new];
  if (profile && *profile) {
    for (const unsigned char *p = (const unsigned char *)profile; *p; p++)
      if (!((*p >= 'a' && *p <= 'z') || (*p >= 'A' && *p <= 'Z') ||
            (*p >= '0' && *p <= '9')))
        return 0;
    unsigned char digest[CC_SHA256_DIGEST_LENGTH];
    CC_SHA256(profile, (CC_LONG)strlen(profile), digest);
    NSString *uuidText = [NSString
        stringWithFormat:@"%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%"
                         @"02x%02x%02x%02x%02x",
                         digest[0], digest[1], digest[2], digest[3], digest[4],
                         digest[5], digest[6], digest[7], digest[8], digest[9],
                         digest[10], digest[11], digest[12], digest[13],
                         digest[14], digest[15]];
    NSUUID *uuid = [[NSUUID alloc] initWithUUIDString:uuidText];
    if (@available(macOS 14.0, *))
      config.websiteDataStore =
          [WKWebsiteDataStore dataStoreForIdentifier:uuid];
    else
      return 0;
  }
  [config setURLSchemeHandler:w forURLScheme:@"sharpite"];
  [config setURLSchemeHandler:w forURLScheme:@"sharpite-asset"];
  for (NSString *scheme in resource_schemes)
    [config setURLSchemeHandler:w forURLScheme:scheme];
  [config.userContentController addScriptMessageHandler:w name:@"sharpite"];
  if (init_js) {
    WKUserScript *script = [[WKUserScript alloc]
          initWithSource:str(init_js)
           injectionTime:WKUserScriptInjectionTimeAtDocumentStart
        forMainFrameOnly:YES];
    [config.userContentController addUserScript:script];
  }
  w.view = [[SPWebView alloc] initWithFrame:NSMakeRect(0, 0, width, height)
                              configuration:config];
  ((SPWebView *)w.view).windowId = windowId;
  w.view.navigationDelegate = w;
  for (NSString *key in @[ @"canGoBack", @"canGoForward", @"pageZoom" ])
    [w.view addObserver:w forKeyPath:key options:0 context:NULL];
  if (transparent) {
    // Public API affects the area underneath the page; WebKit does not expose
    // a public macOS API to disable its own page background drawing.
    if (@available(macOS 12.0, *))
      w.view.underPageBackgroundColor = NSColor.clearColor;
  }
  BOOL isNotch = SPNotchPrepared(windowId);
  w.window = isNotch ? SPNotchCreate(windowId, NSMakeRect(0, 0, width, height)) : [[SPNativeWindow alloc]
      initWithContentRect:NSMakeRect(0, 0, width, height)
                styleMask:(borderless ? (NSWindowStyleMaskBorderless | NSWindowStyleMaskResizable | NSWindowStyleMaskMiniaturizable) :
                           (NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                            NSWindowStyleMaskResizable | NSWindowStyleMaskMiniaturizable))
                  backing:NSBackingStoreBuffered
                    defer:NO];
  if (!w.window) {
    for (NSString *key in @[ @"canGoBack", @"canGoForward", @"pageZoom" ])
      [w.view removeObserver:w forKeyPath:key];
    [config.userContentController removeScriptMessageHandlerForName:@"sharpite"];
    return 0;
  }
  w.window.releasedWhenClosed = NO;
  if (transparent) {
    w.window.opaque = NO;
    w.window.backgroundColor = NSColor.clearColor;
  }
  w.window.title = str(title);
  w.decorated = !borderless;
  w.titleBarTheme = titleBarTheme;
  setTitleBarTheme(w.window, w.titleBarTheme);
  w.window.contentView = w.view;
  w.window.delegate = w;
  windows[@(windowId)] = w;
  if (isNotch) SPNotchAttach(w);
  else {
    [w.window center];
    [w.window makeKeyAndOrderFront:nil];
  }
  [w.view loadRequest:[NSURLRequest requestWithURL:u]];
  return 1;
}
SP void sp_send(int windowId, const char *message) {
  SPWindow *w = windows[@(windowId)];
  if (!w || !message)
    return;
  NSData *json =
      [NSJSONSerialization dataWithJSONObject:@[ str(message) ]
                                      options:NSJSONWritingFragmentsAllowed
                                        error:nil];
  NSString *array = [[NSString alloc] initWithData:json
                                          encoding:NSUTF8StringEncoding];
  NSString *script = [NSString
      stringWithFormat:@"globalThis.__sharpiteReceive(%@ [0])", array];
  [w.view evaluateJavaScript:script completionHandler:nil];
}
SP void sp_run(void) {
  [NSApp activateIgnoringOtherApps:YES];
  [NSApp run];
}
SP void sp_wake(void) {
  dispatch_async(dispatch_get_main_queue(), ^{
    emit(0, SP_WAKE, nil, nil);
  });
}
SP void sp_quit(void) {
  quitting = YES;
  stopHotKeys();
  stopDockTimer();
  if (dockView) {
    NSApp.dockTile.contentView = previousDockView;
    [NSApp.dockTile display];
    dockView = nil;
    previousDockView = nil;
  }
  if (NSApp.delegate == dockDelegate)
    NSApp.delegate = dockDelegate.previous;
  dockDelegate = nil;
  [NSAppleEventManager.sharedAppleEventManager
      removeEventHandlerForEventClass:kInternetEventClass
                           andEventID:kAEGetURL];
  urlHandler = nil;
  if (mouseMonitor) { [NSEvent removeMonitor:mouseMonitor]; mouseMonitor = nil; }
  lastMouseDown = nil;
  for (SPWindow *w in windows.allValues.copy)
    [w.window close];
  if (tray) {
    [NSStatusBar.systemStatusBar removeStatusItem:tray];
    tray = nil;
  }
  events = NULL;
  assets = NULL;
  uploads = NULL;
  asset_request = NULL;
  asset_cancel = NULL;
  resource_schemes = nil;
  [NSApp stop:nil];
  NSEvent *event = [NSEvent otherEventWithType:NSEventTypeApplicationDefined
                                      location:NSZeroPoint
                                 modifierFlags:0
                                     timestamp:0
                                  windowNumber:0
                                       context:nil
                                       subtype:0
                                         data1:0
                                         data2:0];
  [NSApp postEvent:event atStart:NO];
}
SP void sp_show(int windowId) {
  SPWindow *w = windows[@(windowId)];
  if (SPNotchIsWindow(w)) {
    if (sp_notch_show(windowId)) emit(windowId, SP_WINDOW_CHANGED, nil, nil);
    return;
  }
  [w.window makeKeyAndOrderFront:nil];
  emit(windowId, SP_WINDOW_CHANGED, nil, nil);
  [NSApp activateIgnoringOtherApps:YES];
}
SP void sp_hide(int windowId) {
  SPWindow *w = windows[@(windowId)];
  if (SPNotchIsWindow(w)) {
    if (sp_notch_hide(windowId)) emit(windowId, SP_WINDOW_CHANGED, nil, nil);
    return;
  }
  [w.window orderOut:nil];
  if (w)
    emit(windowId, SP_WINDOW_CHANGED, nil, nil);
}
SP void sp_close(int windowId) {
  SPWindow *w = windows[@(windowId)];
  if (w && [w windowShouldClose:w.window])
    [w.window close];
}
SP void sp_window_action(int windowId, int action) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting || SPNotchIsWindow(w)) return;
  NSWindow *window = w.window;
  switch (action) {
  case SP_DRAG:
    if (lastMouseDown && lastMouseDown.window == window &&
        (NSEvent.pressedMouseButtons & 1) &&
        NSProcessInfo.processInfo.systemUptime - lastMouseDown.timestamp < 1.0) {
      NSEvent *event = lastMouseDown;
      lastMouseDown = nil;
      [window performWindowDragWithEvent:event];
    }
    break;
  case SP_MINIMIZE: [window miniaturize:nil]; break;
  case SP_MAXIMIZE: if (!window.isZoomed) [window zoom:nil]; break;
  case SP_RESTORE:
    if (window.isMiniaturized) [window deminiaturize:nil];
    if (window.isZoomed) [window zoom:nil];
    break;
  case SP_TOGGLE_MAXIMIZE: [window zoom:nil]; break;
  default: break;
  }
}
SP void sp_reload(int windowId) {
  SPWindow *w = windows[@(windowId)];
  [w.view reload];
}
SP int sp_tray(const char *tooltip, const char *icon_path, const char *menu) {
  if (!tray)
    tray = [NSStatusBar.systemStatusBar
        statusItemWithLength:NSVariableStatusItemLength];
  tray.button.toolTip = str(tooltip);
  NSImage *image = icon_path && *icon_path
                       ? [[NSImage alloc] initWithContentsOfFile:str(icon_path)]
                       : [NSApp.applicationIconImage copy];
  if (!icon_path || !*icon_path)
    image.size = NSMakeSize(18, 18);
  tray.button.image = image;
  tray.menu = makeMenu(0, menu);
  return tray != nil;
}
SP int sp_menu(int windowId, const char *menu) {
  if (!windows[@(windowId)])
    return 0;
  NSMenu *root = [[NSMenu alloc] initWithTitle:@""];
  NSMenuItem *item = [[NSMenuItem alloc] initWithTitle:@""
                                                action:nil
                                         keyEquivalent:@""];
  item.submenu = makeMenu(windowId, menu);
  [root addItem:item];
  SPWindow *owner = windows[@(windowId)];
  owner.menu = root;
  if (owner.window.isKeyWindow)
    NSApp.mainMenu = root;
  return 1;
}
SP int sp_notify(const char *title, const char *body) {
  UNUserNotificationCenter *c =
      UNUserNotificationCenter.currentNotificationCenter;
  UNMutableNotificationContent *content = [UNMutableNotificationContent new];
  content.title = str(title);
  content.body = str(body);
  [c addNotificationRequest:[UNNotificationRequest
                                requestWithIdentifier:NSUUID.UUID.UUIDString
                                              content:content
                                              trigger:nil]
      withCompletionHandler:nil];
  return SP_NOTIFICATION_SUBMITTED;
}
SP void sp_alert(int windowId, const char *title, const char *body) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting || w.dialog)
    return;
  NSAlert *alert = [NSAlert new];
  alert.messageText = str(title);
  alert.informativeText = str(body);
  w.dialog = alert.window;
  [alert runModal];
  w.dialog = nil;
}
SP void sp_pick_file(int windowId, void *ctx, sp_reply_fn reply) {
  sp_dialog_ex(windowId, SP_OPEN_FILE, "Open", NULL, NULL, NULL, ctx, reply);
}
// AppKit enforces interactive limits but setContentSize: can bypass them.
static NSSize constrainedContentSize(NSWindow *window, NSSize requested) {
  const NSSize minimum = window.contentMinSize;
  const NSSize maximum = window.contentMaxSize;
  return NSMakeSize(MIN(MAX(requested.width, minimum.width), maximum.width),
                    MIN(MAX(requested.height, minimum.height), maximum.height));
}

SP int sp_set_size_constraints(int windowId, int min_width, int min_height,
                              int max_width, int max_height) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting || SPNotchIsWindow(w))
    return 0;
  NSWindow *win = w.window;
  const NSSize minimum = NSMakeSize(min_width, min_height);
  const NSSize maximum = NSMakeSize(max_width ? max_width : CGFLOAT_MAX,
                                    max_height ? max_height : CGFLOAT_MAX);
  win.contentMinSize = NSZeroSize;
  win.contentMaxSize = maximum;
  win.contentMinSize = minimum;
  if (!(win.styleMask & NSWindowStyleMaskFullScreen) && !win.isZoomed && !win.isMiniaturized) {
    NSSize size = [win contentRectForFrameRect:win.frame].size;
    const NSSize clamped = constrainedContentSize(win, size);
    if (!NSEqualSizes(size, clamped))
      [win setContentSize:clamped];
  }
  return 1;
}
SP int sp_control(int windowId, int command, int a, int b, const char *text) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting)
    return 0;
  NSWindow *win = w.window;
  if (SPNotchIsWindow(w)) {
    switch (command) {
    case SP_SIZE: case SP_POSITION: case SP_CENTER: case SP_TOPMOST:
    case SP_RESIZABLE: case SP_DECORATIONS: case SP_FULLSCREEN:
    case SP_MIN_SIZE: case SP_MAX_SIZE:
      return 0;
    case SP_FOCUS:
      if (!win.visible) return 0;
      [win makeKeyWindow];
      [win makeFirstResponder:w.view];
      return 1;
    default: break;
    }
  }
  switch (command) {
  case SP_TITLE:
    win.title = str(text);
    break;
  case SP_SIZE:
    [win setContentSize:constrainedContentSize(win, NSMakeSize(a, b))];
    break;
  case SP_POSITION:
    [win
        setFrameTopLeftPoint:NSMakePoint(
                                 a, NSMaxY(NSScreen.screens.firstObject.frame) -
                                        b)];
    break;
  case SP_CENTER:
    [win center];
    break;
  case SP_FOCUS:
    [win makeKeyAndOrderFront:nil];
    [NSApp activateIgnoringOtherApps:YES];
    break;
  case SP_TOPMOST:
    win.level = a ? NSFloatingWindowLevel : NSNormalWindowLevel;
    break;
  case SP_RESIZABLE:
    if (a)
      win.styleMask |= NSWindowStyleMaskResizable;
    else
      win.styleMask &= ~NSWindowStyleMaskResizable;
    break;
  case SP_DECORATIONS:
    if (a != 0 && a != 1)
      return 0;
    if (w.decorated != !!a) {
      w.decorated = !!a;
      // AppKit controls the fullscreen surface. Apply the request to its normal frame.
      [w applyDecorations];
      emit(windowId, SP_WINDOW_CHANGED, nil, nil);
    }
    break;
  case SP_DECORATIONS_QUERY:
    return w.decorated ? 1 : 2;
  case SP_FULLSCREEN:
    if (!!(win.styleMask & NSWindowStyleMaskFullScreen) != !!a)
      [win toggleFullScreen:nil];
    break;
  case SP_MIN_SIZE:
    win.contentMinSize = NSMakeSize(a, b);
    break;
  case SP_MAX_SIZE:
    win.contentMaxSize =
        a && b ? NSMakeSize(a, b) : NSMakeSize(CGFLOAT_MAX, CGFLOAT_MAX);
    break;
  case SP_ZOOM:
    w.view.pageZoom = a / 100.0;
    break;
  case SP_BACK:
    if (!w.view.canGoBack)
      return 0;
    [w.view goBack];
    break;
  case SP_FORWARD:
    if (!w.view.canGoForward)
      return 0;
    [w.view goForward];
    break;
  case SP_PRINT: {
    NSPrintOperation *op =
        [w.view printOperationWithPrintInfo:NSPrintInfo.sharedPrintInfo];
    [op runOperation];
    break;
  }
  default:
    return 0;
  }
  return 1;
}
SP int sp_placement_geometry(int windowId, int relative_to_tray, sp_placement_info *out) {
  SPWindow *w = windows[@(windowId)];
  NSArray<NSScreen *> *screens = NSScreen.screens;
  if (!w || !out || quitting || !screens.count || SPNotchIsWindow(w))
    return 0;

  NSRect icon = NSZeroRect;
  NSScreen *screen = w.window.screen ?: screens.firstObject;
  if (relative_to_tray) {
    NSStatusBarButton *button = tray.button;
    if (!tray.isVisible || !button.window.screen || NSIsEmptyRect(button.bounds))
      return 0;
    screen = button.window.screen;
    icon = [button.window convertRectToScreen:[button convertRect:button.bounds toView:nil]];
  }
  NSRect work = screen.visibleFrame;
  NSRect frame = w.window.frame;
  if (NSIsEmptyRect(work) || NSIsEmptyRect(frame))
    return 0;
  CGFloat top = NSMaxY(screens.firstObject.frame);
  *out = (sp_placement_info){{(int)NSMinX(work), (int)(top - NSMaxY(work)),
                             (int)NSWidth(work), (int)NSHeight(work)},
                            {(int)NSMinX(icon), (int)(top - NSMaxY(icon)),
                             (int)NSWidth(icon), (int)NSHeight(icon)},
                            (int)NSWidth(frame), (int)NSHeight(frame), 0, 0};
  return 1;
}
SP int sp_displays(int windowId, void *ctx, sp_display_fn reply) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting)
    return 0;
  NSArray<NSScreen *> *screens = NSScreen.screens;
  CGFloat top = NSMaxY(screens.firstObject.frame);
  for (NSScreen *screen in screens) {
    NSRect r = screen.frame, work = screen.visibleFrame;
    sp_display_info info = {(int)NSMinX(r),
                            (int)(top - NSMaxY(r)),
                            (int)NSWidth(r),
                            (int)NSHeight(r),
                            (int)NSMinX(work),
                            (int)(top - NSMaxY(work)),
                            (int)NSWidth(work),
                            (int)NSHeight(work),
                            (int)(screen.backingScaleFactor * 100),
                            screen == screens.firstObject,
                            screen == w.window.screen};
    reply(ctx, screen.localizedName.UTF8String, &info);
  }
  return 1;
}
SP int sp_inspect(int windowId, sp_window_info *out) {
  SPWindow *w = windows[@(windowId)];
  if (!w || !out)
    return 0;
  memset(out, 0, sizeof(*out));
  NSWindow *win = w.window;
  NSRect frame = win.frame, content = [win contentRectForFrameRect:frame];
  out->x = (int)frame.origin.x;
  out->y = (int)(NSMaxY(NSScreen.screens.firstObject.frame) - NSMaxY(frame));
  out->width = (int)content.size.width;
  out->height = (int)content.size.height;
  out->visible = win.isVisible;
  out->focused = win.isKeyWindow;
  out->minimized = win.isMiniaturized;
  out->maximized = win.isZoomed;
  out->fullscreen = !!(win.styleMask & NSWindowStyleMaskFullScreen);
  out->topmost = win.level == NSFloatingWindowLevel;
  out->resizable = !!(win.styleMask & NSWindowStyleMaskResizable);
  out->zoom = (int)(w.view.pageZoom * 100 + 0.5);
  out->can_back = w.view.canGoBack;
  out->can_forward = w.view.canGoForward;
  return 1;
}
SP void sp_dialog_ex(int windowId, int kind, const char *title, const char *text,
                     const char *directory, const char *extensions,
                     void *ctx, sp_reply_fn reply) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting || w.dialog) {
    reply(ctx, 500, NULL, NULL, 0);
    return;
  }
  if (kind == SP_CONFIRM) {
    NSAlert *alert = [NSAlert new];
    alert.messageText = str(title);
    alert.informativeText = str(text);
    [alert addButtonWithTitle:@"OK"];
    [alert addButtonWithTitle:@"Cancel"];
    w.dialog = alert.window;
    NSModalResponse response = [alert runModal];
    w.dialog = nil;
    reply(ctx, response == NSAlertFirstButtonReturn ? 200 : 204, NULL, NULL, 0);
    return;
  }
  if (kind < SP_OPEN_FILES || kind > SP_OPEN_FOLDERS) {
    reply(ctx, 500, NULL, NULL, 0);
    return;
  }
  BOOL folders = kind == SP_OPEN_FOLDER || kind == SP_OPEN_FOLDERS;
  NSSavePanel *panel;
  if (kind == SP_SAVE_FILE) {
    panel = NSSavePanel.savePanel;
    if (text)
      panel.nameFieldStringValue = str(text);
  } else {
    NSOpenPanel *open = NSOpenPanel.openPanel;
    open.canChooseFiles = kind == SP_OPEN_FILES || kind == SP_OPEN_FILE;
    open.canChooseDirectories = folders;
    open.allowsMultipleSelection = kind == SP_OPEN_FILES || kind == SP_OPEN_FOLDERS;
    panel = open;
  }
  if (directory && *directory) {
    NSString *folder = str(directory);
    BOOL isDirectory = NO;
    if ([NSFileManager.defaultManager fileExistsAtPath:folder isDirectory:&isDirectory] && isDirectory)
      panel.directoryURL = [NSURL fileURLWithPath:folder isDirectory:YES];
  }
  if (!folders && extensions && *extensions) {
    NSArray<NSString *> *parts = [str(extensions) componentsSeparatedByString:@","];
    if (@available(macOS 11.0, *)) {
      NSMutableArray<UTType *> *types = [NSMutableArray array];
      for (NSString *extension in parts) {
        UTType *type = [UTType typeWithFilenameExtension:extension];
        if (type)
          [types addObject:type];
      }
      if (types.count)
        panel.allowedContentTypes = types;
    } else {
      panel.allowedFileTypes = parts;
    }
  }
  panel.title = str(title);
  w.dialog = panel;
  NSModalResponse response = [panel runModal];
  w.dialog = nil;
  if (response != NSModalResponseOK) {
    reply(ctx, 204, NULL, NULL, 0);
    return;
  }
  NSArray<NSURL *> *urls =
      kind == SP_SAVE_FILE ? @[ panel.URL ] : ((NSOpenPanel *)panel).URLs;
  for (NSURL *url in urls) {
    const char *path = url.path.UTF8String;
    if (path)
      reply(ctx, 200, "text/plain", path, (int)strlen(path));
    else
      reply(ctx, 500, NULL, NULL, 0);
  }
}
SP void sp_dialog(int windowId, int kind, const char *title, const char *text,
                  void *ctx, sp_reply_fn reply) {
  sp_dialog_ex(windowId, kind, title, text, NULL, NULL, ctx, reply);
}
SP void sp_clipboard_read(void *ctx, sp_reply_fn reply) {
  NSString *value =
      [NSPasteboard.generalPasteboard stringForType:NSPasteboardTypeString];
  const char *text = value.UTF8String;
  if (text)
    reply(ctx, 200, "text/plain", text, (int)strlen(text));
  else
    reply(ctx, 204, NULL, NULL, 0);
}
SP int sp_clipboard_write(const char *text) {
  NSPasteboard *p = NSPasteboard.generalPasteboard;
  [p clearContents];
  return !text || [p setString:str(text) forType:NSPasteboardTypeString];
}
SP int sp_clipboard_write_formats(const char *text, const char *html, int sensitive) {
  if (!text || (!html && !sensitive))
    return 0;
  NSPasteboardItem *item = [NSPasteboardItem new];
  if (sensitive && ![item setData:[NSData data] forType:@"org.nspasteboard.ConcealedType"])
    return 0;
  if (html && ![item setString:str(html) forType:NSPasteboardTypeHTML])
    return 0;
  if (![item setString:str(text) forType:NSPasteboardTypeString])
    return 0;
  NSPasteboard *p = NSPasteboard.generalPasteboard;
  [p clearContents];
  return [p writeObjects:@[item]];
}

static CGImageRef sp_clipboard_decode_image(NSData *data) {
  if (!data.length || data.length > 2 * SP_CLIPBOARD_IMAGE_LIMIT)
    return NULL;
  NSDictionary *options = @{(__bridge NSString *)kCGImageSourceShouldCache: @NO};
  CGImageSourceRef source = CGImageSourceCreateWithData((__bridge CFDataRef)data,
                                                       (__bridge CFDictionaryRef)options);
  if (!source)
    return NULL;
  NSDictionary *size = CFBridgingRelease(CGImageSourceCopyPropertiesAtIndex(source, 0, NULL));
  unsigned long long width = [size[(__bridge NSString *)kCGImagePropertyPixelWidth] unsignedLongLongValue];
  unsigned long long height = [size[(__bridge NSString *)kCGImagePropertyPixelHeight] unsignedLongLongValue];
  CGImageRef image = NULL;
  if (width <= INT_MAX && height <= INT_MAX && sp_clipboard_image_size((int)width, (int)height))
    image = CGImageSourceCreateImageAtIndex(source, 0, (__bridge CFDictionaryRef)options);
  CFRelease(source);
  return image;
}

// Keep straight-alpha components intact when ImageIO already gives us sRGB RGBA8.
static int sp_clipboard_reply_rgba(CGImageRef image, CGColorSpaceRef srgb, int width, int height,
                                    int length, void *ctx, sp_clipboard_image_reply_fn reply) {
  CGColorSpaceRef source = CGImageGetColorSpace(image);
  CGBitmapInfo info = CGImageGetBitmapInfo(image);
  CGBitmapInfo order = info & kCGBitmapByteOrderMask;
  size_t stride = CGImageGetBytesPerRow(image);
  size_t row = (size_t)width * 4;
  CGDataProviderRef provider = CGImageGetDataProvider(image);
  if (!source || !CFEqual(srgb, source) || CGImageGetBitsPerComponent(image) != 8 ||
      CGImageGetBitsPerPixel(image) != 32 || CGImageGetAlphaInfo(image) != kCGImageAlphaLast ||
      (order != kCGBitmapByteOrderDefault && order != kCGBitmapByteOrder32Big) ||
      !provider || stride < row || stride > (size_t)SP_CLIPBOARD_IMAGE_LIMIT / height)
    return 0;
  CFDataRef bytes = CGDataProviderCopyData(provider);
  if (!bytes)
    return 0;
  int delivered = 0;
  if ((size_t)CFDataGetLength(bytes) >= stride * (height - 1) + row) {
    const unsigned char *pixels = CFDataGetBytePtr(bytes);
    if (stride == row) {
      reply(ctx, 1, width, height, pixels, length);
      delivered = 1;
    } else {
      unsigned char *rgba = malloc((size_t)length);
      if (rgba) {
        for (int y = 0; y < height; y++)
          memcpy(rgba + y * row, pixels + y * stride, row);
        reply(ctx, 1, width, height, rgba, length);
        free(rgba);
        delivered = 1;
      }
    }
  }
  CFRelease(bytes);
  return delivered;
}

static int sp_clipboard_draw_rgba(CGImageRef image, CGColorSpaceRef srgb, int width, int height,
                                    int length, void *ctx, sp_clipboard_image_reply_fn reply) {
  CGContextRef bitmap = CGBitmapContextCreate(NULL, (size_t)width, (size_t)height, 8,
                                               (size_t)width * 4, srgb,
                                               kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
  if (!bitmap)
    return 0;
  unsigned char *rgba = CGBitmapContextGetData(bitmap);
  if (rgba) {
    CGContextSetBlendMode(bitmap, kCGBlendModeCopy);
    CGContextDrawImage(bitmap, CGRectMake(0, 0, width, height), image);
    CGContextFlush(bitmap);
    for (int i = 0; i < length; i += 4) {
      unsigned alpha = rgba[i + 3];
      if (alpha > 0 && alpha < 255)
        for (int c = 0; c < 3; c++)
          rgba[i + c] = (unsigned char)MIN(255u, (rgba[i + c] * 255u + alpha / 2) / alpha);
    }
    reply(ctx, 1, width, height, rgba, length);
  }
  CGContextRelease(bitmap);
  return rgba != NULL;
}

SP void sp_clipboard_read_image(void *ctx, sp_clipboard_image_reply_fn reply) {
  @autoreleasepool {
    NSPasteboard *p = NSPasteboard.generalPasteboard;
    NSPasteboardType type = [p availableTypeFromArray:@[NSPasteboardTypePNG, NSPasteboardTypeTIFF,
        @"public.jpeg", @"com.microsoft.bmp", @"com.compuserve.gif", @"org.webmproject.webp"]];
    if (!type) {
      reply(ctx, p ? 0 : -1, 0, 0, NULL, 0);
      return;
    }
    CGImageRef image = sp_clipboard_decode_image([p dataForType:type]);
    if (!image) {
      reply(ctx, -1, 0, 0, NULL, 0);
      return;
    }
    size_t width = CGImageGetWidth(image);
    size_t height = CGImageGetHeight(image);
    int delivered = 0;
    int length = width <= INT_MAX && height <= INT_MAX
        ? sp_clipboard_image_size((int)width, (int)height) : 0;
    if (length) {
      CGColorSpaceRef srgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
      if (srgb) {
        delivered = sp_clipboard_reply_rgba(image, srgb, (int)width, (int)height, length, ctx, reply) ||
            sp_clipboard_draw_rgba(image, srgb, (int)width, (int)height, length, ctx, reply);
        CGColorSpaceRelease(srgb);
      }
    }
    CGImageRelease(image);
    if (!delivered)
      reply(ctx, -1, 0, 0, NULL, 0);
  }
}

static NSData *sp_clipboard_encode_image(CGImageRef image, CFStringRef type) {
  NSMutableData *data = [NSMutableData data];
  CGImageDestinationRef destination =
      CGImageDestinationCreateWithData((__bridge CFMutableDataRef)data, type, 1, NULL);
  if (!destination)
    return nil;
  CGImageDestinationAddImage(destination, image, NULL);
  BOOL encoded = CGImageDestinationFinalize(destination);
  CFRelease(destination);
  return encoded ? data : nil;
}

SP int sp_clipboard_write_image(int width, int height, const unsigned char *data, int length) {
  if (!data || length <= 0 || sp_clipboard_image_size(width, height) != length)
    return 0;
  @autoreleasepool {
    CFDataRef bytes = CFDataCreateWithBytesNoCopy(kCFAllocatorDefault, data, length, kCFAllocatorNull);
    if (!bytes)
      return 0;
    CGDataProviderRef provider = CGDataProviderCreateWithCFData(bytes);
    CFRelease(bytes);
    if (!provider)
      return 0;
    CGColorSpaceRef srgb = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGImageRef image = srgb
        ? CGImageCreate((size_t)width, (size_t)height, 8, 32, (size_t)width * 4, srgb,
                        kCGImageAlphaLast | kCGBitmapByteOrder32Big, provider, NULL, false,
                        kCGRenderingIntentDefault)
        : NULL;
    if (srgb)
      CGColorSpaceRelease(srgb);
    CGDataProviderRelease(provider);
    if (!image)
      return 0;

    NSData *png = sp_clipboard_encode_image(image, (__bridge CFStringRef)NSPasteboardTypePNG);
    NSData *tiff = png ? sp_clipboard_encode_image(image, (__bridge CFStringRef)NSPasteboardTypeTIFF) : nil;
    CGImageRelease(image);
    NSPasteboardItem *item = [NSPasteboardItem new];
    if (!png || ![item setData:png forType:NSPasteboardTypePNG])
      return 0;
    if (tiff)
      [item setData:tiff forType:NSPasteboardTypeTIFF];
    NSPasteboard *p = NSPasteboard.generalPasteboard;
    [p clearContents];
    return [p writeObjects:@[item]];
  }
}

SP int sp_open_url(const char *url) {
  NSURL *u = url ? [NSURL URLWithString:str(url)] : nil;
  return u && [NSWorkspace.sharedWorkspace openURL:u];
}
SP int sp_open_path(const char *path) {
  return path && [NSWorkspace.sharedWorkspace openURL:[NSURL fileURLWithPath:str(path)]];
}
SP int sp_reveal_paths(int count, const char *const *paths) {
  if (!paths || count < 1 || count > 64)
    return 0;
  NSMutableArray<NSURL *> *urls = [NSMutableArray arrayWithCapacity:(NSUInteger)count];
  for (int i = 0; i < count; i++) {
    if (!paths[i])
      return 0;
    [urls addObject:[NSURL fileURLWithPath:str(paths[i])]];
  }
  [NSWorkspace.sharedWorkspace activateFileViewerSelectingURLs:urls];
  return 1;
}
SP int sp_abi_version(void) { return SP_ABI_VERSION; }
SP int sp_theme(void) {
  if (@available(macOS 10.14, *))
    return [[NSApp.effectiveAppearance bestMatchFromAppearancesWithNames:@[
      NSAppearanceNameAqua, NSAppearanceNameDarkAqua
    ]] isEqualToString:NSAppearanceNameDarkAqua]
               ? 1
               : 0;
  return 0;
}
static const OSType hotKeySignature = 'SHpt';
static EventHandlerRef hotKeyHandler;
static UInt32 nextHotKeyToken;

@interface SPHotKey : NSObject
@property int index;
@property UInt32 token;
@property EventHotKeyRef reference;
@property BOOL pressed;
@end
@implementation SPHotKey
@end

static NSMutableDictionary<NSNumber *, SPHotKey *> *hotKeys;

static OSStatus hotKeyChanged(EventHandlerCallRef next, EventRef event, void *data) {
  (void)next;
  (void)data;
  EventHotKeyID identifier;
  UInt32 kind = GetEventKind(event);
  if (quitting ||
      (kind != kEventHotKeyPressed && kind != kEventHotKeyReleased) ||
      GetEventParameter(event, kEventParamDirectObject, typeEventHotKeyID, NULL,
                        sizeof(identifier), NULL, &identifier) != noErr ||
      identifier.signature != hotKeySignature)
    return eventNotHandledErr;
  SPHotKey *hotKey = hotKeys[@(identifier.id)];
  if (!hotKey) return eventNotHandledErr;
  BOOL pressed = kind == kEventHotKeyPressed;
  if (hotKey.pressed == pressed) return noErr;
  hotKey.pressed = pressed;
  emit(0, pressed ? SP_HOTKEY : SP_HOTKEY_RELEASED, [@(hotKey.index) stringValue], nil);
  return noErr;
}

static void stopHotKeys(void) {
  for (SPHotKey *hotKey in hotKeys.objectEnumerator)
    UnregisterEventHotKey(hotKey.reference);
  hotKeys = nil;
  if (hotKeyHandler) {
    RemoveEventHandler(hotKeyHandler);
    hotKeyHandler = NULL;
  }
}

static UInt32 letterHotKeyCode(char letter, UInt32 fallback) {
  TISInputSourceRef source = TISCopyCurrentKeyboardLayoutInputSource();
  if (!source) return fallback;
  CFDataRef data = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData);
  if (data) {
    const UCKeyboardLayout *layout = (const UCKeyboardLayout *)CFDataGetBytePtr(data);
    UInt32 keyboard = LMGetKbdType();
    for (UInt16 code = 0; code < 128; code++) {
      UInt32 dead = 0;
      UniCharCount length = 0;
      UniChar chars[4];
      if (UCKeyTranslate(layout, code, kUCKeyActionDown, 0, keyboard,
                         kUCKeyTranslateNoDeadKeysMask, &dead, 4, &length, chars) == noErr &&
          length == 1 && (chars[0] == letter || chars[0] == letter + ('a' - 'A'))) {
        fallback = code;
        break;
      }
    }
  }
  CFRelease(source);
  return fallback;
}

static BOOL hotKeyCode(const char *key, UInt32 *code) {
  static const UInt16 letters[] = {
      kVK_ANSI_A, kVK_ANSI_B, kVK_ANSI_C, kVK_ANSI_D, kVK_ANSI_E, kVK_ANSI_F,
      kVK_ANSI_G, kVK_ANSI_H, kVK_ANSI_I, kVK_ANSI_J, kVK_ANSI_K, kVK_ANSI_L,
      kVK_ANSI_M, kVK_ANSI_N, kVK_ANSI_O, kVK_ANSI_P, kVK_ANSI_Q, kVK_ANSI_R,
      kVK_ANSI_S, kVK_ANSI_T, kVK_ANSI_U, kVK_ANSI_V, kVK_ANSI_W, kVK_ANSI_X,
      kVK_ANSI_Y, kVK_ANSI_Z};
  static const UInt16 digits[] = {
      kVK_ANSI_0, kVK_ANSI_1, kVK_ANSI_2, kVK_ANSI_3, kVK_ANSI_4,
      kVK_ANSI_5, kVK_ANSI_6, kVK_ANSI_7, kVK_ANSI_8, kVK_ANSI_9};
  static const UInt16 functions[] = {
      kVK_F1, kVK_F2, kVK_F3, kVK_F4, kVK_F5, kVK_F6, kVK_F7, kVK_F8, kVK_F9,
      kVK_F10, kVK_F11, kVK_F12, kVK_F13, kVK_F14, kVK_F15, kVK_F16, kVK_F17,
      kVK_F18, kVK_F19, kVK_F20};
  if (!key[0]) return NO;
  if (!key[1]) {
    if (key[0] >= 'A' && key[0] <= 'Z')
      *code = letterHotKeyCode(key[0], letters[key[0] - 'A']);
    else if (key[0] >= '0' && key[0] <= '9')
      *code = digits[key[0] - '0'];
    else return NO;
    return YES;
  }
  if (key[0] != 'F' || key[1] < '1' || key[1] > '9') return NO;
  unsigned int number = key[1] - '0';
  if (key[2]) {
    if (key[2] < '0' || key[2] > '9' || key[3]) return NO;
    number = number * 10 + (key[2] - '0');
  }
  if (number > sizeof(functions) / sizeof(*functions)) return NO;
  *code = functions[number - 1];
  return YES;
}

SP int sp_hotkey(int index, int modifiers, const char *key) {
  if (!NSThread.isMainThread || !events || quitting || index < 0 || index > 0xbfff)
    return 0;
  SPHotKey *previous = nil;
  for (SPHotKey *hotKey in hotKeys.objectEnumerator) {
    if (hotKey.index == index) {
      previous = hotKey;
      break;
    }
  }
  if (!key) {
    if (!previous || UnregisterEventHotKey(previous.reference) != noErr) return 0;
    [hotKeys removeObjectForKey:@(previous.token)];
    return 1;
  }
  UInt32 code;
  if (previous || (modifiers & ~15) || !hotKeyCode(key, &code)) return 0;
  UInt32 nativeModifiers = ((modifiers & 1) ? optionKey : 0) |
                           ((modifiers & 2) ? controlKey : 0) |
                           ((modifiers & 4) ? shiftKey : 0) |
                           ((modifiers & 8) ? cmdKey : 0);
  EventTargetRef target = GetApplicationEventTarget();
  if (!target) return 0;
  if (!hotKeyHandler) {
    EventTypeSpec kinds[] = {
        {kEventClassKeyboard, kEventHotKeyPressed},
        {kEventClassKeyboard, kEventHotKeyReleased}};
    EventHandlerRef handler = NULL;
    if (InstallEventHandler(target, hotKeyChanged, 2, kinds, NULL, &handler) != noErr)
      return 0;
    hotKeyHandler = handler;
  }
  // Give each registration its own native token so a queued event for an old
  // registration cannot reach a new shortcut that uses the same managed index.
  do { nextHotKeyToken++; } while (hotKeys[@(nextHotKeyToken)]);
  EventHotKeyID event = {hotKeySignature, nextHotKeyToken};
  EventHotKeyRef reference = NULL;
  if (RegisterEventHotKey(code, nativeModifiers, event, target, kEventHotKeyNoOptions,
                         &reference) != noErr || !reference)
    return 0;
  SPHotKey *hotKey = [SPHotKey new];
  hotKey.index = index;
  hotKey.token = event.id;
  hotKey.reference = reference;
  if (!hotKeys) hotKeys = [NSMutableDictionary new];
  hotKeys[@(hotKey.token)] = hotKey;
  return 1;
}
SP int sp_extra(int windowId, int kind, int a, const char *text) {
  if (kind == SP_APP_ACTIONS)
    return setDockActions(text);
  SPWindow *w = windows[@(windowId)];
  if (!w)
    return 0;
  if (kind == SP_BACKDROP && SPNotchIsWindow(w)) return 0;
  switch (kind) {
  case SP_IGNORE_CURSOR_EVENTS:
    if (a != 0 && a != 1) return 0;
    w.window.ignoresMouseEvents = a;
    return 1;
  case SP_FOCUSABLE:
    if ((a != 0 && a != 1) || ![w.window isKindOfClass:[SPNativeWindow class]]) return 0;
    ((SPNativeWindow *)w.window).sharpiteFocusable = a;
    if (!a && w.window.isKeyWindow) [w.window resignKeyWindow];
    return 1;
  case SP_OWNER: {
    SPWindow *parent = windows[@(a)];
    NSWindow *owner = parent.window;
    if (a && (!owner || owner == w.window)) return 0;
    NSWindow *previous = w.window.parentWindow;
    if (previous != owner) {
      if (previous) [previous removeChildWindow:w.window];
      if (owner) [owner addChildWindow:w.window ordered:NSWindowAbove];
    }
    return w.window.parentWindow == owner;
  }
  case SP_PROGRESS:
  case SP_PROGRESS_PAUSED:
  case SP_PROGRESS_ERROR:
    if ((kind == SP_PROGRESS && (a < -2 || a > 100)) ||
        (kind != SP_PROGRESS && (a < 0 || a > 100)))
      return 0;
    if (kind == SP_PROGRESS && a == -1) {
      stopDockTimer();
      if (dockView) {
        NSApp.dockTile.contentView = previousDockView;
        dockView = nil;
        previousDockView = nil;
        [NSApp.dockTile display];
      }
      return 1;
    }
    if (!dockView) {
      previousDockView = NSApp.dockTile.contentView;
      dockView = [[SPDockView alloc] initWithFrame:NSMakeRect(0, 0, NSApp.dockTile.size.width, NSApp.dockTile.size.height)];
      NSApp.dockTile.contentView = dockView;
    }
    dockView.progress = a;
    dockView.state = kind == SP_PROGRESS_ERROR ? 2 : kind == SP_PROGRESS_PAUSED ? 1 : 0;
    if (a == -2 && !dockTimer) {
      dockTimer = [NSTimer scheduledTimerWithTimeInterval:.05 repeats:YES block:^(NSTimer *timer) {
        (void)timer;
        dockView.phase += .025;
        if (dockView.phase > 1) dockView.phase = 0;
        [dockView setNeedsDisplay:YES];
        [NSApp.dockTile display];
      }];
    } else if (a != -2) {
      stopDockTimer();
    }
    [dockView setNeedsDisplay:YES];
    [NSApp.dockTile display];
    return 1;
  case SP_TITLE_BAR_THEME:
    if (!setTitleBarTheme(w.window, a)) return 0;
    w.titleBarTheme = a;
    return 1;
  case SP_BACKDROP: {
    if (a == 0) {
      if (!w.backdrop) return 1;
      BOOL focused = w.window.firstResponder == w.view;
      [w.backdrop removeFromSuperview];
      w.backdrop = nil;
      [w.view removeFromSuperview];
      w.window.contentView = w.view;
      if (focused) [w.window makeFirstResponder:w.view];
      return 1;
    }
    if (a != 1) return 0;
    char *end = NULL;
    long material = text && *text ? strtol(text, &end, 10) : 0;
    if ((end && *end) || !(material == -1 || material == 0 || material == 1 || material == 2 || material == 3 || material == 4 ||
        material == 5 || material == 6 || material == 7 || material == 10 ||
        material == 11 || material == 12 || material == 13 || material == 15 ||
        material == 17 || material == 18 || material == 21 || material == 22)) return 0;
    if (!w.backdrop) {
      BOOL focused = w.window.firstResponder == w.view;
      NSView *container = [[NSView alloc] initWithFrame:w.view.bounds];
      w.view.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
      w.window.contentView = container;
      w.backdrop = [[NSVisualEffectView alloc] initWithFrame:container.bounds];
      w.backdrop.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
      w.backdrop.blendingMode = NSVisualEffectBlendingModeBehindWindow;
      w.backdrop.state = NSVisualEffectStateFollowsWindowActiveState;
      [container addSubview:w.backdrop];
      w.view.frame = container.bounds;
      [container addSubview:w.view];
      if (focused) [w.window makeFirstResponder:w.view];
    }
    if (material > 0) w.backdrop.material = (NSVisualEffectMaterial)material;
    else {
      NSVisualEffectView *fresh = [NSVisualEffectView new];
      w.backdrop.material = fresh.material;
    }
    return 1;
  }
  case SP_DROPS:
    ((SPWebView *)w.view).acceptsFiles = a != 0;
    if (a)
      [w.view registerForDraggedTypes:@[ NSPasteboardTypeFileURL ]];
    return 1;
  case SP_BADGE:
    NSApp.dockTile.badgeLabel = text && *text ? str(text) : nil;
    return 1;
  case SP_FLASH: {
    static NSInteger request = 0;
    if (request)
      [NSApp cancelUserAttentionRequest:request];
    request = a ? [NSApp requestUserAttention:NSInformationalRequest] : 0;
    return 1;
  }
  case SP_CLEAR_DATA: {
    if (a < 1 || a > 3)
      return 0;
    NSMutableSet *types = [NSMutableSet set];
    if (a & 1)
      [types addObjectsFromArray:@[
        WKWebsiteDataTypeMemoryCache, WKWebsiteDataTypeDiskCache
      ]];
    if (a & 2)
      [types addObject:WKWebsiteDataTypeCookies];
    [w.view.configuration.websiteDataStore removeDataOfTypes:types
                                               modifiedSince:NSDate.distantPast
                                           completionHandler:^{
                                           }];
    return 1;
  }
  default:
    return 0;
  }
}

#include "notch.inc"
