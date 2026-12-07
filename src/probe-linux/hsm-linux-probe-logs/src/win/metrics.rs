//! Vector's internal metrics on Windows (#2040, part W2): the Windows [`MetricsSource`].
//!
//! There is no unix socket to listen on, so the base file sends the same series through a `file`
//! sink into the agent's `metrics\` folder, one file an hour (`metrics-%Y%m%d%H.json`, JSON lines;
//! the folder is the agent's and Vector's only). The lines are the ones the Linux helper reads
//! from its socket, and the same parser takes them (`crate::metrics`). This reader:
//!
//! * reads only what was added since the last scrape, the files in name (= time) order, and only
//!   complete lines;
//! * counts a reading as current only while the newest line is at most [`FileMetrics::fresh`]
//!   (10 s, five scrape intervals) old by its own timestamp;
//! * after [`MetricsSource::forget`] (Vector is about to be started again) takes nothing until a
//!   Vector started after it reports its uptime: the old process may still write a line or two
//!   before it stops, as its connection would on Linux;
//! * deletes files older than [`FileMetrics::keep`] (2 h), never the newest.

use std::fs::File;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use serde_json::Value;

use crate::metrics::{MetricsSource, State, VectorMetrics};

/// The longest line read; a longer one is skipped.
const MAX_LINE: usize = 64 * 1024;

/// Reads the metrics files.
pub struct FileMetrics {
    pub dir: PathBuf,
    pub fresh: Duration,
    pub keep: Duration,
    inner: Mutex<Inner>,
}

#[derive(Default)]
struct Inner {
    state: State,
    /// The file being read and how far.
    reading: Option<(String, u64)>,
    /// The newest line's own time.
    newest: Option<SystemTime>,
    /// Set by `forget`: lines count again from a Vector started after this.
    forgotten_at: Option<SystemTime>,
}

/// `metrics-YYYYMMDDHH.json`.
fn is_metrics_file(name: &str) -> bool {
    name.strip_prefix("metrics-")
        .and_then(|rest| rest.strip_suffix(".json"))
        .is_some_and(|hour| hour.len() == 10 && hour.bytes().all(|b| b.is_ascii_digit()))
}

/// An RFC 3339 time as Vector writes it (`2026-12-05T07:30:28.123456789Z`, or with an offset).
pub fn parse_time(text: &str) -> Option<SystemTime> {
    let bytes = text.as_bytes();
    if bytes.len() < 20
        || bytes[4] != b'-'
        || bytes[7] != b'-'
        || !matches!(bytes[10], b'T' | b't' | b' ')
    {
        return None;
    }
    let number =
        |range: std::ops::Range<usize>| -> Option<i64> { text.get(range)?.parse::<i64>().ok() };
    let (year, month, day) = (number(0..4)?, number(5..7)?, number(8..10)?);
    let (hour, minute, second) = (number(11..13)?, number(14..16)?, number(17..19)?);
    let mut rest = &text[19..];
    let mut nanos = 0i64;
    if let Some(fraction) = rest.strip_prefix('.') {
        let digits = fraction.bytes().take_while(u8::is_ascii_digit).count();
        let mut value: i64 = fraction[..digits.min(9)].parse().ok()?;
        for _ in digits.min(9)..9 {
            value *= 10;
        }
        nanos = value;
        rest = &fraction[digits..];
    }
    let offset = match rest {
        "Z" | "z" => 0,
        _ => {
            let sign = match rest.as_bytes().first()? {
                b'+' => 1,
                b'-' => -1,
                _ => return None,
            };
            let hours: i64 = rest.get(1..3)?.parse().ok()?;
            let minutes: i64 = rest.get(4..6)?.parse().ok()?;
            sign * (hours * 3600 + minutes * 60)
        }
    };
    // Days from the civil date (Howard Hinnant's algorithm).
    let y = if month <= 2 { year - 1 } else { year };
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let mp = (month + 9) % 12;
    let doy = (153 * mp + 2) / 5 + day - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    let days = era * 146_097 + doe - 719_468;
    let secs = days * 86_400 + hour * 3600 + minute * 60 + second - offset;
    let secs = u64::try_from(secs).ok()?;
    Some(UNIX_EPOCH + Duration::new(secs, u32::try_from(nanos).ok()?))
}

impl FileMetrics {
    pub fn new(dir: PathBuf) -> Self {
        let inner = Inner {
            state: State {
                current: 1,
                ..State::default()
            },
            ..Inner::default()
        };
        Self {
            dir,
            fresh: Duration::from_secs(10),
            keep: Duration::from_secs(2 * 3600),
            inner: Mutex::new(inner),
        }
    }

    /// The metrics files, oldest first.
    fn files(&self) -> Result<Vec<String>, String> {
        let entries = std::fs::read_dir(&self.dir)
            .map_err(|error| format!("cannot list {}: {error}", self.dir.display()))?;
        let mut names: Vec<String> = entries
            .filter_map(Result::ok)
            .filter_map(|entry| entry.file_name().into_string().ok())
            .filter(|name| is_metrics_file(name))
            .collect();
        names.sort();
        Ok(names)
    }

