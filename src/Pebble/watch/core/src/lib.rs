//! The watch-side logic of the Nocturne Pebble watchface, free of the Pebble SDK so it runs and is
//! tested on the host.
//!
//! The phone sends display-ready glucose: formatted text, the server's (or Prelude's)
//! classification and the bounds to draw. The watch formats no glucose, classifies nothing, and
//! only ages the reading against its own clock, since the phone link can drop for hours. The wire
//! contract is in `src/Pebble/README.md`.
#![no_std]
#![forbid(unsafe_code)]

#[cfg(test)]
extern crate std;

#[cfg(test)]
mod contract;
pub mod face;
pub mod format;
pub mod geometry;
pub mod graph;
pub mod health;
pub mod layout;
pub mod message;
pub mod state;
pub mod text;
pub mod trend;
