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
@property(nonatomic, weak) NSWindow *dialog;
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
- (void)windowDidEnterFullScreen:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
}
- (void)windowDidExitFullScreen:(NSNotification *)n {
  (void)n;
  if (!quitting)
    emit(self.ident, SP_WINDOW_CHANGED, nil, nil);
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
  for (NSString *key in @[ @"canGoBack", @"canGoForward", @"pageZoom" ])
    [w.view addObserver:w forKeyPath:key options:0 context:NULL];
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
  emit(windowId, SP_WINDOW_CHANGED, nil, nil);
  [NSApp activateIgnoringOtherApps:YES];
}
SP void sp_hide(int windowId) {
  SPWindow *w = windows[@(windowId)];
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
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting || w.dialog) {
    reply(ctx, 500, NULL, NULL, 0);
    return;
  }
  NSOpenPanel *panel = NSOpenPanel.openPanel;
  panel.canChooseFiles = YES;
  panel.canChooseDirectories = NO;
  w.dialog = panel;
  NSModalResponse response = [panel runModal];
  w.dialog = nil;
  if (response == NSModalResponseOK) {
    const char *path = panel.URL.path.UTF8String;
    reply(ctx, 200, "text/plain", path, (int)strlen(path));
  } else
    reply(ctx, 204, NULL, NULL, 0);
}
SP int sp_control(int windowId, int command, int a, int b, const char *text) {
  SPWindow *w = windows[@(windowId)];
  if (!w || quitting)
    return 0;
  NSWindow *win = w.window;
  switch (command) {
  case SP_TITLE:
    win.title = str(text);
    break;
  case SP_SIZE:
    [win setContentSize:NSMakeSize(a, b)];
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
SP void sp_dialog(int windowId, int kind, const char *title, const char *text,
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
  if (kind < SP_OPEN_FILES || kind > SP_SAVE_FILE) {
    reply(ctx, 500, NULL, NULL, 0);
    return;
  }
  NSSavePanel *panel;
  if (kind == SP_SAVE_FILE) {
    panel = NSSavePanel.savePanel;
    if (text)
      panel.nameFieldStringValue = str(text);
  } else {
    NSOpenPanel *open = NSOpenPanel.openPanel;
    open.canChooseFiles = kind == SP_OPEN_FILES;
    open.canChooseDirectories = kind == SP_OPEN_FOLDER;
    open.allowsMultipleSelection = kind == SP_OPEN_FILES;
    panel = open;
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
SP int sp_open_url(const char *url) {
  NSURL *u = url ? [NSURL URLWithString:str(url)] : nil;
  return u && [NSWorkspace.sharedWorkspace openURL:u];
}
