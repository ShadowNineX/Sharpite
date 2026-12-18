#pragma once

// GTK is the only owner of the compositor surface. The sandboxed browser
// returns pixels and receives input in logical coordinates over the host pipe.
SP int sp_chromium_wayland(void) {
#ifdef GDK_WINDOWING_WAYLAND
  return chromium && GDK_IS_WAYLAND_DISPLAY(gdk_display_get_default());
#else
  return 0;
#endif
}

SP int sp_chromium_scale(int id) {
  SharpiteWindow *w = lookup(id);
  return w && sp_chromium_wayland() ? gtk_widget_get_scale_factor(w->surface) : 1;
}

SP int sp_chromium_paint(int id, int fw, int fh, int x, int y, int width,
                         int height, const void *bytes, int length) {
  SharpiteWindow *w = lookup(id);
  if (!w || !sp_chromium_wayland() || !bytes || fw <= 0 || fh <= 0 ||
      (gint64)fw * fh > 64 * 1024 * 1024 || width <= 0 || height <= 0 ||
      x < 0 || y < 0 || x > fw - width || y > fh - height ||
      (gint64)width * height * 4 != length || length > 64 * 1024 * 1024)
    return 0;
  if (!w->pixels || cairo_image_surface_get_width(w->pixels) != fw ||
      cairo_image_surface_get_height(w->pixels) != fh) {
    cairo_surface_t *image = cairo_image_surface_create(CAIRO_FORMAT_ARGB32, fw, fh);
    if (cairo_surface_status(image) != CAIRO_STATUS_SUCCESS) {
      cairo_surface_destroy(image);
      return 0;
    }
    if (w->pixels) cairo_surface_destroy(w->pixels);
    w->pixels = image;
  }
  int scale = sp_chromium_scale(id);
  cairo_surface_set_device_scale(w->pixels, scale, scale);
  cairo_surface_flush(w->pixels);
  int stride = cairo_image_surface_get_stride(w->pixels);
  unsigned char *dst = cairo_image_surface_get_data(w->pixels);
  for (int row = 0; row < height; row++)
    memcpy(dst + (y + row) * stride + x * 4,
           (const unsigned char *)bytes + row * width * 4, width * 4);
  cairo_surface_mark_dirty_rectangle(w->pixels, x, y, width, height);
  gtk_widget_queue_draw_area(w->surface, x / scale, y / scale,
      (x + width + scale - 1) / scale - x / scale,
      (y + height + scale - 1) / scale - y / scale);
  return 1;
}

SP void sp_chromium_cursor(int id, const char *name) {
  SharpiteWindow *w = lookup(id);
  if (!w || !sp_chromium_wayland() || !name) return;
  GdkWindow *surface = gtk_widget_get_window(w->surface);
  if (!surface) return;
  GdkCursor *cursor = gdk_cursor_new_from_name(gdk_window_get_display(surface), name);
  gdk_window_set_cursor(surface, cursor);
  if (cursor) g_object_unref(cursor);
}

static gboolean paint_surface(GtkWidget *widget, cairo_t *cr, gpointer data) {
  SharpiteWindow *w = data;
  if (w->pixels) {
    cairo_set_source_surface(cr, w->pixels, 0, 0);
    cairo_paint(cr);
  }
  return TRUE;
}

static void scale_changed(GtkWidget *widget, GParamSpec *property, gpointer data) {
  SharpiteWindow *w = data;
  emit(w->id, SP_WINDOW_CHANGED, NULL, NULL);
}

// Values correspond to cef_event_flags_t. Never send a native pointer to CEF.
static int cef_modifiers(guint state) {
  return ((state & GDK_LOCK_MASK) ? 1 : 0) |
         ((state & GDK_SHIFT_MASK) ? 2 : 0) |
         ((state & GDK_CONTROL_MASK) ? 4 : 0) |
         ((state & GDK_MOD1_MASK) ? 8 : 0) |
         ((state & GDK_BUTTON1_MASK) ? 16 : 0) |
         ((state & GDK_BUTTON2_MASK) ? 32 : 0) |
         ((state & GDK_BUTTON3_MASK) ? 64 : 0) |
         ((state & GDK_SUPER_MASK) ? 128 : 0);
}

