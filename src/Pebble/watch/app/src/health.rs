//! Answers the phone's request for health minutes. An answer that cannot be sent is dropped: the
//! phone asks again from the same minute.

use core::ptr;

use nocturne_pebble_core::health::Access;
use nocturne_pebble_core::message::Key;

use crate::ffi::{self, AppMessageResult, DictionaryIterator};

/// Runs `write` on a fresh outbox message, and sends it.
fn send_message(write: impl FnOnce(*mut DictionaryIterator)) {
    let mut out: *mut DictionaryIterator = ptr::null_mut();
    // SAFETY: `out` is valid to write; on OK it points at the outbox until the send below.
    if unsafe { ffi::app_message_outbox_begin(&raw mut out) } == AppMessageResult::OK {
        write(out);
        ffi::app_message_outbox_send();
    }
}

fn write_uint(out: *mut DictionaryIterator, key: Key, value: i64) {
    // SAFETY: `out` is the open outbox (see `send_message`).
    unsafe { ffi::dict_write_uint32(out, key.id(), u32::try_from(value).unwrap_or(0)) };
}

fn send_access(access: Access) {
    send_message(|out| write_uint(out, Key::HealthAccess, access as i64));
}

/// The original Pebble has no health service.
#[cfg(feature = "aplite")]
pub(crate) fn send(_from: u32, _now: i64) {
    send_access(Access::Unsupported);
}

#[cfg(not(feature = "aplite"))]
pub(crate) use with_service::send;

#[cfg(not(feature = "aplite"))]
mod with_service {
    use core::ptr;

    use nocturne_pebble_core::health::{Access, MAX_MINUTES, Minute, Minutes, finished, minute_of};
    use nocturne_pebble_core::message::Key;

    use super::{send_access, send_message, write_uint};
    use crate::ffi::{self, DictionaryIterator, HealthMetric, HealthMinuteData, time_t};
    use crate::global::Global;

    struct Buffers {
        history: [HealthMinuteData; MAX_MINUTES],
        minutes: Minutes,
    }

    /// Too large for the 2 KB stack of the older watches.
    static BUFFERS: Global<Buffers> = Global::new(Buffers {
        history: [HealthMinuteData::EMPTY; MAX_MINUTES],
        minutes: Minutes::new(),
    });

    /// Sends the finished minutes from `start` on; false when the firmware gave none at all.
    #[inline(never)]
    fn send_minutes(start: i64, now: i64) -> bool {
        let Ok(mut first) = time_t::try_from(start) else {
            return false;
        };
        let sent = BUFFERS.with(|buffers| {
            // SAFETY: the buffer holds MAX_MINUTES records, `first` is valid to read and write, and the
            // end may be null.
            let given = unsafe {
                ffi::health_service_get_minute_history(
                    buffers.history.as_mut_ptr(),
                    u32::try_from(MAX_MINUTES).unwrap_or(0),
                    &raw mut first,
                    ptr::null_mut(),
                )
            };
            if given == 0 {
                return false;
            }
            let first = i64::from(first);
            let (count, next) = finished(first, usize::try_from(given).unwrap_or(0), now);
            let history = buffers.history.iter().take(count);
            buffers.minutes.set(history.map(|minute| Minute {
                steps: minute.steps,
                heart_rate: minute.heart_rate_bpm,
                is_invalid: minute.is_invalid(),
            }));
            send_message(|out| {
                write_uint(out, Key::HealthAccess, Access::Allowed as i64);
                write_uint(out, Key::HealthEnd, next);
                if count > 0 {
                    write_uint(out, Key::HealthStart, first);
                    write_bytes(out, Key::HealthSteps, buffers.minutes.steps());
                    write_bytes(out, Key::HealthHeart, buffers.minutes.heart_rate());
                }
            });
            true
        });
        sent.unwrap_or(false)
    }

    fn write_bytes(out: *mut DictionaryIterator, key: Key, bytes: &[u8]) {
        let size = u16::try_from(bytes.len()).unwrap_or(0);
        // SAFETY: `out` is the open outbox (see `send_message`), and `bytes` is valid for its length.
        unsafe { ffi::dict_write_data(out, key.id(), bytes.as_ptr(), size) };
    }

    pub(crate) fn send(from: u32, now: i64) {
        if send_minutes(minute_of(i64::from(from)), now) {
            return;
        }
        let today = ffi::time_start_of_today();
        let mask = ffi::health_service_metric_accessible(
            HealthMetric::STEP_COUNT,
            today,
            time_t::try_from(now).unwrap_or(today),
        );
        match Access::from_mask(u32::from(mask)) {
            // The read failed. Without an answer the phone asks again.
            Access::Allowed => {}
            access => send_access(access),
        }
    }
}
