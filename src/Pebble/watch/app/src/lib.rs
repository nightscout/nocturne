//! The Nocturne Pebble watchface. The SDK's wscript builds this as a static library per platform
//! and links it into each platform's app binary; `main` is the app's entry point.
#![no_std]

mod dict;
mod draw;
mod ffi;
mod global;
mod health;

use core::ffi::{c_int, c_void};
use core::ptr;

use nocturne_pebble_core::geometry::Rect;
use nocturne_pebble_core::message::Key;
use nocturne_pebble_core::state::{Alert, AlertLevel, GlucoseState, Graph, Reading};

use crate::dict::Received;
use crate::draw::Canvas;
use crate::ffi::{
    AppLogLevel, AppMessageResult, AppTimer, Color, ConnectionHandlers, DictionaryIterator,
    GContext, GRect, Layer, TimeUnits, Tm, VibePattern, Window, WindowHandlers,
};
use crate::global::Global;

/// Sized for the largest message the phone sends (every key, full strings, the 36-slot graph)
/// with headroom. The watch sends a one-byte Refresh, and two hours of health minutes.
const INBOX_SIZE: u32 = 512;
const OUTBOX_SIZE: u32 = if cfg!(feature = "aplite") { 64 } else { 320 };

const REFRESH_RETRIES: u8 = 4;
const REFRESH_RETRY_MS: u32 = 2_000;

/// Strictly additive to the phone's own alarm (Prelude ADR 0002 D6): the phone stays the armed
/// alarm, and a buzz here is a courtesy.
const URGENT_PATTERN: [u32; 5] = [600, 200, 600, 200, 600];

/// Where each persisted value lives.
#[repr(u32)]
#[derive(Clone, Copy)]
enum PersistKey {
    Reading = 1,
    Graph = 2,
    ServerAlert = 3,
    SendsAlerts = 4,
}

struct App {
    window: *mut Window,
    face: *mut Layer,
    refresh_timer: *mut AppTimer,
    refresh_attempts: u8,
    state: GlucoseState,
}

static APP: Global<App> = Global::new(App {
    window: ptr::null_mut(),
    face: ptr::null_mut(),
    refresh_timer: ptr::null_mut(),
    refresh_attempts: 0,
    state: GlucoseState::new(),
});

fn now() -> i64 {
    // SAFETY: a null argument asks only for the return value.
    i64::from(unsafe { ffi::time(ptr::null_mut()) })
}

fn redraw(app: &App) {
    if !app.face.is_null() {
        // SAFETY: `face` is the layer created in `window_load` and destroyed only in `window_unload`,
        // which nulls it.
        unsafe { ffi::layer_mark_dirty(app.face) }
    }
}

// --- Persistence -------------------------------------------------------------------------------

fn read_persisted<const N: usize>(key: PersistKey) -> Option<[u8; N]> {
    let mut buffer = [0u8; N];
    // SAFETY: the buffer is valid for `N` bytes.
    let read =
        unsafe { ffi::persist_read_data(key as u32, buffer.as_mut_ptr().cast::<c_void>(), N) };
    (usize::try_from(read).ok() == Some(N)).then_some(buffer)
}

fn write_persisted(key: PersistKey, bytes: &[u8]) {
    // SAFETY: `bytes` is valid for its length.
    unsafe { ffi::persist_write_data(key as u32, bytes.as_ptr().cast::<c_void>(), bytes.len()) };
}

fn load_state(state: &mut GlucoseState) {
    if let Some(reading) = read_persisted::<{ Reading::ENCODED_LEN }>(PersistKey::Reading)
        .and_then(|b| Reading::decode(&b))
    {
        state.reading = reading;
    }
    if let Some(graph) =
        read_persisted::<{ Graph::ENCODED_LEN }>(PersistKey::Graph).and_then(|b| Graph::decode(&b))
    {
        state.graph = graph;
    }
    let sends_alerts = read_persisted::<1>(PersistKey::SendsAlerts) == Some([1]);
    let alert = read_persisted::<{ Alert::ENCODED_LEN }>(PersistKey::ServerAlert)
        .and_then(|b| Alert::decode(&b))
        .unwrap_or_default();
    state.restore_server_alerts(alert, sends_alerts, now());
}

fn save_alerts(state: &GlucoseState) {
    let (alert, sends_alerts) = state.server_alerts();
    write_persisted(PersistKey::ServerAlert, &alert.encode());
    write_persisted(PersistKey::SendsAlerts, &[u8::from(sends_alerts)]);
}

fn save_state(state: &GlucoseState) {
    write_persisted(PersistKey::Reading, &state.reading.encode());
    write_persisted(PersistKey::Graph, &state.graph.encode());
}

// --- Asking the phone for data -----------------------------------------------------------------

