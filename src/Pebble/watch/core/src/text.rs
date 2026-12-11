//! NUL-terminated text in a fixed buffer, the shape the SDK's text calls take. Nothing allocates.

use core::ffi::CStr;

/// Text of at most `N - 1` bytes followed by a NUL. Writes that do not fit are cut at a UTF-8
/// character boundary, so the SDK never draws half a character.
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Text<const N: usize> {
    bytes: [u8; N],
}

impl<const N: usize> Default for Text<N> {
    fn default() -> Self {
        Self::new()
    }
}

impl<const N: usize> core::fmt::Debug for Text<N> {
    fn fmt(&self, f: &mut core::fmt::Formatter<'_>) -> core::fmt::Result {
        match core::str::from_utf8(self.as_bytes()) {
            Ok(text) => write!(f, "{text:?}"),
            Err(_) => write!(f, "{:?}", self.as_bytes()),
        }
    }
}

impl<const N: usize> Text<N> {
    /// Empty text.
    #[must_use]
    pub const fn new() -> Self {
        Self { bytes: [0; N] }
    }

    /// Text holding `source`, cut to fit.
    #[must_use]
    pub fn from_bytes(source: &[u8]) -> Self {
        let mut text = Self::new();
        text.push(source);
        text
    }

    /// The bytes before the NUL.
    #[must_use]
    pub fn as_bytes(&self) -> &[u8] {
        let end = self.len();
        self.bytes.get(..end).unwrap_or_default()
    }

    /// The whole buffer, NUL included, for persisting.
    #[must_use]
    pub const fn raw(&self) -> &[u8; N] {
        &self.bytes
    }

    /// The text as a C string, for the SDK. The buffer's last byte is never written, so a NUL is
    /// always there to find.
    #[must_use]
    pub fn as_c_str(&self) -> &CStr {
        CStr::from_bytes_until_nul(&self.bytes).unwrap_or(c"")
    }

    #[must_use]
    pub fn len(&self) -> usize {
        self.bytes
            .iter()
            .position(|&b| b == 0)
            .unwrap_or(N.saturating_sub(1))
    }

    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.bytes.first().is_none_or(|&b| b == 0)
    }

    pub fn clear(&mut self) {
        self.bytes = [0; N];
    }

    /// Replaces the text with `source`, cut to fit and at its first NUL.
    pub fn set(&mut self, source: &[u8]) {
        self.clear();
        self.push(source);
    }

    /// Appends `source`, cut to fit and at its first NUL.
    pub fn push(&mut self, source: &[u8]) {
        let start = self.len();
        let room = N.saturating_sub(1).saturating_sub(start);
        let source = source.split(|&b| b == 0).next().unwrap_or_default();
        let mut take = source.len().min(room);
        // Back off to a character boundary: a UTF-8 continuation byte is 0b10xx_xxxx.
        while take < source.len() && take > 0 && source.get(take).is_some_and(|&b| b & 0xC0 == 0x80)
        {
            take -= 1;
        }
        let (Some(dest), Some(src)) = (self.bytes.get_mut(start..start + take), source.get(..take))
        else {
            return;
        };
        dest.copy_from_slice(src);
        if let Some(end) = self.bytes.get_mut(start + take) {
            *end = 0;
        }
    }

    /// Appends `value` in decimal.
    pub fn push_u32(&mut self, mut value: u32) {
        let mut digits = [0u8; 10];
        let mut count = 0;
        loop {
            if let Some(slot) = digits.get_mut(count) {
                *slot = b'0' + (value % 10) as u8;
            }
            count += 1;
            value /= 10;
            if value == 0 || count == digits.len() {
                break;
            }
        }
        let mut reversed = [0u8; 10];
        for (out, digit) in reversed.iter_mut().zip(digits.iter().take(count).rev()) {
            *out = *digit;
        }
        self.push(reversed.get(..count).unwrap_or_default());
    }

    /// Rebuilds text from [`Text::raw`] bytes. The buffer's last byte is always NUL.
    #[must_use]
    pub fn from_raw(raw: &[u8]) -> Self {
        let mut text = Self::new();
        text.push(raw.get(..N.min(raw.len())).unwrap_or_default());
        text
    }
}

#[cfg(test)]
mod tests {
    use super::Text;

    #[test]
    fn push_cuts_to_fit_and_keeps_the_nul() {
        let mut text: Text<4> = Text::new();
        text.push(b"12345");
        assert_eq!(text.as_bytes(), b"123");
        assert_eq!(text.raw(), b"123\0");
    }

    #[test]
    fn push_cuts_at_a_character_boundary() {
        let mut text: Text<4> = Text::new();
        text.push("ab\u{e9}".as_bytes());
        assert_eq!(text.as_bytes(), b"ab");
    }

    #[test]
    fn push_stops_at_an_embedded_nul() {
        let text: Text<8> = Text::from_bytes(b"ab\0cd");
        assert_eq!(text.as_bytes(), b"ab");
    }

    #[test]
    fn push_u32_writes_decimal() {
        let mut text: Text<16> = Text::new();
        text.push_u32(0);
        text.push(b" ");
        text.push_u32(4_294_967_295);
        assert_eq!(text.as_bytes(), b"0 4294967295");
    }

    #[test]
    fn as_c_str_is_the_text() {
        let full: Text<4> = Text::from_bytes(b"abcdef");
        assert_eq!(full.as_c_str(), c"abc");
        assert_eq!(Text::<4>::new().as_c_str(), c"");
    }

    #[test]
    fn raw_round_trips() {
        let text: Text<8> = Text::from_bytes(b"6.4");
        assert_eq!(Text::<8>::from_raw(text.raw()), text);
    }
}
