#![allow(dead_code)]

//! Owns the local file the taskbar mod / Win11 widget read and an atomic write to it.
//! The file content is the raw Nocturne `V4SummaryResponse` (see `glucose_poll`) — there is no
//! bespoke DTO here; this module only knows the path and how to write bytes safely.

use std::path::{Path, PathBuf};
use std::sync::Mutex;

/// Held for every change of the file, so that a removal cannot fall between the check and the write
/// of [`write_while_linked`]. Never held across a request: an unlink takes it on the main thread.
static CHANGING: Mutex<()> = Mutex::new(());

/// Returns `%LOCALAPPDATA%\Nocturne\glucose.json`.
pub fn glucose_file_path() -> PathBuf {
    crate::app_dir::nocturne_dir().join("glucose.json")
}

/// Writes `bytes`, a summary of a link that may have ended while it was fetched, unless
/// `still_linked` says so. The credential goes before [`remove`] runs, so a summary written just
/// before the link ended is removed after it.
pub fn write_while_linked(
    target: &Path,
    bytes: &[u8],
    still_linked: impl FnOnce() -> bool,
) -> std::io::Result<()> {
    let _changing = CHANGING.lock().unwrap_or_else(|e| e.into_inner());
    if still_linked() {
        write(target, bytes)?;
    }
    Ok(())
}

/// Writes via a temp-file + atomic rename, so a reader never observes a half-written file. Creates
/// the parent directory if needed.
fn write(target: &Path, bytes: &[u8]) -> std::io::Result<()> {
    if let Some(parent) = target.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let tmp = temp_path(target);
    std::fs::write(&tmp, bytes)?;
    std::fs::rename(&tmp, target)
}

fn temp_path(target: &Path) -> PathBuf {
    target.with_extension("json.tmp")
}

/// Removes the summary of a link that ended, for every display that reads the file.
pub fn remove(target: &Path) -> std::io::Result<()> {
    let _changing = CHANGING.lock().unwrap_or_else(|e| e.into_inner());
    // Left behind when a rename failed.
    let _ = std::fs::remove_file(temp_path(target));
    match std::fs::remove_file(target) {
        Err(e) if e.kind() != std::io::ErrorKind::NotFound => {
            // The taskbar mod shares the file for writing but not for deleting while it reads it.
            std::fs::write(target, b"{}")
        }
        _ => Ok(()),
    }
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    /// A file path of its own in a directory that does not exist yet.
    pub(crate) fn unused_path() -> PathBuf {
        std::env::temp_dir()
            .join(format!("nocturne-test-{}", uuid::Uuid::new_v4()))
            .join("glucose.json")
    }

    fn delete_dir(target: &Path) {
        std::fs::remove_dir_all(target.parent().unwrap()).unwrap();
    }

    #[test]
    fn path_is_nocturne_glucose_json() {
        let p = glucose_file_path();
        assert_eq!(p.file_name().unwrap(), "glucose.json");
        assert_eq!(p.parent().unwrap().file_name().unwrap(), "Nocturne");
    }

    #[test]
    fn a_summary_is_written_only_while_its_link_holds() {
        let file = unused_path();

        write_while_linked(&file, b"old", || false).unwrap();
        assert!(!file.exists());

        write_while_linked(&file, b"new", || true).unwrap();
        assert_eq!(std::fs::read(&file).unwrap(), b"new");
        delete_dir(&file);
    }

    #[test]
    fn a_removal_takes_the_summary_and_a_left_over_temp_file() {
        let file = unused_path();
        write_while_linked(&file, b"old", || true).unwrap();
        std::fs::write(temp_path(&file), b"old").unwrap();

        remove(&file).unwrap();

        assert_eq!(
            std::fs::read_dir(file.parent().unwrap()).unwrap().count(),
            0
        );
        remove(&file).unwrap();
        delete_dir(&file);
    }

    #[test]
    fn a_removal_cannot_fall_between_the_check_and_the_write() {
        let file = unused_path();
        let (checking, is_checking) = std::sync::mpsc::sync_channel(1);

        std::thread::scope(|scope| {
            scope.spawn(|| {
                write_while_linked(&file, b"old", || {
                    checking.send(()).unwrap();
                    std::thread::sleep(std::time::Duration::from_millis(200));
                    true
                })
                .unwrap()
            });
            is_checking.recv().unwrap();
            remove(&file).unwrap();
        });

        assert!(!file.exists());
        delete_dir(&file);
    }

    #[cfg(windows)]
    #[test]
    fn a_removal_empties_a_file_the_taskbar_is_reading() {
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_READ_WRITE: u32 = 1 | 2;

        let file = unused_path();
        write_while_linked(&file, b"old", || true).unwrap();
        let reader = std::fs::OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ_WRITE)
            .open(&file)
            .unwrap();

        remove(&file).unwrap();

        drop(reader);
        assert_eq!(std::fs::read(&file).unwrap(), b"{}");
        delete_dir(&file);
    }
}