static void send_input(SharpiteWindow *w, int kind, int x, int y, guint state, int a, int b) {
  char message[96];
  g_snprintf(message, sizeof(message), "%d %d %d %d %d %d",
             kind, x, y, cef_modifiers(state), a, b);
  emit(w->id, SP_CHROMIUM_INPUT, message, NULL);
}

static guint virtual_key(guint key) {
  guint upper = gdk_keyval_to_upper(key);
  if ((upper >= 'A' && upper <= 'Z') || (upper >= '0' && upper <= '9')) return upper;
  if (key >= GDK_KEY_F1 && key <= GDK_KEY_F24) return 112 + key - GDK_KEY_F1;
  if (key >= GDK_KEY_KP_0 && key <= GDK_KEY_KP_9) return 96 + key - GDK_KEY_KP_0;
  switch (key) {
    case GDK_KEY_BackSpace: return 8;
    case GDK_KEY_ISO_Left_Tab: case GDK_KEY_Tab: return 9;
    case GDK_KEY_KP_Enter: case GDK_KEY_Return: return 13;
    case GDK_KEY_Shift_L: case GDK_KEY_Shift_R: return 16;
    case GDK_KEY_Control_L: case GDK_KEY_Control_R: return 17;
    case GDK_KEY_Alt_L: case GDK_KEY_Alt_R: return 18;
    case GDK_KEY_Escape: return 27;
    case GDK_KEY_space: return 32;
    case GDK_KEY_Page_Up: return 33;
    case GDK_KEY_Page_Down: return 34;
    case GDK_KEY_End: return 35;
    case GDK_KEY_Home: return 36;
    case GDK_KEY_Left: return 37;
    case GDK_KEY_Up: return 38;
    case GDK_KEY_Right: return 39;
    case GDK_KEY_Down: return 40;
    case GDK_KEY_Insert: return 45;
    case GDK_KEY_Delete: return 46;
    case GDK_KEY_semicolon: case GDK_KEY_colon: return 186;
    case GDK_KEY_equal: case GDK_KEY_plus: return 187;
    case GDK_KEY_comma: case GDK_KEY_less: return 188;
    case GDK_KEY_minus: case GDK_KEY_underscore: return 189;
    case GDK_KEY_period: case GDK_KEY_greater: return 190;
    case GDK_KEY_slash: case GDK_KEY_question: return 191;
    case GDK_KEY_grave: case GDK_KEY_asciitilde: return 192;
    case GDK_KEY_bracketleft: case GDK_KEY_braceleft: return 219;
    case GDK_KEY_backslash: case GDK_KEY_bar: return 220;
    case GDK_KEY_bracketright: case GDK_KEY_braceright: return 221;
    case GDK_KEY_apostrophe: case GDK_KEY_quotedbl: return 222;
    default: return 0;
  }
}

static void commit_text(GtkIMContext *context, const char *text, gpointer data) {
  if (!text || !*text) return;
  SharpiteWindow *w = data;
  // A single IM commit can contain a whole paragraph. Keep its UTF-8 bytes together.
  char *message = g_strconcat("10 ", text, NULL);
  emit(w->id, SP_CHROMIUM_INPUT, message, NULL);
  g_free(message);
}

static void count_press(SharpiteWindow *w, GdkEventButton *button) {
  int time, distance;
  g_object_get(gtk_widget_get_settings(w->surface), "gtk-double-click-time", &time,
               "gtk-double-click-distance", &distance, NULL);
  gboolean repeat = w->click_button == button->button &&
      button->time - w->click_time <= (guint32)time &&
      ABS(button->x - w->click_x) <= distance && ABS(button->y - w->click_y) <= distance;
  w->clicks = repeat && w->clicks < 3 ? w->clicks + 1 : 1;
  w->click_x = button->x;
  w->click_y = button->y;
  w->click_time = button->time;
  w->click_button = button->button;
}

