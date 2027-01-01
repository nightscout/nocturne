//! The parts of the Pebble SDK this app calls, transcribed from `pebble.h` (SDK 4.44).
//!
//! The SDK compiles C with short enums, which Rust's thumb targets match (`c_enum_min_bits` 8):
//! an enum argument is a `#[repr(u8)]` Rust enum. A value the SDK returns or writes is a newtype
//! over its integer instead, since a value outside a Rust enum's variants is undefined behaviour.
#![allow(non_camel_case_types)] // C type names.

use core::ffi::{CStr, c_char, c_int, c_void};
use core::marker::{PhantomData, PhantomPinned};

macro_rules! opaque {
    ($($name:ident),* $(,)?) => {$(
        #[repr(C)]
        pub(crate) struct $name {
            _private: [u8; 0],
            _marker: PhantomData<(*mut u8, PhantomPinned)>,
        }
    )*};
}

opaque!(
    Window,
    Layer,
    GContext,
    AppTimer,
    DictionaryIterator,
    Tuple,
    Tm,
    FontInfo
);

pub(crate) type GFont = *mut FontInfo;
/// `time_t` is `long` on the watch (`-Dtime_t=long`): 32 bits.
pub(crate) type time_t = i32;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct GPoint {
    pub(crate) x: i16,
    pub(crate) y: i16,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct GSize {
    pub(crate) w: i16,
    pub(crate) h: i16,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct GRect {
    pub(crate) origin: GPoint,
    pub(crate) size: GSize,
}

/// `GColor8`: two bits each of alpha, red, green and blue.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct GColor {
    pub(crate) argb: u8,
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum GTextOverflowMode {
    WordWrap = 0,
    TrailingEllipsis = 1,
    Fill = 2,
}

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum GTextAlignment {
    Left = 0,
    Center = 1,
    Right = 2,
}

/// The corners a rounded rectangle rounds (`GCornerMask`).
#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum GCornerMask {
    None = 0,
    All = 0b1111,
}

/// `TimeUnits`, the tick service's granularity.
#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum TimeUnits {
    Minute = 1 << 1,
}

/// `AppLogLevel`.
#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum AppLogLevel {
    Error = 1,
    Warning = 50,
}

/// `TupleType`, read out of a received tuple's header.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum TupleType {
    ByteArray,
    CString,
    Uint,
    Int,
}

impl TupleType {
    pub(crate) const fn from_byte(value: u8) -> Option<Self> {
        match value {
            0 => Some(Self::ByteArray),
            1 => Some(Self::CString),
            2 => Some(Self::Uint),
            3 => Some(Self::Int),
            _ => None,
        }
    }
}

/// `AppMessageResult`. Its codes reach `1 << 13`, past a byte.
#[repr(transparent)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct AppMessageResult(pub u32);

impl AppMessageResult {
    pub(crate) const OK: Self = Self(0);
}

/// `DictionaryResult`.
#[repr(transparent)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) struct DictionaryResult(pub u32);

/// The system fonts this face uses (`pebble_fonts.h`).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum SystemFont {
    Gothic18,
    Gothic18Bold,
    Gothic24,
    Gothic24Bold,
    Gothic28Bold,
    Bitham42Bold,
    Leco32BoldNumbers,
    Leco42Numbers,
}

impl SystemFont {
    /// The font's `FONT_KEY_*` value.
    const fn key(self) -> &'static CStr {
        match self {
            Self::Gothic18 => c"RESOURCE_ID_GOTHIC_18",
            Self::Gothic18Bold => c"RESOURCE_ID_GOTHIC_18_BOLD",
            Self::Gothic24 => c"RESOURCE_ID_GOTHIC_24",
            Self::Gothic24Bold => c"RESOURCE_ID_GOTHIC_24_BOLD",
            Self::Gothic28Bold => c"RESOURCE_ID_GOTHIC_28_BOLD",
            Self::Bitham42Bold => c"RESOURCE_ID_BITHAM_42_BOLD",
            Self::Leco32BoldNumbers => c"RESOURCE_ID_LECO_32_BOLD_NUMBERS",
            Self::Leco42Numbers => c"RESOURCE_ID_LECO_42_NUMBERS",
        }
    }

    pub(crate) fn load(self) -> GFont {
        // SAFETY: the key is a NUL-terminated `FONT_KEY_*` string that lives for the whole program.
        unsafe { fonts_get_system_font(self.key().as_ptr()) }
    }
}

