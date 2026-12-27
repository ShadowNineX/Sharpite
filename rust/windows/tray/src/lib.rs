//! WinUI 3 XAML-island tray menu. Call only on the owning UI thread.
#![allow(
    non_snake_case,
    non_camel_case_types,
    non_upper_case_globals,
    dead_code,
    unused_imports
)]
mod bindings {
    include!(concat!(env!("OUT_DIR"), "/winui.rs"));
}
use bindings::Microsoft::UI::{
    Dispatching::DispatcherQueueController,
    WindowId,
    Xaml::{
        Controls::Primitives::{FlyoutPlacementMode, FlyoutShowOptions},
        Controls::{
            Grid, MenuFlyout, MenuFlyoutItem, MenuFlyoutItemBase, MenuFlyoutSeparator,
            MenuFlyoutSubItem, ToggleMenuFlyoutItem,
        },
        DependencyObject,
        Hosting::{DesktopWindowXamlSource, WindowsXamlManager},
        RoutedEventHandler,
    },
};
use std::{
    cell::RefCell,
    ffi::c_void,
    mem::size_of,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    time::{Duration, Instant},
};
use windows::{
    Foundation::EventHandler,
    Graphics::RectInt32,
    Win32::{
        Foundation::{HWND, LPARAM, WPARAM},
        System::LibraryLoader::{GetModuleHandleW, GetProcAddress, LoadLibraryW},
        UI::WindowsAndMessaging::*,
    },
};
use windows_collections::IVector;
use windows_core::{s, w, IInspectable, Interface, Result, HSTRING, PWSTR};

#[derive(Default)]
struct State {
    epoch: u64,
    anchor: isize,
    island: Option<DesktopWindowXamlSource>,
    flyout: Option<MenuFlyout>,
    options: Option<FlyoutShowOptions>,
}
#[derive(Default)]
struct Runtime {
    dispatcher: Option<DispatcherQueueController>,
    manager: Option<WindowsXamlManager>,
}

thread_local! {
    static STATE: RefCell<State> = RefCell::new(State::default());
    static RUNTIME: RefCell<Runtime> = RefCell::new(Runtime::default());
}

/// Dismisses the current tray flyout and releases its XAML Island.
/// The application must call this on the same thread used for `show`.
pub unsafe fn hide() {
    let _ = catch_unwind(AssertUnwindSafe(|| hide_inner()));
}

unsafe fn hide_inner() {
    let old = STATE.with(|slot| {
        let mut slot = slot.borrow_mut();
        let next = slot.epoch.wrapping_add(1);
        std::mem::replace(
            &mut *slot,
            State {
                epoch: next,
                ..State::default()
            },
        )
    });
    if let Some(flyout) = old.flyout {
        let _ = flyout.Hide();
    }
    if old.anchor != 0 {
        let _ = ShowWindow(HWND(old.anchor as *mut c_void), SW_HIDE);
    }
    if let Some(island) = old.island {
        let _ = island.Close();
    }
}

/// Releases the shared tray XAML runtime when the host UI thread exits.
pub unsafe fn shutdown() {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        hide_inner();
        let runtime = RUNTIME.with(|slot| std::mem::take(&mut *slot.borrow_mut()));
        if let Some(manager) = runtime.manager {
            let _ = manager.Close();
        }
        if let Some(dispatcher) = runtime.dispatcher {
            let _ = dispatcher.ShutdownQueue();
        }
    }));
}

fn initialize_runtime() -> Result<()> {
    // Queue shutdown is asynchronous. Keep the queue alive between flyouts so
    // a fast reopen cannot race teardown of the previous island.
    if RUNTIME.with(|slot| slot.borrow().dispatcher.is_none()) {
        let dispatcher = DispatcherQueueController::CreateOnCurrentThread()?;
        RUNTIME.with(|slot| slot.borrow_mut().dispatcher = Some(dispatcher));
    }
    if RUNTIME.with(|slot| slot.borrow().manager.is_none()) {
        let manager = WindowsXamlManager::InitializeForCurrentThread()?;
        RUNTIME.with(|slot| slot.borrow_mut().manager = Some(manager));
    }
    Ok(())
}

fn failure() -> windows_core::Error {
    windows_core::Error::from_hresult(windows_core::HRESULT(0x80004005u32 as i32))
}
fn alive(epoch: u64) -> bool {
    STATE.with(|s| {
        let s = s.borrow();
        s.epoch == epoch && s.anchor != 0
    })
}
fn clear_if_current(epoch: u64) {
    if alive(epoch) {
        unsafe {
            hide_inner();
        }
    }
}

