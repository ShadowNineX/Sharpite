// Included at the end of sharpite.m. AppKit operations run on the host UI thread.
#import <math.h>

@interface SPNotchConfig : NSObject
@property int width, height;
@property uint32_t display;
@property BOOL animated;
@property double duration;
@end
@implementation SPNotchConfig
@end
static NSMutableDictionary<NSNumber *, SPNotchConfig *> *notchPending;

@interface SPNotchBackground : NSView
@end
@implementation SPNotchBackground
- (BOOL)isOpaque { return NO; }
- (void)drawRect:(NSRect)dirty {
  (void)dirty;
  CGFloat width = self.bounds.size.width, height = self.bounds.size.height;
  NSBezierPath *path = [NSBezierPath bezierPath];
  [path moveToPoint:NSMakePoint(0, height)];
  [path lineToPoint:NSMakePoint(width, height)];
  [path curveToPoint:NSMakePoint(width-20, height-20) controlPoint1:NSMakePoint(width-11.6, height) controlPoint2:NSMakePoint(width-20, height-8.4)];
  [path lineToPoint:NSMakePoint(width-20, 28)];
  [path curveToPoint:NSMakePoint(width-48, 0) controlPoint1:NSMakePoint(width-20, 12.6) controlPoint2:NSMakePoint(width-32.6, 0)];
  [path lineToPoint:NSMakePoint(48, 0)];
  [path curveToPoint:NSMakePoint(20, 28) controlPoint1:NSMakePoint(32.6, 0) controlPoint2:NSMakePoint(20, 12.6)];
  [path lineToPoint:NSMakePoint(20, height-20)];
  [path curveToPoint:NSMakePoint(0, height) controlPoint1:NSMakePoint(20, height-8.4) controlPoint2:NSMakePoint(11.6, height)];
  [path closePath];
  [NSColor.blackColor setFill];
  [path fill];
}
@end

@interface SPNotchPanel : NSPanel
@property(nonatomic, strong) SPNotchConfig *notch;
@property(nonatomic, weak) WKWebView *notchWebView;
@property int notchWindowId;
@property NSUInteger notchGeneration;
@property BOOL notchVisible;
- (NSRect)notchTargetFrame;
- (void)showNotch;
- (void)hideNotch;
@end
@implementation SPNotchPanel
- (BOOL)canBecomeKeyWindow { return YES; }
- (BOOL)canBecomeMainWindow { return NO; }
- (void)performWindowDragWithEvent:(NSEvent *)event { (void)event; }
- (void)mouseEntered:(NSEvent *)event {
  (void)event;
  if (!self.visible) return;
  [self orderFrontRegardless];
  [self makeKeyWindow];
  if (self.notchWebView) [self makeFirstResponder:self.notchWebView];
}
- (NSScreen *)notchScreen {
  NSArray<NSScreen *> *screens = NSScreen.screens;
  if (self.notch.display)
    for (NSScreen *screen in screens)
      if ([screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue] == self.notch.display) return screen;
  return screens.firstObject ?: NSScreen.mainScreen;
}
- (NSRect)notchTargetFrame {
  NSScreen *screen = [self notchScreen];
  if (!screen) return self.frame;
  CGFloat center = NSMidX(screen.frame);
  BOOL camera = NO;
#if MAC_OS_X_VERSION_MAX_ALLOWED >= 120000
  if (@available(macOS 12.0, *)) {
    NSRect left = screen.auxiliaryTopLeftArea, right = screen.auxiliaryTopRightArea;
    if (screen.safeAreaInsets.top > 0 && !NSIsEmptyRect(left) && !NSIsEmptyRect(right) && NSMinX(right) > NSMaxX(left)) {
      center = (NSMaxX(left) + NSMinX(right)) / 2;
      camera = YES;
    }
  }
#endif
  NSRect target = self.frame;
  target.origin.x = round(center - NSWidth(target) / 2);
  target.origin.y = NSMaxY(camera ? screen.frame : screen.visibleFrame) - NSHeight(target);
  return target;
}
- (void)showNotch {
  if (self.notchVisible) { [self orderFrontRegardless]; return; }
  self.notchVisible = YES;
  NSUInteger generation = ++self.notchGeneration;
  NSRect target = [self notchTargetFrame];
  if (!self.notch.animated) {
    self.alphaValue = 1;
    [self setFrame:target display:NO];
    [self orderFrontRegardless];
    return;
  }
  NSRect hidden = target; hidden.origin.y = NSMaxY(target);
  [self setFrame:hidden display:NO];
  self.alphaValue = 0.96;
  [self orderFrontRegardless];
  [NSAnimationContext runAnimationGroup:^(NSAnimationContext *context) {
    context.duration = self.notch.duration;
    [[self animator] setFrame:target display:YES];
    [[self animator] setAlphaValue:1];
  } completionHandler:^{
    if (self.notchGeneration == generation && self.notchVisible) {
      [self setFrame:target display:NO]; self.alphaValue = 1;
      if (!quitting && ((SPWindow *)windows[@(self.notchWindowId)]).window == self)
        emit(self.notchWindowId, SP_WINDOW_CHANGED, nil, nil);
    }
  }];
}
- (void)hideNotch {
  if (!self.notchVisible && !self.visible) return;
  self.notchVisible = NO;
  NSUInteger generation = ++self.notchGeneration;
  NSRect target = [self notchTargetFrame];
  if (!self.notch.animated) {
    [self orderOut:nil]; [self setFrame:target display:NO]; self.alphaValue = 1; return;
  }
  NSRect hidden = target; hidden.origin.y = NSMaxY(target);
  [NSAnimationContext runAnimationGroup:^(NSAnimationContext *context) {
    context.duration = self.notch.duration * (2.0 / 3.0);
    [[self animator] setFrame:hidden display:YES];
    [[self animator] setAlphaValue:0.9];
  } completionHandler:^{
    if (self.notchGeneration == generation && !self.notchVisible) {
      [self orderOut:nil]; [self setFrame:target display:NO]; self.alphaValue = 1;
      if (!quitting && ((SPWindow *)windows[@(self.notchWindowId)]).window == self)
        emit(self.notchWindowId, SP_WINDOW_CHANGED, nil, nil);
    }
  }];
}
- (void)close {
  self.notchVisible = NO;
  ++self.notchGeneration;
  [super close];
}
@end

