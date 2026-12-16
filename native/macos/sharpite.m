#include "../include/sharpite.hpp"
#import <Cocoa/Cocoa.h>
#import <UserNotifications/UserNotifications.h>
#import <WebKit/WebKit.h>
#include <string.h>
static sp_event_fn events;
static sp_asset_fn assets;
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
static BOOL local(NSURL *u) {
  return [u.scheme.lowercaseString isEqualToString:@"sharpite"] &&
         [u.host.lowercaseString isEqualToString:@"localhost"];
}
@interface SPNativeWindow : NSWindow
@end
@implementation SPNativeWindow
- (BOOL)canBecomeKeyWindow { return YES; }
- (BOOL)canBecomeMainWindow { return YES; }
@end
@interface SPWindow : NSObject <NSWindowDelegate, WKNavigationDelegate,
                                WKScriptMessageHandler, WKURLSchemeHandler>
@property int ident;
@property(nonatomic, strong) NSWindow *window;
@property(nonatomic, strong) WKWebView *view;
@end
static void reply_asset(void *context, int status, const char *mime,
                        const void *bytes, int length) {
  id<WKURLSchemeTask> task = (__bridge id<WKURLSchemeTask>)context;
  if (status != 200 || length < 0 || (!bytes && length)) {
    [task didFailWithError:[NSError errorWithDomain:@"Sharpite"
                                               code:status
                                           userInfo:nil]];
    return;
  }
  NSData *data = [NSData dataWithBytes:bytes length:(NSUInteger)length];
  NSURLResponse *response = [[NSURLResponse alloc] initWithURL:task.request.URL
                                                      MIMEType:str(mime)
                                         expectedContentLength:length
                                              textEncodingName:nil];
  [task didReceiveResponse:response];
  [task didReceiveData:data];
  [task didFinish];
}
@implementation SPWindow
- (void)webView:(WKWebView *)webView
    startURLSchemeTask:(id<WKURLSchemeTask>)task {
  (void)webView;
  if (assets && local(task.request.URL))
    assets(self.ident, task.request.URL.absoluteString.UTF8String,
           (__bridge void *)task, reply_asset);
  else
    reply_asset((__bridge void *)task, 404, NULL, NULL, 0);
}
- (void)webView:(WKWebView *)webView
    stopURLSchemeTask:(id<WKURLSchemeTask>)task {
  (void)webView;
  (void)task;
}
- (BOOL)windowShouldClose:(id)sender {
  (void)sender;
  return quitting || !emit(self.ident, SP_CLOSING, nil, nil);
}
- (void)windowWillClose:(NSNotification *)n {
  (void)n;
  int i = self.ident;
  [self.view.configuration.userContentController
      removeScriptMessageHandlerForName:@"sharpite"];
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
    emit(self.ident, SP_ERROR, @"WebKit web process terminated", nil);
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
- (void)click:(NSMenuItem *)item;
@end
@implementation SPMenu
- (void)click:(NSMenuItem *)item {
  emit(self.ident, SP_MENU, [NSString stringWithFormat:@"%ld", (long)item.tag],
       nil);
}
@end
static NSMutableArray *menuTargets;
static NSMenu *makeMenu(int windowId, const char *text) {
  NSMenu *m = [[NSMenu alloc] initWithTitle:@""];
  SPMenu *target = [SPMenu new];
  target.ident = windowId;
  [menuTargets addObject:target];
  NSArray *lines = [str(text) componentsSeparatedByString:@"\n"];
  for (NSUInteger i = 0; i < lines.count; i++) {
    NSString *line = lines[i];
    if (!line.length && i + 1 == lines.count)
      break;
    if ([line isEqualToString:@"-"]) {
      [m addItem:NSMenuItem.separatorItem];
      continue;
    }
    NSMenuItem *item = [[NSMenuItem alloc] initWithTitle:line
                                                  action:@selector(click:)
                                           keyEquivalent:@""];
    item.tag = (NSInteger)i;
    item.target = target;
    [m addItem:item];
  }
  return m;
}
SP int sp_init(sp_event_fn e, sp_asset_fn a) {
  if (!e || !a || !NSThread.isMainThread)
    return 0;
  events = e;
  assets = a;
  windows = [NSMutableDictionary new];
  menuTargets = [NSMutableArray new];
  [NSApplication sharedApplication];
  [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
  mouseMonitor = [NSEvent addLocalMonitorForEventsMatchingMask:(NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp)
      handler:^NSEvent *(NSEvent *event) {
        lastMouseDown = event.type == NSEventTypeLeftMouseDown ? event : nil;
        return event;
      }];
  return 1;
}
SP int sp_create_window(int windowId, const char *title, int width, int height,
                        const char *url, const char *init_js, int transparent,
                        int borderless) {
  if (!windows || windowId <= 0 || windows[@(windowId)])
    return 0;
  NSURL *u = [NSURL URLWithString:str(url)];
  if (!u)
    return 0;
  SPWindow *w = [SPWindow new];
  w.ident = windowId;
  WKWebViewConfiguration *config = [WKWebViewConfiguration new];
  [config setURLSchemeHandler:w forURLScheme:@"sharpite"];
  [config.userContentController addScriptMessageHandler:w name:@"sharpite"];
  if (init_js) {
    WKUserScript *script = [[WKUserScript alloc]
          initWithSource:str(init_js)
           injectionTime:WKUserScriptInjectionTimeAtDocumentStart
        forMainFrameOnly:YES];
    [config.userContentController addUserScript:script];
  }
  w.view = [[WKWebView alloc] initWithFrame:NSMakeRect(0, 0, width, height)
                              configuration:config];
  w.view.navigationDelegate = w;
  if (transparent) {
    // Public API affects the area underneath the page; WebKit does not expose
    // a public macOS API to disable its own page background drawing.
    if (@available(macOS 12.0, *))
      w.view.underPageBackgroundColor = NSColor.clearColor;
  }
  w.window = [[SPNativeWindow alloc]
      initWithContentRect:NSMakeRect(0, 0, width, height)
                styleMask:(borderless ? (NSWindowStyleMaskBorderless | NSWindowStyleMaskResizable | NSWindowStyleMaskMiniaturizable) :
                           (NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                            NSWindowStyleMaskResizable | NSWindowStyleMaskMiniaturizable))
                  backing:NSBackingStoreBuffered
                    defer:NO];
  w.window.releasedWhenClosed = NO;
  if (transparent) {
    w.window.opaque = NO;
    w.window.backgroundColor = NSColor.clearColor;
  }
  w.window.title = str(title);
  w.window.contentView = w.view;
  w.window.delegate = w;
  windows[@(windowId)] = w;
  [w.window center];
  [w.window makeKeyAndOrderFront:nil];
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
  [w.window makeKeyAndOrderFront:nil];
  [NSApp activateIgnoringOtherApps:YES];
}
SP void sp_hide(int windowId) {
  SPWindow *w = windows[@(windowId)];
  [w.window orderOut:nil];
}
SP void sp_close(int windowId) {
  SPWindow *w = windows[@(windowId)];
  if (w && [w windowShouldClose:w.window])
    [w.window close];
}
SP void sp_window_action(int windowId, int action) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting) return;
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
                       : [NSImage imageNamed:NSImageNameApplicationIcon];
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
  NSApp.mainMenu = root;
  return 1;
}
SP void sp_notify(const char *title, const char *body) {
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
}
SP void sp_alert(int windowId, const char *title, const char *body) {
  (void)windowId;
  NSAlert *alert = [NSAlert new];
  alert.messageText = str(title);
  alert.informativeText = str(body);
  [alert runModal];
}
SP void sp_pick_file(int windowId, void *ctx, sp_reply_fn reply) {
  (void)windowId;
  NSOpenPanel *panel = NSOpenPanel.openPanel;
  panel.canChooseFiles = YES;
  panel.canChooseDirectories = NO;
  if ([panel runModal] == NSModalResponseOK) {
    const char *path = panel.URL.path.UTF8String;
    reply(ctx, 200, "text/plain", path, (int)strlen(path));
  } else
    reply(ctx, 204, NULL, NULL, 0);
}