unsafe fn window_id(hwnd: HWND) -> Result<WindowId> {
    let library = GetModuleHandleW(w!("Microsoft.Internal.FrameworkUdk.dll"))
        .or_else(|_| LoadLibraryW(w!("Microsoft.Internal.FrameworkUdk.dll")))?;
    let function =
        GetProcAddress(library, s!("Windowing_GetWindowIdFromWindow")).ok_or_else(failure)?;
    let function: unsafe extern "system" fn(HWND, *mut WindowId) -> windows_core::HRESULT =
        std::mem::transmute(function);
    let mut id = WindowId::default();
    function(hwnd, &mut id).ok()?;
    Ok(id)
}

unsafe fn menu_item(menu: HMENU, index: u32) -> Result<(MENUITEMINFOW, HSTRING)> {
    let mut info = MENUITEMINFOW {
        cbSize: size_of::<MENUITEMINFOW>() as u32,
        fMask: MIIM_FTYPE | MIIM_STATE | MIIM_ID | MIIM_SUBMENU | MIIM_STRING | MIIM_DATA,
        ..Default::default()
    };
    GetMenuItemInfoW(menu, index, true, &mut info)?;
    let mut text = vec![0u16; info.cch as usize + 1];
    info.dwTypeData = PWSTR(text.as_mut_ptr());
    info.cch = text.len() as u32;
    GetMenuItemInfoW(menu, index, true, &mut info)?;
    text.truncate(info.cch as usize);
    Ok((info, HSTRING::from_wide(&text)))
}

unsafe fn populate(
    menu: HMENU,
    items: &IVector<MenuFlyoutItemBase>,
    owner: isize,
    generation: isize,
    epoch: u64,
) -> Result<()> {
    let count = GetMenuItemCount(Some(menu));
    if count < 0 {
        return Err(failure());
    }
    for i in 0..count {
        let (info, text) = menu_item(menu, i as u32)?;
        let enabled = (info.fState.0 & (MFS_DISABLED.0 | MFS_GRAYED.0)) == 0;
        if info.fType.0 & MFT_SEPARATOR.0 != 0 {
            items.Append(&MenuFlyoutSeparator::new()?)?;
        } else if !info.hSubMenu.is_invalid() {
            let item = MenuFlyoutSubItem::new()?;
            item.SetText(&text)?;
            item.SetIsEnabled(enabled)?;
            populate(info.hSubMenu, &item.Items()?, owner, generation, epoch)?;
            items.Append(&item)?;
        } else if info.dwItemData & 4 != 0 || info.fState.0 & MFS_CHECKED.0 != 0 {
            let item = ToggleMenuFlyoutItem::new()?;
            item.SetText(&text)?;
            item.SetIsEnabled(enabled)?;
            item.SetIsChecked(info.fState.0 & MFS_CHECKED.0 != 0)?;
            let id = info.wID as i32;
            item.Click(&RoutedEventHandler::new(move |_, _| {
                if id >= 1000 && alive(epoch) {
                    let _ = unsafe {
                        PostMessageW(
                            Some(HWND(owner as *mut c_void)),
                            WM_APP + 3,
                            WPARAM(id as usize),
                            LPARAM(generation),
                        )
                    };
                }
                Ok(())
            }))?;
            items.Append(&item)?;
        } else {
            let item = MenuFlyoutItem::new()?;
            item.SetText(&text)?;
            item.SetIsEnabled(enabled)?;
            let id = info.wID as i32;
            item.Click(&RoutedEventHandler::new(move |_, _| {
                if id >= 1000 && alive(epoch) {
                    let _ = unsafe {
                        PostMessageW(
                            Some(HWND(owner as *mut c_void)),
                            WM_APP + 3,
                            WPARAM(id as usize),
                            LPARAM(generation),
                        )
                    };
                }
                Ok(())
            }))?;
            items.Append(&item)?;
        }
    }
    Ok(())
}

/// Copies a borrowed Win32 menu into a WinUI flyout. HWNDs and HMENU must remain
/// valid during the call. Returns false if the flyout could not be opened.
pub unsafe fn show(owner: isize, anchor: isize, source: isize, generation: isize) -> bool {
    match catch_unwind(AssertUnwindSafe(|| {
        show_inner(owner, anchor, source, generation)
    })) {
        Ok(result) => result,
        Err(_) => {
            hide();
            false
        }
    }
}

unsafe fn show_inner(owner: isize, anchor: isize, source: isize, generation: isize) -> bool {
    hide_inner();
    if owner == 0 || anchor == 0 || source == 0 {
        return false;
    }
    let epoch = STATE.with(|s| {
        let mut s = s.borrow_mut();
        s.anchor = anchor;
        s.epoch
    });
    let result = show_setup(owner, anchor, source, generation, epoch);
    if result.is_err() {
        clear_if_current(epoch);
        return false;
    }
    result.unwrap()
}