SP int sp_notch_prepare(int windowId, int width, int height, uint32_t display, int animated, double duration) {
  if (windowId <= 0 || width < 1 || width > 32700 || height < 1 || height > 32700 ||
      (animated != 0 && animated != 1) || !isfinite(duration) || duration <= 0 || duration > 60 || windows[@(windowId)]) return 0;
  if (!notchPending) notchPending = [NSMutableDictionary new];
  if (notchPending[@(windowId)]) return 0;
  SPNotchConfig *config = [SPNotchConfig new];
  config.width = width; config.height = height; config.display = display;
  config.animated = animated != 0; config.duration = duration;
  notchPending[@(windowId)] = config;
  return 1;
}
SP void sp_notch_cancel(int windowId) { [notchPending removeObjectForKey:@(windowId)]; }
static BOOL SPNotchPrepared(int windowId) { return notchPending[@(windowId)] != nil; }
static BOOL SPNotchIsWindow(SPWindow *owner) { return [owner.window isKindOfClass:SPNotchPanel.class]; }
static NSWindow *SPNotchCreate(int windowId, NSRect contentRect) {
  SPNotchConfig *config = notchPending[@(windowId)];
  if (!config) return nil;
  SPNotchPanel *panel = [[SPNotchPanel alloc] initWithContentRect:contentRect
      styleMask:NSWindowStyleMaskBorderless | NSWindowStyleMaskNonactivatingPanel
      backing:NSBackingStoreBuffered defer:NO];
  panel.notch = config;
  panel.notchWindowId = windowId;
  [notchPending removeObjectForKey:@(windowId)];
  panel.floatingPanel = YES;
  panel.level = NSPopUpMenuWindowLevel;
  panel.collectionBehavior = NSWindowCollectionBehaviorCanJoinAllSpaces |
      NSWindowCollectionBehaviorFullScreenAuxiliary | NSWindowCollectionBehaviorStationary |
      NSWindowCollectionBehaviorIgnoresCycle;
  panel.hasShadow = NO;
  panel.movable = NO;
  panel.movableByWindowBackground = NO;
  return panel;
}
static void SPNotchAttach(SPWindow *owner) {
  if (![owner.window isKindOfClass:SPNotchPanel.class]) return;
  SPNotchPanel *panel = (SPNotchPanel *)owner.window;
  NSView *root = [[NSView alloc] initWithFrame:panel.contentView.bounds];
  panel.contentView = root;
  SPNotchBackground *background = [[SPNotchBackground alloc] initWithFrame:root.bounds];
  background.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
  [root addSubview:background];
  owner.view.frame = NSMakeRect(30, 12, panel.notch.width, panel.notch.height);
  owner.view.autoresizingMask = NSViewNotSizable;
  [root addSubview:owner.view];
  panel.notchWebView = owner.view;
  NSTrackingArea *tracking = [[NSTrackingArea alloc] initWithRect:NSZeroRect
      options:NSTrackingMouseEnteredAndExited | NSTrackingActiveAlways | NSTrackingInVisibleRect
      owner:panel userInfo:nil];
  [root addTrackingArea:tracking];
  [panel setFrame:[panel notchTargetFrame] display:NO];
}
SP int sp_notch_show(int windowId) {
  SPWindow *owner = windows[@(windowId)];
  if (quitting || ![owner.window isKindOfClass:SPNotchPanel.class]) return 0;
  [(SPNotchPanel *)owner.window showNotch]; return 1;
}
SP int sp_notch_hide(int windowId) {
  SPWindow *owner = windows[@(windowId)];
  if (quitting || ![owner.window isKindOfClass:SPNotchPanel.class]) return 0;
  [(SPNotchPanel *)owner.window hideNotch]; return 1;
}
