//! Screen geometry in the SDK's units: 16-bit pixels, origin at the top left.

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Point {
    pub x: i16,
    pub y: i16,
}

impl Point {
    #[must_use]
    pub const fn new(x: i16, y: i16) -> Self {
        Self { x, y }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Rect {
    pub x: i16,
    pub y: i16,
    pub w: i16,
    pub h: i16,
}

impl Rect {
    #[must_use]
    pub const fn new(x: i16, y: i16, w: i16, h: i16) -> Self {
        Self { x, y, w, h }
    }

    #[must_use]
    pub const fn bottom(&self) -> i16 {
        self.y.saturating_add(self.h)
    }

    #[must_use]
    pub const fn center_x(&self) -> i16 {
        self.x.saturating_add(self.w / 2)
    }

    #[must_use]
    pub const fn center_y(&self) -> i16 {
        self.y.saturating_add(self.h / 2)
    }
}

/// Clamps an `i32` into the SDK's 16-bit coordinates.
#[must_use]
pub fn to_i16(value: i32) -> i16 {
    i16::try_from(value.clamp(i32::from(i16::MIN), i32::from(i16::MAX))).unwrap_or_default()
}