/// The colours this face uses, from `gcolor_definitions.h`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum Color {
    Black,
    White,
    DarkGray,
    LightGray,
    Red,
    Orange,
    TiffanyBlue,
    PictonBlue,
    JazzberryJam,
    MidnightGreen,
}

impl Color {
    pub(crate) const fn gcolor(self) -> GColor {
        GColor {
            argb: match self {
                Self::Black => 0b1100_0000,
                Self::White => 0b1111_1111,
                Self::DarkGray => 0b1101_0101,
                Self::LightGray => 0b1110_1010,
                Self::Red => 0b1111_0000,
                Self::Orange => 0b1111_0100,
                Self::TiffanyBlue => 0b1100_1010,
                Self::PictonBlue => 0b1101_1011,
                Self::JazzberryJam => 0b1110_0001,
                Self::MidnightGreen => 0b1100_0101,
            },
        }
    }
}

pub(crate) type WindowHandler = Option<extern "C" fn(window: *mut Window)>;

#[repr(C)]
pub(crate) struct WindowHandlers {
    pub(crate) load: WindowHandler,
    pub(crate) appear: WindowHandler,
    pub(crate) disappear: WindowHandler,
    pub(crate) unload: WindowHandler,
}

pub(crate) type LayerUpdateProc = Option<extern "C" fn(layer: *mut Layer, ctx: *mut GContext)>;
pub(crate) type TickHandler = Option<extern "C" fn(tick_time: *mut Tm, units_changed: u8)>;
pub(crate) type ConnectionHandler = Option<extern "C" fn(connected: bool)>;

#[repr(C)]
pub(crate) struct ConnectionHandlers {
    pub(crate) pebble_app_connection_handler: ConnectionHandler,
    pub(crate) pebblekit_connection_handler: ConnectionHandler,
}

#[cfg(not(feature = "aplite"))]
#[repr(C)]
pub(crate) struct UnobstructedAreaHandlers {
    pub(crate) will_change: Option<extern "C" fn(final_area: GRect, context: *mut c_void)>,
    pub(crate) change: Option<extern "C" fn(progress: i32, context: *mut c_void)>,
    pub(crate) did_change: Option<extern "C" fn(context: *mut c_void)>,
}

pub(crate) type AppMessageInboxReceived =
    Option<extern "C" fn(iterator: *mut DictionaryIterator, context: *mut c_void)>;
pub(crate) type AppMessageInboxDropped =
    Option<extern "C" fn(reason: AppMessageResult, context: *mut c_void)>;
pub(crate) type AppMessageOutboxSent =
    Option<extern "C" fn(iterator: *mut DictionaryIterator, context: *mut c_void)>;
pub(crate) type AppMessageOutboxFailed = Option<
    extern "C" fn(
        iterator: *mut DictionaryIterator,
        reason: AppMessageResult,
        context: *mut c_void,
    ),
>;
pub(crate) type AppTimerCallback = Option<extern "C" fn(data: *mut c_void)>;

#[repr(C)]
pub(crate) struct VibePattern {
    pub(crate) durations: *const u32,
    pub(crate) num_segments: u32,
}

/// One minute of `health_service_get_minute_history`: 12 bytes.
#[cfg(not(feature = "aplite"))]
#[repr(C)]
#[derive(Clone, Copy)]
pub(crate) struct HealthMinuteData {
    pub(crate) steps: u8,
    orientation: u8,
    vmc: u16,
    /// `is_invalid` in the lowest bit, then the light level.
    flags: u8,
    pub(crate) heart_rate_bpm: u8,
    reserved: [u8; 6],
}

#[cfg(not(feature = "aplite"))]
impl HealthMinuteData {
    pub(crate) const EMPTY: Self = Self {
        steps: 0,
        orientation: 0,
        vmc: 0,
        flags: 0,
        heart_rate_bpm: 0,
        reserved: [0; 6],
    };