unsafe fn show_setup(
    owner: isize,
    anchor: isize,
    source: isize,
    generation: isize,
    epoch: u64,
) -> Result<bool> {
    initialize_runtime()?;
    let island = DesktopWindowXamlSource::new()?;
    STATE.with(|s| s.borrow_mut().island = Some(island.clone()));
    island.Initialize(window_id(HWND(anchor as *mut c_void))?)?;
    island.SiteBridge()?.MoveAndResize(RectInt32 {
        X: 0,
        Y: 0,
        Width: 1,
        Height: 1,
    })?;
    let target = Grid::new()?;
    let flyout = MenuFlyout::new()?;
    STATE.with(|s| s.borrow_mut().flyout = Some(flyout.clone()));
    flyout.Closed(&EventHandler::<IInspectable>::new(move |_, _| {
        if alive(epoch) {
            let _ = unsafe { ShowWindow(HWND(anchor as *mut c_void), SW_HIDE) };
        }
        Ok(())
    }))?;
    populate(
        HMENU(source as *mut c_void),
        &flyout.Items()?,
        owner,
        generation,
        epoch,
    )?;
    let options = FlyoutShowOptions::new()?;
    options.SetPlacement(FlyoutPlacementMode::TopEdgeAlignedLeft)?;
    STATE.with(|s| s.borrow_mut().options = Some(options));
    let opened = Arc::new(AtomicBool::new(false));
    let failed = Arc::new(AtomicBool::new(false));
    let opened_flag = opened.clone();
    let opened_token = flyout.Opened(&EventHandler::<IInspectable>::new(move |_, _| {
        opened_flag.store(true, Ordering::Release);
        Ok(())
    }))?;
    let failed_flag = failed.clone();
    let loaded_token = target.Loaded(&RoutedEventHandler::new(move |sender, _| {
        let context = STATE.with(|s| {
            let s = s.borrow();
            if s.epoch != epoch {
                None
            } else {
                s.flyout.clone().zip(s.options.clone())
            }
        });
        let result = context.ok_or_else(failure).and_then(|(flyout, options)| {
            sender
                .ok()
                .and_then(|sender| sender.cast::<DependencyObject>())
                .and_then(|target| flyout.ShowAtWithOptions(&target, &options))
        });
        if result.is_err() {
            failed_flag.store(true, Ordering::Release);
        }
        Ok(())
    }))?;
    island.SetContent(&target)?;
    let _ = ShowWindow(HWND(anchor as *mut c_void), SW_SHOWNOACTIVATE);
    let _ = SetForegroundWindow(HWND(anchor as *mut c_void));
    let deadline = Instant::now() + Duration::from_secs(2);
    while !opened.load(Ordering::Acquire)
        && !failed.load(Ordering::Acquire)
        && Instant::now() < deadline
        && alive(epoch)
    {
        let mut message = MSG::default();
        while PeekMessageW(&mut message, None, 0, 0, PM_REMOVE).as_bool() {
            if message.message == WM_QUIT {
                PostQuitMessage(message.wParam.0 as i32);
                failed.store(true, Ordering::Release);
                break;
            }
            let _ = TranslateMessage(&message);
            DispatchMessageW(&message);
        }
        if !opened.load(Ordering::Acquire) && !failed.load(Ordering::Acquire) {
            let _ = MsgWaitForMultipleObjectsEx(None, 20, QS_ALLINPUT, MWMO_INPUTAVAILABLE);
        }
    }
    let _ = target.RemoveLoaded(loaded_token);
    let _ = flyout.RemoveOpened(opened_token);
    let success = opened.load(Ordering::Acquire) && !failed.load(Ordering::Acquire) && alive(epoch);
    if !success {
        clear_if_current(epoch);
    }
    Ok(success)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn invalid_handles_fail_without_initializing_winui() {
        unsafe {
            assert!(!show(0, 0, 0, 0));
            assert!(!show(1, 0, 1, 0));
            assert!(!show(1, 1, 0, 0));
            hide();
        }
    }

    #[test]
    fn menu_item_copies_unicode_label_and_state() {
        unsafe {
            let menu = CreatePopupMenu().unwrap();
            AppendMenuW(
                menu,
                MF_STRING | MF_DISABLED | MF_CHECKED,
                1002,
                w!("Hello π"),
            )
            .unwrap();
            let (info, label) = menu_item(menu, 0).unwrap();
            assert_eq!("Hello π", label.to_string_lossy());
            assert_eq!(1002, info.wID);
            assert_ne!(info.fState.0 & MFS_CHECKED.0, 0);
            assert_ne!(info.fState.0 & MFS_DISABLED.0, 0);
            DestroyMenu(menu).unwrap();
        }
    }
}
