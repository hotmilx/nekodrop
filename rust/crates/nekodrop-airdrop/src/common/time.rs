// SPDX-License-Identifier: GPL-2.0-only
//! File timestamps carried by senders.
use std::path::Path;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

pub const MIN_VALID_TIMESTAMP: f64 = 315_532_800.0; // 1980-01-01

pub fn now_secs() -> f64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs_f64()).unwrap_or(0.0)
}

/// A sender's timestamp if it is plausible: after 1980 and at most two days ahead.
pub fn valid_timestamp(ts: f64) -> Option<f64> {
    (ts.is_finite() && ts >= MIN_VALID_TIMESTAMP && ts <= now_secs() + 172_800.0).then_some(ts)
}

fn to_system(ts: f64) -> SystemTime {
    UNIX_EPOCH + Duration::from_secs_f64(ts.max(0.0))
}

/// Set creation, modification and access times, filling missing ones from
/// the primary (modification) time.
pub fn apply(path: &Path, ctime: Option<f64>, mtime: Option<f64>, atime: Option<f64>) {
    let Some(base) = mtime.or(ctime).or(atime) else { return };
    let m = mtime.unwrap_or(base);
    let c = ctime.unwrap_or(m);
    let a = atime.unwrap_or(m);
    let Ok(file) = std::fs::OpenOptions::new().write(true).open(path) else { return };
    #[allow(unused_mut)]
    let mut times = std::fs::FileTimes::new().set_modified(to_system(m)).set_accessed(to_system(a));
    #[cfg(windows)]
    {
        use std::os::windows::fs::FileTimesExt;
        times = times.set_created(to_system(c));
    }
    #[cfg(not(windows))]
    let _ = c;
    let _ = file.set_times(times);
}
