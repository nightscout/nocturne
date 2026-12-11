//! A received AppMessage, read through the SDK's dictionary.

use core::marker::PhantomData;
use core::ptr;

use nocturne_pebble_core::message::{Key, Message, Value};

use crate::ffi::{DictionaryIterator, TupleType, dict_find};

/// Header of a serialized tuple (`Tuple`, packed): the key (4 bytes), the type (1), the length (2),
/// then the value.
const TYPE_OFFSET: usize = 4;
const LENGTH_OFFSET: usize = 5;
const VALUE_OFFSET: usize = 7;

/// The dictionary the SDK handed to an inbox callback, valid for that callback (`'a`).
pub(crate) struct Received<'a> {
    iterator: *const DictionaryIterator,
    _callback: PhantomData<&'a DictionaryIterator>,
}

impl Received<'_> {
    /// # Safety
    /// `iterator` is the one the SDK passed to the running inbox callback, and the value does not
    /// outlive that callback.
    pub(crate) const unsafe fn new(iterator: *const DictionaryIterator) -> Self {
        Self {
            iterator,
            _callback: PhantomData,
        }
    }
}

impl Message for Received<'_> {
    fn get(&self, key: Key) -> Option<Value<'_>> {
        // SAFETY: the iterator is valid for this callback (see `new`); `dict_find` returns null or
        // a tuple inside the received dictionary.
        let tuple = unsafe { dict_find(self.iterator, key.id()) };
        if tuple.is_null() {
            return None;
        }
        let base = tuple.cast::<u8>().cast_const();
        // SAFETY: a tuple starts with its packed 7-byte header, and its value runs `length` bytes
        // after it, all inside the dictionary, which outlives `self`.
        unsafe {
            let kind = TupleType::from_byte(ptr::read(base.add(TYPE_OFFSET)))?;
            let length = usize::from(ptr::read_unaligned(base.add(LENGTH_OFFSET).cast::<u16>()));
            let value = core::slice::from_raw_parts(base.add(VALUE_OFFSET), length);
            Some(read_value(kind, value))
        }
    }
}

fn read_value(kind: TupleType, value: &[u8]) -> Value<'_> {
    match kind {
        TupleType::ByteArray => Value::Bytes(value),
        TupleType::CString => Value::Text(value.split(|&b| b == 0).next().unwrap_or_default()),
        TupleType::Uint => Value::Uint(match *value {
            [a] => u32::from(a),
            [a, b] => u32::from(u16::from_le_bytes([a, b])),
            [a, b, c, d] => u32::from_le_bytes([a, b, c, d]),
            _ => 0,
        }),
        TupleType::Int => Value::Int(match *value {
            [a] => i32::from(i8::from_le_bytes([a])),
            [a, b] => i32::from(i16::from_le_bytes([a, b])),
            [a, b, c, d] => i32::from_le_bytes([a, b, c, d]),
            _ => 0,
        }),
    }
}