/// Asks the phone for the current data: Prelude answers at once, PebbleKit JS once it has started.
fn request_refresh(app: &mut App) {
    app.refresh_attempts = 0;
    cancel_refresh_timer(app);
    send_refresh(app);
}

fn cancel_refresh_timer(app: &mut App) {
    if !app.refresh_timer.is_null() {
        // SAFETY: the timer is live: it is nulled when it fires or is cancelled.
        unsafe { ffi::app_timer_cancel(app.refresh_timer) };
        app.refresh_timer = ptr::null_mut();
    }
}

fn send_refresh(app: &mut App) {
    if !ffi::connection_service_peek_pebble_app_connection() {
        return;
    }
    app.refresh_attempts = app.refresh_attempts.saturating_add(1);

    let mut out: *mut DictionaryIterator = ptr::null_mut();
    // SAFETY: `out` is valid to write; on OK it points at the outbox until `app_message_outbox_send`.
    let begun = unsafe { ffi::app_message_outbox_begin(&raw mut out) };
    // SAFETY: as above.
    let sent = begun == AppMessageResult::OK
        && unsafe { ffi::dict_write_uint8(out, Key::Refresh.id(), 1) }.0 == 0
        && ffi::app_message_outbox_send() == AppMessageResult::OK;
    if !sent {
        schedule_refresh_retry(app);
    }
}

/// Backs off: 2 s, 4 s, 8 s.
fn schedule_refresh_retry(app: &mut App) {
    if !app.refresh_timer.is_null() || app.refresh_attempts >= REFRESH_RETRIES {
        return;
    }
    let delay = REFRESH_RETRY_MS << app.refresh_attempts.saturating_sub(1);
    app.refresh_timer = ffi::app_timer_register(delay, Some(on_refresh_timer), ptr::null_mut());
}

extern "C" fn on_refresh_timer(_data: *mut c_void) {
    APP.with(|app| {
        app.refresh_timer = ptr::null_mut();
        send_refresh(app);
    });
}

extern "C" fn on_outbox_sent(_iterator: *mut DictionaryIterator, _context: *mut c_void) {
    APP.with(|app| app.refresh_attempts = 0);
}

extern "C" fn on_outbox_failed(
    _iterator: *mut DictionaryIterator,
    reason: AppMessageResult,
    _context: *mut c_void,
) {
    log_warning(c"Refresh not delivered: %d", reason);
    APP.with(schedule_refresh_retry);
}

// --- Receiving ---------------------------------------------------------------------------------

/// An urgent alert buzzes always; a warning keeps to the watch's Quiet Time; info does not buzz.
fn buzz(level: AlertLevel) {
    match level {
        AlertLevel::Urgent => {
            let pattern = VibePattern {
                durations: URGENT_PATTERN.as_ptr(),
                num_segments: u32::try_from(URGENT_PATTERN.len()).unwrap_or(0),
            };
            // SAFETY: the durations are a static array of `num_segments` values.
            unsafe { ffi::vibes_enqueue_custom_pattern(pattern) };
        }
        AlertLevel::Warning if !ffi::quiet_time_is_active() => ffi::vibes_double_pulse(),
        AlertLevel::Warning | AlertLevel::Info | AlertLevel::None => {}
    }
}

extern "C" fn on_inbox_received(iterator: *mut DictionaryIterator, _context: *mut c_void) {
    // SAFETY: the SDK passes the received dictionary's iterator, valid for this callback, and the
    // message is dropped before it returns.
    let message = unsafe { Received::new(iterator) };
    APP.with(|app| {
        let applied = app.state.apply(&message, now());
        if applied.persist {
            save_state(&app.state);
        }
        if applied.persist_alert {
            save_alerts(&app.state);
        }
        if let Some(level) = applied.buzz {
            buzz(level);
        }
        if applied.js_ready {
            request_refresh(app);
        }
        if let Some(from) = applied.health_from {
            health::send(from, now());
        }
        if applied.redraw {
            redraw(app);
        }
    });
}

extern "C" fn on_inbox_dropped(reason: AppMessageResult, _context: *mut c_void) {
    log_warning(c"Message dropped: %d", reason);
}

fn log_warning(format: &core::ffi::CStr, reason: AppMessageResult) {
    // SAFETY: the format takes one int, which is passed.
    unsafe {
        ffi::app_log(
            AppLogLevel::Warning,
            c"lib.rs".as_ptr(),
            c_int::try_from(line!()).unwrap_or(0),
            format.as_ptr(),
            c_int::try_from(reason.0).unwrap_or(c_int::MAX),
        );
    }
}

// --- System events -----------------------------------------------------------------------------

extern "C" fn on_tick(_tick_time: *mut Tm, _units_changed: u8) {
    APP.with(|app| redraw(app));
}

extern "C" fn on_app_connection(connected: bool) {
    APP.with(|app| {
        redraw(app);
        if connected {
            request_refresh(app);
        }
    });
}