    /// Delete every file but the newest whose last write is older than `keep`.
    fn rotate(&self, names: &[String], now: SystemTime) {
        for name in names.iter().rev().skip(1) {
            let path = self.dir.join(name);
            let old = std::fs::metadata(&path)
                .and_then(|metadata| metadata.modified())
                .is_ok_and(|modified| now.duration_since(modified).unwrap_or_default() > self.keep);
            if old {
                let _ = std::fs::remove_file(&path);
            }
        }
    }

    /// The complete lines of `path` from `from`, and where the next read starts.
    fn read_from(path: &Path, from: u64) -> (Vec<Vec<u8>>, u64) {
        let Ok(mut file) = File::open(path) else {
            return (Vec::new(), from);
        };
        let size = file.metadata().map(|metadata| metadata.len()).unwrap_or(0);
        // A file that got shorter is a new one under the same name.
        let from = if size < from { 0 } else { from };
        if file.seek(SeekFrom::Start(from)).is_err() {
            return (Vec::new(), from);
        }
        let mut bytes = Vec::new();
        let _ = file.take(size - from).read_to_end(&mut bytes);
        let Some(end) = bytes.iter().rposition(|&byte| byte == b'\n') else {
            return (Vec::new(), from);
        };
        let lines = bytes[..end]
            .split(|&byte| byte == b'\n')
            .filter(|line| !line.is_empty() && line.len() <= MAX_LINE)
            .map(<[u8]>::to_vec)
            .collect();
        (lines, from + end as u64 + 1)
    }

    fn take(inner: &mut Inner, line: &[u8], now: Instant) {
        let Ok(value) = serde_json::from_slice::<Value>(line) else {
            return;
        };
        let Some(at) = value["timestamp"].as_str().and_then(parse_time) else {
            return;
        };
        if let Some(forgotten) = inner.forgotten_at {
            let uptime = (value["name"] == "uptime_seconds")
                .then(|| value["gauge"]["value"].as_f64())
                .flatten();
            let started_after = uptime
                .and_then(|up| at.checked_sub(Duration::from_secs_f64(up.max(0.0))))
                .is_some_and(|started| started + Duration::from_secs(1) >= forgotten);
            if !started_after {
                return;
            }
            inner.forgotten_at = None;
            inner.state.series.clear();
            inner.newest = None;
        }
        inner.state.take(inner.state.current, line, now);
        inner.newest = Some(inner.newest.map_or(at, |newest| newest.max(at)));
    }

    /// Read what was added, then the reading at `now`.
    fn scrape_at(&self, now: SystemTime, mono: Instant) -> Result<VectorMetrics, String> {
        let names = self.files()?;
        self.rotate(&names, now);
        let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        let start = match &inner.reading {
            Some((name, offset)) if names.contains(name) => Some((name.clone(), *offset)),
            _ => names.last().map(|name| (name.clone(), 0)),
        };
        if let Some((first, offset)) = start {
            let mut offset = offset;
            let mut current = first.clone();
            for name in names.iter().filter(|name| **name >= first) {
                if *name != first {
                    offset = 0;
                }
                let (lines, next) = Self::read_from(&self.dir.join(name), offset);
                for line in &lines {
                    Self::take(&mut inner, line, mono);
                }
                offset = next;
                current.clone_from(name);
            }
            inner.reading = Some((current, offset));
        }
        let Some(newest) = inner.newest else {
            return Err(format!(
                "Vector has written no metrics to {}",
                self.dir.display()
            ));
        };
        let age = now.duration_since(newest).unwrap_or_default();
        inner.state.last = Some(mono.checked_sub(age).unwrap_or(mono));
        inner.state.reading(self.fresh, mono).map_err(|_| {
            format!(
                "Vector has written no metrics for {} s (newest in {})",
                age.as_secs(),
                self.dir.display()
            )
        })
    }
}

impl MetricsSource for FileMetrics {
    fn scrape(&self) -> Result<VectorMetrics, String> {
        self.scrape_at(SystemTime::now(), Instant::now())
    }

    fn read_errors(&self) -> Result<crate::metrics::ReadErrors, String> {
        let inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        inner.state.read_errors(self.fresh, Instant::now())
    }