    pub(crate) const fn is_invalid(&self) -> bool {
        self.flags & 1 != 0
    }
}

#[cfg(not(feature = "aplite"))]
const _: () = assert!(size_of::<HealthMinuteData>() == 12);

#[cfg(not(feature = "aplite"))]
#[repr(transparent)]
#[derive(Clone, Copy)]
pub(crate) struct HealthMetric(u8);

#[cfg(not(feature = "aplite"))]
impl HealthMetric {
    pub(crate) const STEP_COUNT: Self = Self(0);
}

unsafe extern "C" {
    pub(crate) safe fn window_create() -> *mut Window;
    pub(crate) fn window_set_background_color(window: *mut Window, background_color: GColor);
    pub(crate) fn window_set_window_handlers(window: *mut Window, handlers: WindowHandlers);
    pub(crate) fn window_stack_push(window: *mut Window, animated: bool);
    pub(crate) fn window_get_root_layer(window: *const Window) -> *mut Layer;
    pub(crate) fn window_destroy(window: *mut Window);

    pub(crate) safe fn layer_create(frame: GRect) -> *mut Layer;
    pub(crate) fn layer_set_update_proc(layer: *mut Layer, update_proc: LayerUpdateProc);
    pub(crate) fn layer_add_child(parent: *mut Layer, child: *mut Layer);
    pub(crate) fn layer_destroy(layer: *mut Layer);
    pub(crate) fn layer_mark_dirty(layer: *mut Layer);
    pub(crate) fn layer_get_bounds(layer: *const Layer) -> GRect;
    #[cfg(not(feature = "aplite"))]
    pub(crate) fn layer_get_unobstructed_bounds(layer: *const Layer) -> GRect;

    fn fonts_get_system_font(font_key: *const c_char) -> GFont;
    pub(crate) fn graphics_draw_text(
        ctx: *mut GContext,
        text: *const c_char,
        font: GFont,
        box_: GRect,
        overflow_mode: GTextOverflowMode,
        alignment: GTextAlignment,
        text_attributes: *mut c_void,
    );
    pub(crate) fn graphics_text_layout_get_content_size(
        text: *const c_char,
        font: GFont,
        box_: GRect,
        overflow_mode: GTextOverflowMode,
        alignment: GTextAlignment,
    ) -> GSize;
    pub(crate) fn graphics_context_set_text_color(ctx: *mut GContext, color: GColor);
    pub(crate) fn graphics_context_set_fill_color(ctx: *mut GContext, color: GColor);
    pub(crate) fn graphics_context_set_stroke_color(ctx: *mut GContext, color: GColor);
    pub(crate) fn graphics_context_set_stroke_width(ctx: *mut GContext, stroke_width: u8);
    pub(crate) fn graphics_context_set_antialiased(ctx: *mut GContext, enable: bool);
    pub(crate) fn graphics_fill_rect(
        ctx: *mut GContext,
        rect: GRect,
        corner_radius: u16,
        corner_mask: GCornerMask,
    );
    pub(crate) fn graphics_fill_circle(ctx: *mut GContext, p: GPoint, radius: u16);
    pub(crate) fn graphics_draw_line(ctx: *mut GContext, p0: GPoint, p1: GPoint);
    #[cfg(not(feature = "color"))]
    pub(crate) fn graphics_draw_pixel(ctx: *mut GContext, point: GPoint);

    pub(crate) safe fn tick_timer_service_subscribe(tick_units: TimeUnits, handler: TickHandler);
    pub(crate) safe fn tick_timer_service_unsubscribe();
    pub(crate) safe fn connection_service_subscribe(conn_handlers: ConnectionHandlers);
    pub(crate) safe fn connection_service_unsubscribe();
    pub(crate) safe fn connection_service_peek_pebble_app_connection() -> bool;
    #[cfg(not(feature = "aplite"))]
    pub(crate) fn unobstructed_area_service_subscribe(
        handlers: UnobstructedAreaHandlers,
        context: *mut c_void,
    );
    #[cfg(not(feature = "aplite"))]
    pub(crate) safe fn unobstructed_area_service_unsubscribe();

    pub(crate) safe fn app_message_open(size_inbound: u32, size_outbound: u32) -> AppMessageResult;
    pub(crate) safe fn app_message_register_inbox_received(
        callback: AppMessageInboxReceived,
    ) -> AppMessageInboxReceived;
    pub(crate) safe fn app_message_register_inbox_dropped(
        callback: AppMessageInboxDropped,
    ) -> AppMessageInboxDropped;
    pub(crate) safe fn app_message_register_outbox_sent(
        callback: AppMessageOutboxSent,
    ) -> AppMessageOutboxSent;
    pub(crate) safe fn app_message_register_outbox_failed(
        callback: AppMessageOutboxFailed,
    ) -> AppMessageOutboxFailed;
    pub(crate) safe fn app_message_deregister_callbacks();
    pub(crate) fn app_message_outbox_begin(
        iterator: *mut *mut DictionaryIterator,
    ) -> AppMessageResult;
    pub(crate) safe fn app_message_outbox_send() -> AppMessageResult;
    pub(crate) fn dict_find(iter: *const DictionaryIterator, key: u32) -> *mut Tuple;
    pub(crate) fn dict_write_uint8(
        iter: *mut DictionaryIterator,
        key: u32,
        value: u8,
    ) -> DictionaryResult;

    pub(crate) fn dict_write_uint32(
        iter: *mut DictionaryIterator,
        key: u32,
        value: u32,
    ) -> DictionaryResult;
    #[cfg(not(feature = "aplite"))]
    pub(crate) fn dict_write_data(
        iter: *mut DictionaryIterator,
        key: u32,
        data: *const u8,
        size: u16,
    ) -> DictionaryResult;

    #[cfg(not(feature = "aplite"))]
    pub(crate) fn health_service_get_minute_history(
        minute_data: *mut HealthMinuteData,
        max_records: u32,
        time_start: *mut time_t,
        time_end: *mut time_t,
    ) -> u32;
    #[cfg(not(feature = "aplite"))]
    pub(crate) safe fn health_service_metric_accessible(
        metric: HealthMetric,
        time_start: time_t,
        time_end: time_t,
    ) -> u8;
    #[cfg(not(feature = "aplite"))]
    pub(crate) safe fn time_start_of_today() -> time_t;

    pub(crate) safe fn app_timer_register(
        timeout_ms: u32,
        callback: AppTimerCallback,
        callback_data: *mut c_void,
    ) -> *mut AppTimer;
    pub(crate) fn app_timer_cancel(timer_handle: *mut AppTimer);

    pub(crate) fn persist_read_data(key: u32, buffer: *mut c_void, buffer_size: usize) -> c_int;
    pub(crate) fn persist_write_data(key: u32, data: *const c_void, size: usize) -> c_int;

    pub(crate) safe fn vibes_double_pulse();
    pub(crate) fn vibes_enqueue_custom_pattern(pattern: VibePattern);
    #[cfg(not(feature = "aplite"))]
    pub(crate) safe fn quiet_time_is_active() -> bool;

    pub(crate) safe fn clock_is_24h_style() -> bool;
    pub(crate) fn localtime(timep: *const time_t) -> *mut Tm;
    pub(crate) fn strftime(
        s: *mut c_char,
        maxsize: usize,
        format: *const c_char,
        tm_p: *const Tm,
    ) -> usize;
    pub(crate) fn time(tloc: *mut time_t) -> time_t;

    pub(crate) safe fn app_event_loop();
    pub(crate) fn app_log(
        level: AppLogLevel,
        src_filename: *const c_char,
        src_line_number: c_int,
        fmt: *const c_char,
        ...
    );
}

/// Nothing obstructs the original Pebble's screen.
///
/// # Safety
///
/// `layer` is a live layer.
#[cfg(feature = "aplite")]
pub(crate) unsafe fn layer_get_unobstructed_bounds(layer: *const Layer) -> GRect {
    // SAFETY: the caller's contract.
    unsafe { layer_get_bounds(layer) }
}

/// The original Pebble has no Quiet Time to ask about.
#[cfg(feature = "aplite")]
pub(crate) const fn quiet_time_is_active() -> bool {
    false
}