#[cfg(not(feature = "aplite"))]
extern "C" fn on_unobstructed_did_change(_context: *mut c_void) {
    APP.with(|app| redraw(app));
}

extern "C" fn on_face_update(layer: *mut Layer, ctx: *mut GContext) {
    // SAFETY: the SDK passes the layer being drawn and its context, both valid for this call.
    let (bounds, canvas) = unsafe { (ffi::layer_get_unobstructed_bounds(layer), Canvas::new(ctx)) };
    let phone = ffi::connection_service_peek_pebble_app_connection();
    let now = now();
    APP.with(|app| draw::draw(&canvas, rect(bounds), now, phone, &app.state));
}

const fn rect(r: GRect) -> Rect {
    Rect::new(r.origin.x, r.origin.y, r.size.w, r.size.h)
}

// --- Lifecycle ---------------------------------------------------------------------------------

extern "C" fn window_load(window: *mut Window) {
    // SAFETY: the SDK passes the window being loaded.
    let root = unsafe { ffi::window_get_root_layer(window) };
    // SAFETY: `root` is the window's root layer.
    let face = ffi::layer_create(unsafe { ffi::layer_get_bounds(root) });
    // SAFETY: `face` was just created and `root` is live.
    unsafe {
        ffi::layer_set_update_proc(face, Some(on_face_update));
        ffi::layer_add_child(root, face);
    }
    APP.with(|app| app.face = face);
}

extern "C" fn window_unload(_window: *mut Window) {
    APP.with(|app| {
        // SAFETY: `face` was created in `window_load` and is destroyed only here.
        unsafe { ffi::layer_destroy(app.face) };
        app.face = ptr::null_mut();
    });
}

// `init` and `deinit` stay out of `main`'s frame, which is live under every callback: the older
// firmware gives an app 2 KB of stack, and its text layout runs on it too.
#[inline(never)]
fn init() {
    let window = ffi::window_create();
    APP.with(|app| {
        load_state(&mut app.state);
        app.window = window;
    });

    // SAFETY: `window` was just created. Pushing runs `window_load`, so it is outside `APP.with`.
    unsafe {
        ffi::window_set_background_color(window, Color::Black.gcolor());
        ffi::window_set_window_handlers(
            window,
            WindowHandlers {
                load: Some(window_load),
                appear: None,
                disappear: None,
                unload: Some(window_unload),
            },
        );
        ffi::window_stack_push(window, false);
    }

    ffi::tick_timer_service_subscribe(TimeUnits::Minute, Some(on_tick));
    ffi::connection_service_subscribe(ConnectionHandlers {
        pebble_app_connection_handler: Some(on_app_connection),
        pebblekit_connection_handler: None,
    });
    #[cfg(not(feature = "aplite"))]
    // SAFETY: the handlers are plain functions and the context is unused.
    unsafe {
        ffi::unobstructed_area_service_subscribe(
            ffi::UnobstructedAreaHandlers {
                will_change: None,
                change: None,
                did_change: Some(on_unobstructed_did_change),
            },
            ptr::null_mut(),
        );
    }

    ffi::app_message_register_inbox_received(Some(on_inbox_received));
    ffi::app_message_register_inbox_dropped(Some(on_inbox_dropped));
    ffi::app_message_register_outbox_sent(Some(on_outbox_sent));
    ffi::app_message_register_outbox_failed(Some(on_outbox_failed));
    ffi::app_message_open(INBOX_SIZE, OUTBOX_SIZE);

    APP.with(request_refresh);
}

#[inline(never)]
fn deinit() {
    APP.with(cancel_refresh_timer);
    ffi::tick_timer_service_unsubscribe();
    ffi::connection_service_unsubscribe();
    #[cfg(not(feature = "aplite"))]
    ffi::unobstructed_area_service_unsubscribe();
    ffi::app_message_deregister_callbacks();
    if let Some(window) = APP.with(|app| app.window) {
        // SAFETY: the window was created in `init`; destroying it runs `window_unload`, so it is
        // outside `APP.with`.
        unsafe { ffi::window_destroy(window) };
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn main() -> c_int {
    init();
    ffi::app_event_loop();
    deinit();
    0
}

#[cfg(not(test))]
#[panic_handler]
fn panic(_info: &core::panic::PanicInfo<'_>) -> ! {
    // SAFETY: a constant message with no arguments.
    unsafe {
        ffi::app_log(AppLogLevel::Error, c"lib.rs".as_ptr(), 0, c"panic".as_ptr());
    }
    // An undefined instruction: the firmware ends the app and reports the crash.
    #[cfg(target_arch = "arm")]
    // SAFETY: `udf` traps; nothing after it runs.
    unsafe {
        core::arch::asm!("udf #0", options(noreturn));
    }
    #[cfg(not(target_arch = "arm"))]
    loop {
        core::hint::spin_loop();
    }
}