    fn forget(&self) {
        let mut inner = self.inner.lock().unwrap_or_else(|e| e.into_inner());
        inner.forgotten_at = Some(SystemTime::now());
        inner.state.series.clear();
        inner.state.last = None;
        inner.newest = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::win::handles::tests::scratch;
    use std::fs::{self, OpenOptions};
    use std::io::Write;

    fn stamp(at: SystemTime) -> String {
        let secs = at.duration_since(UNIX_EPOCH).unwrap().as_secs() as i64;
        let (days, rest) = (secs.div_euclid(86_400), secs.rem_euclid(86_400));
        // Civil date from days (Hinnant).
        let z = days + 719_468;
        let era = z.div_euclid(146_097);
        let doe = z - era * 146_097;
        let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
        let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        let mp = (5 * doy + 2) / 153;
        let day = doy - (153 * mp + 2) / 5 + 1;
        let month = if mp < 10 { mp + 3 } else { mp - 9 };
        let year = yoe + era * 400 + i64::from(month <= 2);
        format!(
            "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.5Z",
            rest / 3600,
            rest % 3600 / 60,
            rest % 60
        )
    }

    fn line(name: &str, kind: &str, value: f64, at: SystemTime) -> String {
        format!(
            r#"{{"name":"{name}","namespace":"vector","tags":{{"host":"h"}},"timestamp":"{}","kind":"absolute","{kind}":{{"value":{value}}}}}"#,
            stamp(at)
        ) + "\n"
    }

    fn append(path: &Path, text: &str) {
        OpenOptions::new()
            .create(true)
            .append(true)
            .open(path)
            .unwrap()
            .write_all(text.as_bytes())
            .unwrap();
    }

    #[test]
    fn vectors_times_parse() {
        let at = parse_time("2026-12-05T07:30:28Z").unwrap();
        assert_eq!(
            at.duration_since(UNIX_EPOCH).unwrap().as_secs(),
            1_796_455_828
        );
        assert_eq!(
            parse_time("2026-12-05T07:30:28.25Z").unwrap(),
            at + Duration::from_millis(250)
        );
        assert_eq!(parse_time("2026-12-05T09:30:28+02:00").unwrap(), at);
        let now = SystemTime::UNIX_EPOCH + Duration::from_secs(1_796_455_828);
        assert_eq!(
            parse_time(&stamp(now)).unwrap(),
            now + Duration::from_millis(500)
        );
        for bad in [
            "",
            "2026-12-05",
            "2026-12-05T07:30:28",
            "x026-12-05T07:30:28Z",
        ] {
            assert!(parse_time(bad).is_none(), "{bad}");
        }
    }

    /// A reading is current only while the newest line is at most 10 s old; it follows the files
    /// across the hour; the old ones go after 2 h; after `forget` only a Vector started since
    /// counts.
    #[test]
    fn readings_are_fresh_rotate_and_restart_with_vector() {
        let dir = scratch("metrics");
        let metrics = FileMetrics::new(dir.clone());
        let now = SystemTime::now();
        let mono = Instant::now();
        assert!(metrics.scrape_at(now, mono).is_err());
        let first = dir.join("metrics-2026120507.json");
        append(
            &first,
            &line(
                "reloaded_total",
                "counter",
                1.0,
                now - Duration::from_secs(4),
            ),
        );
        append(
            &first,
            &line(
                "uptime_seconds",
                "gauge",
                100.0,
                now - Duration::from_secs(2),
            ),
        );
        append(&first, r#"{"name":"partial""#);
        let reading = metrics.scrape_at(now, mono).unwrap();
        assert_eq!(reading.reloaded_total, 1.0);
        assert_eq!(reading.uptime_seconds, Some(100.0));
        // Stale: nothing newer than 10 s.
        let later = now + Duration::from_secs(13);
        let error = metrics
            .scrape_at(later, mono + Duration::from_secs(13))
            .unwrap_err();
        assert!(error.contains("no metrics for 1"), "{error}");
        // The next hour's file: read from its start, the old one finished first.
        append(&first, ",\"x\":1}\n");
        let second = dir.join("metrics-2026120508.json");
        append(&second, &line("reloaded_total", "counter", 2.0, later));
        let reading = metrics
            .scrape_at(later, mono + Duration::from_secs(13))
            .unwrap();
        assert_eq!(reading.reloaded_total, 2.0);
        // The old file goes once older than 2 h; the newest stays however old.
        let old = SystemTime::now() - Duration::from_secs(3 * 3600);
        File::options()
            .write(true)
            .open(&first)
            .unwrap()
            .set_modified(old)
            .unwrap();
        File::options()
            .write(true)
            .open(&second)
            .unwrap()
            .set_modified(old)
            .unwrap();
        let _ = metrics.scrape_at(later, mono + Duration::from_secs(13));
        assert!(!first.exists());
        assert!(second.exists());
        // Vector restarts: the old process's last line does not count, the new one's does.
        let restart = later + Duration::from_secs(5);
        metrics.forget();
        let forgotten = SystemTime::now();
        append(
            &second,
            &line(
                "uptime_seconds",
                "gauge",
                500.0,
                forgotten + Duration::from_millis(100),
            ),
        );
        append(
            &second,
            &line(
                "reloaded_total",
                "counter",
                9.0,
                forgotten + Duration::from_millis(100),
            ),
        );
        assert!(metrics.scrape_at(restart.max(forgotten), mono).is_err());
        append(
            &second,
            &line(
                "uptime_seconds",
                "gauge",
                0.5,
                forgotten + Duration::from_secs(1),
            ),
        );
        append(
            &second,
            &line(
                "reloaded_total",
                "counter",
                0.0,
                forgotten + Duration::from_secs(1),
            ),
        );
        let reading = metrics
            .scrape_at(forgotten + Duration::from_secs(2), mono)
            .unwrap();
        assert_eq!(
            (reading.reloaded_total, reading.uptime_seconds),
            (0.0, Some(0.5))
        );
        fs::remove_dir_all(&dir).unwrap();
    }
}
