// Included after the adapter in the native macOS window probe.
static int notchEvents;
static int notchEvent(int id, int kind, const char *value, const char *source) {
  (void)value; (void)source;
  if (id == 701 && kind == SP_WINDOW_CHANGED) notchEvents++;
  return 0;
}
static void testNotch(void) {
  windows = [NSMutableDictionary new];
  assert(!sp_notch_prepare(0, 660, 92, 0, 0, .42));
  assert(!sp_notch_prepare(701, 0, 92, 0, 0, .42));
  assert(!sp_notch_prepare(701, 660, 92, 0, 1, 0));
  assert(sp_notch_prepare(701, 660, 92, UINT32_MAX, 0, .42));
  assert(!sp_notch_prepare(701, 660, 92, 0, 0, .42));
  assert(SPNotchPrepared(701));
  SPWindow *owner = [SPWindow new];
  owner.ident = 701;
  owner.window = SPNotchCreate(701, NSMakeRect(0, 0, 720, 104));
  assert(owner.window && !SPNotchPrepared(701));
  owner.window.releasedWhenClosed = NO;
  owner.view = [[WKWebView alloc] initWithFrame:NSMakeRect(0, 0, 720, 104)
                                  configuration:[WKWebViewConfiguration new]];
  owner.window.contentView = owner.view;
  windows[@701] = owner;
  SPNotchAttach(owner);
  SPNotchPanel *panel = (SPNotchPanel *)owner.window;
  assert(SPNotchIsWindow(owner));
  assert((panel.styleMask & NSWindowStyleMaskNonactivatingPanel) != 0);
  assert(!panel.movable && !panel.hasShadow);
  assert(NSEqualRects(owner.view.frame, NSMakeRect(30, 12, 660, 92)));
  assert(owner.view.superview == panel.contentView);
  NSRect original = panel.frame;
  assert(!sp_control(701, SP_SIZE, 300, 200, ""));
  assert(!sp_control(701, SP_POSITION, 0, 0, ""));
  assert(!sp_control(701, SP_CENTER, 0, 0, ""));
  assert(!sp_control(701, SP_TOPMOST, 0, 0, ""));
  assert(!sp_control(701, SP_RESIZABLE, 1, 0, ""));
  assert(!sp_control(701, SP_FULLSCREEN, 1, 0, ""));
  assert(!sp_set_size_constraints(701, 10, 10, 20, 20));
  assert(!sp_extra(701, SP_BACKDROP, 1, "7"));
  sp_window_action(701, SP_DRAG);
  assert(NSEqualRects(original, panel.frame));
  if (NSScreen.screens.count) {
    assert([panel notchScreen] == NSScreen.screens.firstObject);
    NSRect target = [panel notchTargetFrame];
    assert(isfinite(target.origin.x) && isfinite(target.origin.y));
  }
  sp_show(701);
  assert(panel.notchVisible && panel.visible);
  sp_hide(701);
  assert(!panel.notchVisible && !panel.visible);
  assert(sp_notch_show(701));
  assert(panel.visible);
  panel.notch.animated = YES;
  panel.notch.duration = .02;
  assert(sp_notch_hide(701));
  assert(sp_notch_show(701));
  [[NSRunLoop currentRunLoop] runUntilDate:[NSDate dateWithTimeIntervalSinceNow:.15]];
  assert(panel.notchVisible && panel.visible);
  events = notchEvent;
  notchEvents = 0;
  sp_hide(701);
  [[NSRunLoop currentRunLoop] runUntilDate:[NSDate dateWithTimeIntervalSinceNow:.15]];
  assert(!panel.visible && notchEvents >= 2);
  events = NULL;
  [panel close];
  [windows removeObjectForKey:@701];
  assert(!sp_notch_show(701));
  assert(!sp_notch_hide(701));
  assert(sp_notch_prepare(702, 300, 80, 0, 0, .42));
  sp_notch_cancel(702);
  assert(!SPNotchPrepared(702));
  assert(sp_notch_prepare(703, 320, 80, 0, 0, .42));
  assert(sp_create_window(703, "Notch probe", 380, 92, "about:blank", NULL, 1, 1, "", 0));
  SPWindow *created = windows[@703];
  assert(created && SPNotchIsWindow(created) && !created.window.visible);
  assert(NSEqualRects(created.view.frame, NSMakeRect(30, 12, 320, 80)));
  sp_show(703);
  assert(created.window.visible);
  sp_hide(703);
  assert(!created.window.visible);
  sp_close(703);
  assert(!windows[@703]);
  windows = nil;
  puts("PASS: notch panel geometry, fallback, reuse and animation cancellation");
}
