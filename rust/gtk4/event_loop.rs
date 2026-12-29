//! GTK 4 main-loop ownership and deferred work on the default GLib context.
use crate::gtk::*;
use std::{
    collections::VecDeque,
    panic::{catch_unwind, AssertUnwindSafe},
    ptr::{null_mut, NonNull},
    sync::{Arc, Mutex},
};

type Job = Box<dyn FnOnce() + Send>;

struct Queue {
    jobs: VecDeque<Job>,
    idle_id: Option<u32>,
    accepting: bool,
}

/// A producer handle that can be shared with worker threads.
#[derive(Clone)]
pub(super) struct Dispatcher(Arc<Mutex<Queue>>);

impl Dispatcher {
    /// Queue work for the GTK UI thread. The callback never runs inline.
    pub(super) fn post(&self, job: impl FnOnce() + Send + 'static) -> bool {
        let mut queue = self.0.lock().unwrap();
        if !queue.accepting {
            return false;
        }
        queue.jobs.push_back(Box::new(job));
        if queue.idle_id.is_none() {
            let data = Box::into_raw(Box::new(self.clone())).cast();
            queue.idle_id = Some(unsafe {
                g_idle_add_full(
                    G_PRIORITY_DEFAULT_IDLE as i32,
                    Some(dispatch),
                    data,
                    Some(release),
                )
            });
        }
        true
    }

    fn close(&self) {
        let (idle_id, jobs) = {
            let mut queue = self.0.lock().unwrap();
            queue.accepting = false;
            (queue.idle_id.take(), std::mem::take(&mut queue.jobs))
        };
        // GLib can release callback data synchronously during source removal.
        if let Some(id) = idle_id {
            unsafe { g_source_remove(id) };
        }
        drop(jobs);
    }
}

/// Owns the default context's GTK main loop on the initialized UI thread.
pub(super) struct EventLoop {
    native: NonNull<GMainLoop>,
    dispatch: Dispatcher,
}

impl EventLoop {
    /// Create on the GTK UI thread, which must be the only thread that runs the
    /// default GLib context. This loop is used for one application lifetime.
    pub(super) unsafe fn new() -> Result<Self, &'static str> {
        let native = NonNull::new(g_main_loop_new(null_mut(), 0))
            .ok_or("could not create the GTK 4 loop")?;
        let dispatch = Dispatcher(Arc::new(Mutex::new(Queue {
            jobs: VecDeque::new(),
            idle_id: None,
            accepting: true,
        })));
        Ok(Self { native, dispatch })
    }

    pub(super) fn dispatcher(&self) -> Dispatcher {
        self.dispatch.clone()
    }

    pub(super) fn run(&self) {
        let accepting = self.dispatch.0.lock().unwrap().accepting;
        if accepting {
            unsafe { g_main_loop_run(self.native.as_ptr()) };
            self.dispatch.close();
        }
    }

    pub(super) fn quit(&self) {
        self.dispatch.close();
        unsafe { g_main_loop_quit(self.native.as_ptr()) };
    }
}

impl Drop for EventLoop {
    fn drop(&mut self) {
        self.dispatch.close();
        unsafe { g_main_loop_unref(self.native.as_ptr()) };
    }
}

unsafe extern "C" fn dispatch(data: gpointer) -> gboolean {
    // A callback may quit the loop and destroy the idle source it runs in.
    let dispatcher = (&*data.cast::<Dispatcher>()).clone();
    let job = dispatcher.0.lock().unwrap().jobs.pop_front();
    if let Some(job) = job {
        if catch_unwind(AssertUnwindSafe(job)).is_err() {
            eprintln!("GTK 4 UI callback panicked");
        }
    }
    let mut queue = dispatcher.0.lock().unwrap();
    if queue.jobs.is_empty() {
        queue.idle_id = None;
        return 0;
    }
    1
}

unsafe extern "C" fn release(data: gpointer) {
    drop(Box::from_raw(data.cast::<Dispatcher>()));
}
