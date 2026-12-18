//! App state reachable from the SDK's C callbacks.

use core::cell::{Cell, UnsafeCell};

/// A value the app's callbacks share. A Pebble app runs on one thread: `main` and every SDK
/// callback run on the app's event loop, one at a time.
pub(crate) struct Global<T> {
    value: UnsafeCell<T>,
    borrowed: Cell<bool>,
}

// SAFETY: there is one thread (see the type's docs), so the value is never reached from two.
unsafe impl<T> Sync for Global<T> {}

impl<T> Global<T> {
    pub(crate) const fn new(value: T) -> Self {
        Self {
            value: UnsafeCell::new(value),
            borrowed: Cell::new(false),
        }
    }

    /// Runs `f` with the value, or returns None if `f` would nest inside another `with`: some SDK
    /// calls run a callback before they return (`window_stack_push` runs the window's `load`).
    pub(crate) fn with<R>(&self, f: impl FnOnce(&mut T) -> R) -> Option<R> {
        if self.borrowed.replace(true) {
            return None;
        }
        // SAFETY: the flag above admits one borrow at a time on the one thread, so this is the only
        // reference to the value until it is cleared below.
        let result = f(unsafe { &mut *self.value.get() });
        self.borrowed.set(false);
        Some(result)
    }
}