static gboolean surface_input(GtkWidget *widget, GdkEvent *event, gpointer data) {
  SharpiteWindow *w = data;
  GdkModifierType state = 0;
  gdouble x = 0, y = 0;
  gdk_event_get_state(event, &state);
  gdk_event_get_coords(event, &x, &y);
  switch (event->type) {
    case GDK_MOTION_NOTIFY: case GDK_ENTER_NOTIFY: case GDK_LEAVE_NOTIFY:
      send_input(w, 1, x, y, state, event->type == GDK_LEAVE_NOTIFY, 0);
      break;
    // GTK already sent the physical press for these notifications.
    case GDK_2BUTTON_PRESS: case GDK_3BUTTON_PRESS: return TRUE;
    case GDK_BUTTON_PRESS: case GDK_BUTTON_RELEASE: {
      guint button = event->button.button;
      if (button < 1 || button > 3) return FALSE;
      gboolean up = event->type == GDK_BUTTON_RELEASE;
      if (!up) {
        gtk_widget_grab_focus(widget);
        count_press(w, &event->button);
      }
      send_input(w, up ? 3 : 2, x, y, state, button - 1, MAX(w->clicks, 1));
      break;
    }
    case GDK_SCROLL: {
      gdouble dx = 0, dy = 0;
      if (!gdk_event_get_scroll_deltas(event, &dx, &dy)) {
        dx = (event->scroll.direction == GDK_SCROLL_RIGHT) - (event->scroll.direction == GDK_SCROLL_LEFT);
        dy = (event->scroll.direction == GDK_SCROLL_DOWN) - (event->scroll.direction == GDK_SCROLL_UP);
      }
      send_input(w, 4, x, y, state, (int)(-120 * dx), (int)(-120 * dy));
      break;
    }
    case GDK_KEY_PRESS: case GDK_KEY_RELEASE: {
      gboolean down = event->type == GDK_KEY_PRESS;
      int key = virtual_key(event->key.keyval);
      send_input(w, down ? 5 : 6, 0, 0, state, key, event->key.hardware_keycode);
      if (!(state & (GDK_CONTROL_MASK | GDK_MOD1_MASK | GDK_SUPER_MASK)) &&
          !gtk_im_context_filter_keypress(w->input, &event->key) && down) {
        gunichar c = gdk_keyval_to_unicode(event->key.keyval);
        if (key == 13) c = 13;
        if (c && (c == 13 || g_unichar_isprint(c))) send_input(w, 7, 0, 0, state, c, 0);
      }
      break;
    }
    case GDK_FOCUS_CHANGE:
      if (event->focus_change.in) {
        gtk_im_context_set_client_window(w->input, gtk_widget_get_window(widget));
        gtk_im_context_focus_in(w->input);
      } else {
        gtk_im_context_focus_out(w->input);
      }
      send_input(w, 8, 0, 0, 0, event->focus_change.in, 0);
      return FALSE;
    case GDK_MAP: case GDK_UNMAP:
      send_input(w, 9, 0, 0, 0, event->type == GDK_MAP, 0);
      return FALSE;
    default: return FALSE;
  }
  return TRUE;
}

static void enable_wayland_surface(SharpiteWindow *w) {
  w->input = gtk_im_multicontext_new();
  gtk_im_context_set_use_preedit(w->input, FALSE);
  g_signal_connect(w->input, "commit", G_CALLBACK(commit_text), w);
  gtk_widget_set_can_focus(w->surface, TRUE);
  gtk_widget_add_events(w->surface, GDK_POINTER_MOTION_MASK | GDK_BUTTON_PRESS_MASK |
      GDK_BUTTON_RELEASE_MASK | GDK_SCROLL_MASK | GDK_SMOOTH_SCROLL_MASK |
      GDK_ENTER_NOTIFY_MASK | GDK_LEAVE_NOTIFY_MASK | GDK_KEY_PRESS_MASK |
      GDK_KEY_RELEASE_MASK | GDK_FOCUS_CHANGE_MASK);
  g_signal_connect(w->surface, "draw", G_CALLBACK(paint_surface), w);
  g_signal_connect(w->surface, "event", G_CALLBACK(surface_input), w);
  g_signal_connect(w->surface, "notify::scale-factor", G_CALLBACK(scale_changed), w);
}
