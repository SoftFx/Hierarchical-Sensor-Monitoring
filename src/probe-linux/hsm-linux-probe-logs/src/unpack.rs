//! Docker's compressed rotated logs, unpacked for Vector (#2208).
//!
//! With `compress=true` Docker's json-file driver turns `<id>-json.log.N` into `.N.gz`, and Vector
//! 0.63 cannot go on in a `.gz` from the position it had in the plain file. The helper unpacks such
//! a file into `<target>/<id>/<key>.log`: the same first line, so the same fingerprint, so Vector
//! goes on from its position there. The copy goes when every source has read it.
//!
//! The key is the `.gz`'s inode, modification time and length: Docker renumbers the file while the
//! copy waits. The device number is left out, as it can change at a reboot.
//!
//! What each source has read is kept in `<target>/unpacked.json` and only grows, because Vector
//! forgets a position 60 s after it has read a deleted file to its end
//! (`file-source-common/src/checkpointer.rs`, `EXPIRATION_GRACE_DURATION`). Without that memory a
//! file read long ago would look like one never read, and would be sent again.
//!
//! The helper is root, and a container controls what its log holds. No link is followed: folders
//! are opened with `O_NOFOLLOW` and every name is used relative to its open folder. The unpacked
//! size is counted before a byte is written, never taken from the gzip trailer.

use std::cmp::Reverse;
use std::collections::{BTreeMap, BTreeSet, HashMap};
use std::fs::{self, File, Metadata, OpenOptions, Permissions};
use std::io::{self, Read, Write};
use std::os::fd::AsRawFd;
use std::os::unix::fs::{fchown, MetadataExt, OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};

use flate2::read::MultiGzDecoder;
use serde::{Deserialize, Serialize};

use crate::checkpoints::{read_source_checkpoints, FileFingerprint};
use crate::files::complete_lines_end;
use crate::fingerprint::{fingerprint_bytes, fingerprint_reader, Fingerprint, FingerprintSettings};
use crate::report::short_id;
use crate::schema::is_container_id;

/// What each source has read, in the target folder.
const STATE_FILE: &str = "unpacked.json";
const FORMAT: &str = "hsm-unpacked-logs";
const VERSION: u32 = 1;
const MAX_STATE_BYTES: u64 = 64 << 20;
/// A damaged file is tried in this many passes, then it is a problem and is left alone.
const BAD_PASSES: u32 = 3;
const CHUNK: usize = 64 * 1024;

/// A container whose compressed logs are wanted.
#[derive(Clone, Debug)]
pub struct Wanted {
    /// 64 hex digits; each id once.
    pub id: String,
    /// For messages.
    pub name: String,
    /// The folders of Vector's data folder whose positions count, each with since when its source
    /// reads the container (Unix ms; `i64::MIN`: from the start). A file older than that is not
    /// the source's: it would never be read there, and so be sent again by the others.
    pub sources: BTreeMap<String, i64>,
}

impl Wanted {
    /// The sources that want a file last written at `modified_ms`.
    fn readers(&self, modified_ms: i64) -> BTreeSet<String> {
        self.sources
            .iter()
            .filter(|(_, &since_ms)| since_ms <= modified_ms)
            .map(|(source, _)| source.clone())
            .collect()
    }
}

#[derive(Clone, Copy, Debug)]
pub struct Limits {
    /// The largest unpacked file.
    pub file_bytes: u64,
    /// All copies together.
    pub total_bytes: u64,
    /// What stays free on the target's file system.
    pub keep_free_bytes: u64,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            file_bytes: 1 << 30,
            total_bytes: 2 << 30,
            keep_free_bytes: 1 << 30,
        }
    }
}

/// What a pass came to.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Outcome {
    /// Lines for the journal; a problem is here once, when it starts.
    pub notes: Vec<String>,
    /// What is not unpacked now and why, by container id.
    pub problems: Vec<(String, String)>,
}

/// One rotated file.
#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Rotated {
    /// Its name when last seen, for messages.
    name: String,
    checksum: Option<u64>,
    /// The unpacked length; when not `whole`, it is at least this.
    length: u64,
    whole: bool,
    /// The end of the last complete line: Vector waits there for the rest of an unfinished one.
    lines_end: u64,
    /// The furthest position seen, by source.
    read: BTreeMap<String, u64>,
    #[serde(skip)]
    failures: u32,
    #[serde(skip)]
    error: String,
}

impl Rotated {
    /// The position of the source that is furthest behind.
    fn least_read(&self) -> u64 {
        self.read.values().copied().min().unwrap_or(0)
    }

    /// The bytes some source has not read; only known of a `whole` file.
    fn unread(&self) -> u64 {
        self.lines_end.saturating_sub(self.least_read())
    }

    fn done(&self) -> bool {
        self.whole && self.unread() == 0
    }

    /// What is lost when it goes now, if anything is.
    fn loss(&self) -> Option<String> {
        if self.whole {
            (self.unread() > 0).then(|| {
                format!(
                    "{} of its {} bytes were not read",
                    self.unread(),
                    self.length
                )
            })
        } else {
            (self.length > 0 || self.failures >= BAD_PASSES)
                .then(|| "it was not read to the end".into())
        }
    }

    /// Take over how far `sources` are; none: nobody wants it now, the ones it had stay. A position
    /// Vector has forgotten stays known.
    fn update(&mut self, sources: &BTreeSet<String>, positions: &mut Positions) {
        let Some(checksum) = self.checksum else {
            return;
        };
        let had = self.read.keys().cloned().collect();
        let sources = if sources.is_empty() { &had } else { sources };
        self.read = sources
            .iter()
            .map(|source| {
                let before = self.read.get(source).copied().unwrap_or(0);
                (source.clone(), positions.of(source, checksum).max(before))
            })
            .collect();
    }

    /// [`Rotated::update`] for the sources it had.
    fn update_known(&mut self, positions: &mut Positions) {
        self.update(&BTreeSet::new(), positions);
    }

    /// Count the next unpacked bytes.
    fn count(&mut self, bytes: &[u8]) {
        if let Some(at) = bytes.iter().rposition(|&byte| byte == b'\n') {
            self.lines_end = self.length + at as u64 + 1;
        }
        self.length += bytes.len() as u64;
    }
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct Container {
    name: String,
    files: BTreeMap<String, Rotated>,
}

impl Container {
    fn label(&self, id: &str) -> String {
        format!("container {} ({})", self.name, short_id(id))
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct State {
    format: String,
    version: u32,
    /// The settings of the checksums. With others Vector reads every file anew, and so do we.
    fingerprint: [usize; 3],
    containers: BTreeMap<String, Container>,
}

/// Vector's positions, each source's file read once a pass.
struct Positions<'a> {
    data_dir: &'a Path,
    sources: BTreeMap<String, Result<HashMap<u64, u64>, String>>,
}

impl Positions<'_> {
    fn source(&mut self, source: &str) -> &Result<HashMap<u64, u64>, String> {
        let data_dir = self.data_dir;
        self.sources.entry(source.to_string()).or_insert_with(|| {
            let checkpoints = read_source_checkpoints(&data_dir.join(source))
                .map_err(|error| error.to_string())?;
            let mut positions: HashMap<u64, u64> = HashMap::new();
            for checkpoint in checkpoints {
                if let FileFingerprint::FirstLinesChecksum(checksum) = checkpoint.fingerprint {
                    let position = positions.entry(checksum).or_default();
                    *position = checkpoint.position.max(*position);
                }
            }
            Ok(positions)
        })
    }

    /// The position in a file; 0 when there is none.
    fn of(&mut self, source: &str, checksum: u64) -> u64 {
        match self.source(source) {
            Ok(positions) => positions.get(&checksum).copied().unwrap_or(0),
            Err(_) => 0,
        }
    }

    /// Why the positions of one of `sources` are not known.
    fn unknown(&mut self, sources: &BTreeMap<String, i64>) -> Option<String> {
        sources
            .keys()
            .find_map(|source| self.source(source).as_ref().err().cloned())
    }
}

/// An open folder. Names in it are reached through its descriptor, so a path swapped after it was
/// opened changes nothing.
struct Dir(File);

impl Dir {
    fn open_at(path: &Path) -> io::Result<Dir> {
        OpenOptions::new()
            .read(true)
            .custom_flags(libc::O_DIRECTORY | libc::O_NOFOLLOW)
            .open(path)
            .map(Dir)
    }

    /// The folder `path`, with no link anywhere in it.
    fn open(path: &Path) -> io::Result<Dir> {
        let dir = Self::open_at(path)?;
        let real = fs::read_link(dir.itself())?;
        if real != path {
            return Err(io::Error::other(format!(
                "it is reached through a link and is {}",
                real.display()
            )));
        }
        Ok(dir)
    }

    fn itself(&self) -> PathBuf {
        format!("/proc/self/fd/{}", self.0.as_raw_fd()).into()
    }

    fn at(&self, name: &str) -> PathBuf {
        self.itself().join(name)
    }

    fn child(&self, name: &str) -> io::Result<Dir> {
        Self::open_at(&self.at(name))
    }

    /// A folder of ours: 0750, for Vector's group. Another user's is refused.
    fn ours(self, group: Option<u32>) -> io::Result<Dir> {
        let metadata = self.0.metadata()?;
        // SAFETY: geteuid takes nothing and cannot fail.
        if metadata.uid() != unsafe { libc::geteuid() } {
            return Err(io::Error::other("the folder belongs to another user"));
        }
        if group.is_some_and(|group| group != metadata.gid()) {
            fchown(&self.0, None, group)?;
        }
        if metadata.mode() & 0o7777 != 0o750 {
            self.0.set_permissions(Permissions::from_mode(0o750))?;
        }
        Ok(self)
    }

    fn make_child(&self, name: &str, group: Option<u32>) -> io::Result<Dir> {
        match fs::create_dir(self.at(name)) {
            Err(error) if error.kind() != io::ErrorKind::AlreadyExists => Err(error),
            _ => self.child(name)?.ours(group),
        }
    }

    fn names(&self) -> io::Result<Vec<String>> {
        let mut names = Vec::new();
        for entry in fs::read_dir(self.itself())? {
            // A name that is not UTF-8 is neither Docker's nor ours.
            if let Ok(name) = entry?.file_name().into_string() {
                names.push(name);
            }
        }
        Ok(names)
    }

    /// A regular file, opened without following a link or waiting on a FIFO.
    fn file(&self, name: &str) -> io::Result<(File, Metadata)> {
        let file = OpenOptions::new()
            .read(true)
            .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK | libc::O_NOCTTY)
            .open(self.at(name))?;
        let metadata = file.metadata()?;
        if !metadata.is_file() {
            return Err(io::Error::other("not a regular file"));
        }
        Ok((file, metadata))
    }

    /// Write a file under a temporary name, then rename it to `name`. `fill` writes the content,
    /// or says `false` to leave nothing.
    fn put(
        &self,
        name: &str,
        mode: u32,
        group: Option<u32>,
        fill: impl FnOnce(&mut File) -> io::Result<bool>,
    ) -> io::Result<bool> {
        let temp = self.at(&format!("{name}.tmp"));
        let mut out = OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(0o600)
            .open(&temp)?;
        let done = fill(&mut out).and_then(|filled| {
            if filled {
                if group.is_some() {
                    fchown(&out, None, group)?;
                }
                out.set_permissions(Permissions::from_mode(mode))?;
                out.sync_all()?;
                fs::rename(&temp, self.at(name))?;
                self.0.sync_all()?;
            }
            Ok(filled)
        });
        if !matches!(done, Ok(true)) {
            let _ = fs::remove_file(&temp);
        }
        done
    }

    /// The bytes an ordinary user may still write on this file system.
    fn free(&self) -> io::Result<u64> {
        let mut stats = std::mem::MaybeUninit::<libc::statvfs>::uninit();
        // SAFETY: a valid descriptor and a struct to write into.
        if unsafe { libc::fstatvfs(self.0.as_raw_fd(), stats.as_mut_ptr()) } != 0 {
            return Err(io::Error::last_os_error());
        }
        // SAFETY: fstatvfs returned 0, so it filled the struct.
        let stats = unsafe { stats.assume_init() };
        #[allow(clippy::unnecessary_cast)]
        Ok((stats.f_bavail as u64).saturating_mul(stats.f_frsize as u64))
    }
}

fn gone(error: &io::Error) -> bool {
    error.kind() == io::ErrorKind::NotFound
}

/// What stays the same of a `.gz` while Docker renumbers it.
fn key(metadata: &Metadata) -> String {
    format!(
        "{}-{}.{:09}-{}",
        metadata.ino(),
        metadata.mtime(),
        metadata.mtime_nsec(),
        metadata.len()
    )
}

fn modified_ms(metadata: &Metadata) -> i64 {
    metadata
        .mtime()
        .saturating_mul(1000)
        .saturating_add(metadata.mtime_nsec() / 1_000_000)
}

/// A rotated file's name in messages, without the 64 digits.
fn short(number: u32) -> String {
    format!("json.log.{number}.gz")
}

fn read_some(reader: &mut impl Read, buffer: &mut [u8]) -> io::Result<usize> {
    loop {
        match reader.read(buffer) {
            Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
            result => return result,
        }
    }
}

/// The `.gz` again, if the name is still the same file's.
fn reopen(dir: &Dir, name: &str, expected: &str) -> Result<Option<File>, String> {
    match dir.file(name) {
        Ok((file, metadata)) => Ok((key(&metadata) == expected).then_some(file)),
        Err(error) if gone(&error) => Ok(None),
        Err(error) => Err(format!("it cannot be opened: {error}")),
    }
}

/// The numbers to look at. A rotation may renumber the files meanwhile: going up, and one past
/// each, a file is met again rather than missed.
fn numbers(id: &str, names: &[String]) -> BTreeSet<u32> {
    names
        .iter()
        .filter_map(|name| name.strip_prefix(id)?.strip_prefix("-json.log."))
        .filter_map(|name| name.strip_suffix(".gz")?.parse::<u32>().ok())
        .flat_map(|number| [number, number.saturating_add(1)])
        .collect()
}

/// A copy in the target folder.
struct Copied {
    length: u64,
    modified_ms: i64,
}

/// What a copy says of itself, when the state does not know it.
fn adopt(target: &Dir, id: &str, key: &str, settings: &FingerprintSettings) -> io::Result<Rotated> {
    let (file, metadata) = target.child(id)?.file(&format!("{key}.log"))?;
    let checksum = match fingerprint_reader(&file, settings)? {
        Fingerprint::Checksum(checksum) => Some(checksum),
        Fingerprint::TooShort | Fingerprint::Compressed => None,
    };
    Ok(Rotated {
        name: "a rotated log file".into(),
        checksum,
        length: metadata.len(),
        whole: true,
        lines_end: complete_lines_end(&file, 0, metadata.len())?,
        ..Rotated::default()
    })
}

/// The copies of one container. What a stopped helper left half written goes.
fn copies_of(target: &Dir, id: &str) -> io::Result<BTreeMap<String, Copied>> {
    let dir = target.child(id)?;
    let mut files = BTreeMap::new();
    for name in dir.names()? {
        if name.ends_with(".tmp") {
            fs::remove_file(dir.at(&name))?;
        } else if let Some(key) = name.strip_suffix(".log") {
            let (_, metadata) = dir.file(&name)?;
            let copy = Copied {
                length: metadata.len(),
                modified_ms: modified_ms(&metadata),
            };
            files.insert(key.to_string(), copy);
        }
    }
    Ok(files)
}

/// What one pass works with.
struct Pass<'a> {
    target: Dir,
    positions: Positions<'a>,
    settings: &'a FingerprintSettings,
    /// The copies there are, whoever made them, by container id and key.
    copies: BTreeMap<String, BTreeMap<String, Copied>>,
    /// Containers whose folder of copies cannot be used, and why: left as they are.
    unusable: BTreeMap<String, String>,
    /// An older file of the container at hand waits for room.
    no_room: bool,
    out: Outcome,
    /// The problems of this pass, so that the next one notes only new ones.
    said: BTreeSet<String>,
}

impl Pass<'_> {
    /// The bytes of all copies.
    fn used(&self) -> u64 {
        self.copies
            .values()
            .flat_map(|files| files.values())
            .fold(0, |sum, copy| sum.saturating_add(copy.length))
    }

    fn has_copy(&self, id: &str, key: &str) -> bool {
        self.copies
            .get(id)
            .is_some_and(|files| files.contains_key(key))
    }

    fn list_copies(&mut self) -> io::Result<()> {
        let _ = fs::remove_file(self.target.at(&format!("{STATE_FILE}.tmp")));
        for id in self.target.names()? {
            if !is_container_id(&id) {
                continue;
            }
            match copies_of(&self.target, &id) {
                Ok(files) if files.is_empty() => {
                    let _ = fs::remove_dir(self.target.at(&id));
                }
                Ok(files) => {
                    self.copies.insert(id, files);
                }
                Err(error) => {
                    let text = format!("the folder of its unpacked copies cannot be used: {error}");
                    self.unusable.insert(id, text);
                }
            }
        }
        Ok(())
    }
}

/// Unpacks what Vector still has to read of Docker's compressed logs.
pub struct Unpacker {
    containers: PathBuf,
    target: PathBuf,
    limits: Limits,
    group: Option<u32>,
    state: Option<State>,
    /// The state as it is on the disk.
    saved: String,
    /// The problems of the last pass.
    said: BTreeSet<String>,
    /// How often a `.gz` was decompressed.
    #[cfg(test)]
    decompressed: usize,
}

impl Unpacker {
    /// `containers` is Docker's folder with a folder for each container; `target` is the folder for
    /// the copies, made when needed (its parent must be there). Neither path may hold a link. Of
    /// `owner` (uid, gid) only the group is used: what is written stays the helper's own.
    pub fn new(
        containers: PathBuf,
        target: PathBuf,
        limits: Limits,
        owner: Option<(u32, u32)>,
    ) -> Self {
        Self {
            containers,
            target,
            limits,
            group: owner.map(|(_, gid)| gid),
            state: None,
            saved: String::new(),
            said: BTreeSet::new(),
            #[cfg(test)]
            decompressed: 0,
        }
    }

    /// One pass: remove the copies that were read or are no longer wanted, unpack what is missing.
    /// Returns journal lines for what it did or skipped.
    pub fn pass(
        &mut self,
        wanted: &[Wanted],
        data_dir: &Path,
        fingerprint: &FingerprintSettings,
    ) -> Outcome {
        let opened = self.open_target(wanted.is_empty()).and_then(|target| {
            let Some(target) = target else {
                return Ok(None);
            };
            let mut pass = Pass {
                target,
                positions: Positions {
                    data_dir,
                    sources: BTreeMap::new(),
                },
                settings: fingerprint,
                copies: BTreeMap::new(),
                unusable: BTreeMap::new(),
                no_room: false,
                out: Outcome::default(),
                said: BTreeSet::new(),
            };
            pass.list_copies()?;
            Ok(Some(pass))
        });
        let mut pass = match opened {
            Ok(Some(pass)) => pass,
            Ok(None) => return Outcome::default(),
            Err(error) => {
                let text = format!("cannot use {}: {error}", self.target.display());
                let mut out = Outcome::default();
                if self.said.insert(text.clone()) {
                    out.notes.push(text.clone());
                }
                out.problems = wanted
                    .iter()
                    .map(|wanted| (wanted.id.clone(), text.clone()))
                    .collect();
                return out;
            }
        };
        // Without a source nobody reads it.
        let wanted: BTreeMap<&str, &Wanted> = wanted
            .iter()
            .filter(|wanted| is_container_id(&wanted.id) && !wanted.sources.is_empty())
            .map(|wanted| (wanted.id.as_str(), wanted))
            .collect();
        let mut state = self.load(&mut pass);
        for wanted in wanted.values() {
            let container = state.containers.entry(wanted.id.clone()).or_default();
            container.name.clone_from(&wanted.name);
        }

        self.clean(&mut pass, &mut state, &wanted);
        match Dir::open(&self.containers) {
            Ok(root) => {
                for wanted in wanted.values() {
                    if let Some(container) = state.containers.get_mut(&wanted.id) {
                        self.container(&mut pass, &root, wanted, container);
                    }
                }
                forget(&mut pass, &root, &mut state, &wanted);
            }
            Err(error) => {
                let text = format!("cannot open {}: {error}", self.containers.display());
                for wanted in wanted.values() {
                    self.problem(&mut pass, wanted, None, &text);
                }
            }
        }
        if let Err(error) = self.save(&pass.target, &state) {
            let text = format!(
                "cannot write {STATE_FILE} in {}: {error}, so after a restart of the helper logs \
                 that were read may be sent again",
                self.target.display()
            );
            for wanted in wanted.values() {
                self.problem(&mut pass, wanted, None, &text);
            }
        }
        self.state = Some(state);
        self.said = pass.said;
        pass.out
    }

    /// The target folder; `None` when there is none and nothing is wanted.
    fn open_target(&self, idle: bool) -> io::Result<Option<Dir>> {
        let opened = match Dir::open(&self.target) {
            Err(error) if gone(&error) && idle => return Ok(None),
            Err(error) if gone(&error) => {
                fs::create_dir(&self.target)?;
                Dir::open(&self.target)
            }
            opened => opened,
        };
        opened?.ours(self.group).map(Some)
    }

    /// Report a problem, of a file (its key and name) or of the whole container, and note it when
    /// the last pass did not have it. A renumbered file's problem is not a new one.
    fn problem(&self, pass: &mut Pass, wanted: &Wanted, file: Option<(&str, &str)>, text: &str) {
        let (key, name) = match file {
            Some((key, name)) => (key, format!("{name}: ")),
            None => ("", String::new()),
        };
        let said = format!("{} {key} {text}", wanted.id);
        let text = format!(
            "container {} ({}): {name}{text}",
            wanted.name,
            short_id(&wanted.id)
        );
        if !self.said.contains(&said) {
            pass.out.notes.push(text.clone());
        }
        pass.said.insert(said);
        pass.out.problems.push((wanted.id.clone(), text));
    }

    fn load(&mut self, pass: &mut Pass) -> State {
        let settings = pass.settings;
        let fresh = State {
            format: FORMAT.into(),
            version: VERSION,
            fingerprint: [
                settings.lines,
                settings.ignored_header_bytes,
                settings.max_line_bytes,
            ],
            containers: BTreeMap::new(),
        };
        let loaded = match self.state.take() {
            Some(state) => Ok(state),
            None => crate::policy::read_regular(&pass.target.at(STATE_FILE), MAX_STATE_BYTES)
                .and_then(|(_, text)| Ok(serde_json::from_str::<State>(&text)?)),
        };
        match loaded {
            Ok(state) if (&state.format, state.version) != (&fresh.format, fresh.version) => {
                pass.out.notes.push(format!(
                    "{STATE_FILE} in {} has another format; it is written anew, and compressed \
                     logs that were read may be sent again",
                    self.target.display()
                ));
                fresh
            }
            Ok(state) if state.fingerprint == fresh.fingerprint => state,
            Ok(_) => fresh,
            Err(error) if gone(&error) => fresh,
            Err(error) => {
                pass.out.notes.push(format!(
                    "{STATE_FILE} in {} cannot be used: {error}; it is written anew, and \
                     compressed logs that were read may be sent again",
                    self.target.display()
                ));
                fresh
            }
        }
    }

    fn save(&mut self, target: &Dir, state: &State) -> io::Result<()> {
        let text = serde_json::to_string(state)?;
        if text != self.saved {
            target.put(STATE_FILE, 0o600, None, |out| {
                out.write_all(text.as_bytes()).map(|()| true)
            })?;
            self.saved = text;
        }
        Ok(())
    }

    /// Remove the copies that every source has read, and those no longer wanted.
    fn clean(&mut self, pass: &mut Pass, state: &mut State, wanted: &BTreeMap<&str, &Wanted>) {
        let mut removed: Vec<(String, String, Option<String>)> = Vec::new();
        for (id, copies) in &pass.copies {
            let wanted = wanted.get(id.as_str());
            let container = state.containers.entry(id.clone()).or_default();
            let label = container.label(id);
            for (key, copy) in copies {
                let file = container.files.entry(key.clone()).or_default();
                if !file.whole {
                    // Made by a helper whose state is lost.
                    match adopt(&pass.target, id, key, pass.settings) {
                        Ok(adopted) => *file = adopted,
                        Err(error) => {
                            pass.out.notes.push(format!(
                                "{label}: cannot read the unpacked copy {key}.log: {error}"
                            ));
                            continue;
                        }
                    }
                }
                // It may not be read yet: it stays until that is known.
                if wanted.is_some_and(|w| pass.positions.unknown(&w.sources).is_some()) {
                    continue;
                }
                let readers = wanted.map_or_else(BTreeSet::new, |w| w.readers(copy.modified_ms));
                file.update(&readers, &mut pass.positions);
                // Nothing is said of one that was read.
                let why = match file.loss() {
                    None => None,
                    Some(loss) if wanted.is_none() => {
                        Some(format!("it is no longer wanted; {loss}"))
                    }
                    Some(loss) if readers.is_empty() => {
                        Some(format!("it is older than what is wanted now; {loss}"))
                    }
                    Some(loss) if file.checksum.is_none() => Some(format!(
                        "Vector does not read it with these settings; {loss}"
                    )),
                    Some(_) => continue,
                };
                let name = &file.name;
                let note = why
                    .map(|why| format!("{label}: the unpacked copy of {name} is removed: {why}"));
                if !file.done() {
                    container.files.remove(key);
                }
                removed.push((id.clone(), key.clone(), note));
            }
        }
        // Saved before the copies go: what was read must not look unread after a crash. A failure
        // is reported at the end of the pass.
        if removed.is_empty() || self.save(&pass.target, state).is_err() {
            return;
        }
        for (id, key, note) in removed {
            let result = pass
                .target
                .child(&id)
                .and_then(|dir| fs::remove_file(dir.at(&format!("{key}.log"))));
            if let Err(error) = result {
                let note = note.unwrap_or_else(|| format!("container {}", short_id(&id)));
                pass.out.notes.push(format!(
                    "{note}; the unpacked copy {key}.log cannot be removed: {error}"
                ));
                continue;
            }
            pass.out.notes.extend(note);
            if let Some(files) = pass.copies.get_mut(&id) {
                files.remove(&key);
                if files.is_empty() {
                    pass.copies.remove(&id);
                    let _ = fs::remove_dir(pass.target.at(&id));
                }
            }
        }
    }

    /// One container: unpack the `.gz` files some source has not read, the oldest first.
    fn container(
        &mut self,
        pass: &mut Pass,
        root: &Dir,
        wanted: &Wanted,
        container: &mut Container,
    ) {
        let id = wanted.id.as_str();
        let unusable = pass.unusable.get(id).cloned();
        if let Some(error) = unusable.or_else(|| pass.positions.unknown(&wanted.sources)) {
            let text = format!("its compressed logs are not looked at: {error}");
            return self.problem(pass, wanted, None, &text);
        }
        let opened = match root.child(id).and_then(|dir| Ok((dir.names()?, dir))) {
            Ok(opened) => Some(opened),
            Err(error) if gone(&error) => None,
            Err(error) => {
                let text = format!("its log folder cannot be opened: {error}");
                return self.problem(pass, wanted, None, &text);
            }
        };
        let label = container.label(id);
        let mut present: BTreeSet<String> = BTreeSet::new();
        let mut unseen = false;
        if let Some((names, dir)) = opened {
            let mut found: Vec<(i64, Reverse<u32>, String)> = Vec::new();
            for number in numbers(id, &names) {
                let plain = format!("{id}-json.log.{number}");
                let looked = dir.file(&format!("{plain}.gz")).and_then(|(file, _)| {
                    // While the plain file is there it is being compressed. Looked at before the
                    // time is taken: once it is gone, the `.gz` is complete.
                    let compressing = fs::symlink_metadata(dir.at(&plain)).is_ok();
                    Ok((file.metadata()?, compressing))
                });
                match looked {
                    Ok((metadata, compressing)) => {
                        let key = key(&metadata);
                        if present.insert(key.clone()) && !compressing {
                            found.push((modified_ms(&metadata), Reverse(number), key));
                        }
                    }
                    Err(error) if gone(&error) => {}
                    Err(error) => {
                        unseen = true;
                        let name = short(number);
                        let text = format!("it cannot be opened: {error}");
                        self.problem(pass, wanted, Some((&name, &name)), &text);
                    }
                }
            }
            found.sort();
            pass.no_room = false;
            for (modified, Reverse(number), key) in found {
                let name = short(number);
                let known = container.files.get(&key).is_some_and(Rotated::done);
                let readers = wanted.readers(modified);
                if readers.is_empty() && !known && !pass.has_copy(id, &key) {
                    if let Some(loss) = container.files.remove(&key).and_then(|file| file.loss()) {
                        pass.out.notes.push(format!(
                            "{label}: {name} is not unpacked: it is older than what is wanted \
                             now; {loss}"
                        ));
                    }
                    continue;
                }
                let file = container.files.entry(key.clone()).or_default();
                file.name.clone_from(&name);
                file.update(&readers, &mut pass.positions);
                if file.done() || pass.has_copy(id, &key) {
                    continue;
                }
                match self.file(pass, &dir, wanted, &readers, number, &key, file) {
                    Ok(None) => {}
                    Ok(Some(note)) => pass.out.notes.push(format!("{label}: {name} {note}")),
                    Err(text) => self.problem(pass, wanted, Some((&key, &name)), &text),
                }
            }
        }
        if unseen {
            return;
        }
        // What Docker deleted.
        container.files.retain(|key, file| {
            if present.contains(key) || pass.has_copy(id, key) {
                return true;
            }
            file.update_known(&mut pass.positions);
            if let Some(loss) = file.loss() {
                pass.out.notes.push(format!(
                    "{label}: Docker deleted {} before it was unpacked; {loss}",
                    file.name
                ));
            }
            false
        });
    }

    /// One `.gz` some source may not have read to its end. A note when it was unpacked, nothing
    /// when there is nothing to do or to say yet, an error with the problem.
    #[allow(clippy::too_many_arguments)]
    fn file(
        &mut self,
        pass: &mut Pass,
        dir: &Dir,
        wanted: &Wanted,
        readers: &BTreeSet<String>,
        number: u32,
        key: &str,
        file: &mut Rotated,
    ) -> Result<Option<String>, String> {
        let name = format!("{}-json.log.{number}.gz", wanted.id);
        // A position past the size limit may be the end, so such a file is counted that far. It is
        // only counted, nothing of it is kept.
        if !file.whole
            && file.failures < BAD_PASSES
            && self.limits.file_bytes.max(file.least_read()) >= file.length
        {
            let Some(gz) = reopen(dir, &name, key)? else {
                return Ok(None);
            };
            match self.measure(pass, gz, readers, file) {
                Ok(measured) => *file = measured,
                Err(error) => {
                    file.failures += 1;
                    file.error = error.to_string();
                    if file.failures < BAD_PASSES {
                        return Ok(None);
                    }
                }
            }
        }
        if file.failures >= BAD_PASSES {
            return Err(format!("it is damaged or cut short: {}", file.error));
        }
        if file.done() {
            return Ok(None);
        }
        if !file.whole || file.length > self.limits.file_bytes {
            return Err(format!(
                "it is not unpacked, as it is larger than the limit of {} bytes",
                self.limits.file_bytes
            ));
        }
        if file.checksum.is_none() {
            return Err("Vector cannot tell it from other files, so it is not unpacked".into());
        }
        let waits = format!(
            "it waits for room: the unpacked copies may take {} bytes in all, and {} bytes of the \
             disk stay free",
            self.limits.total_bytes, self.limits.keep_free_bytes
        );
        // Strictly the oldest first: a newer file does not overtake one that waits.
        pass.no_room = pass.no_room
            || pass.used().saturating_add(file.length) > self.limits.total_bytes
            || !self.fits(&pass.target, file.length)?;
        if pass.no_room {
            return Err(waits);
        }
        let Some(gz) = reopen(dir, &name, key)? else {
            return Ok(None);
        };
        match self.unpack(pass, gz, &wanted.id, key, file.length) {
            Ok(true) => Ok(Some(format!(
                "is unpacked: {} bytes, {} of them still to be read",
                file.length,
                file.unread()
            ))),
            Ok(false) => {
                pass.no_room = true;
                Err(waits)
            }
            Err(error) => Err(format!("it cannot be unpacked: {error}")),
        }
    }

    fn fits(&self, dir: &Dir, bytes: u64) -> Result<bool, String> {
        let free = dir
            .free()
            .map_err(|error| format!("the free space is not known: {error}"))?;
        Ok(free >= bytes.saturating_add(self.limits.keep_free_bytes))
    }

    fn decoder(&mut self, gz: File) -> MultiGzDecoder<File> {
        #[cfg(test)]
        {
            self.decompressed += 1;
        }
        MultiGzDecoder::new(gz)
    }

    /// Decompress a file to nowhere, for its fingerprint and its length: to its end, or past the
    /// size limit and every position.
    fn measure(
        &mut self,
        pass: &mut Pass,
        gz: File,
        sources: &BTreeSet<String>,
        file: &Rotated,
    ) -> io::Result<Rotated> {
        let mut reader = self.decoder(gz);
        let mut head = Vec::new();
        let needed = pass.settings.bytes_needed() as u64;
        (&mut reader).take(needed).read_to_end(&mut head)?;
        let mut measured = Rotated {
            name: file.name.clone(),
            read: file.read.clone(),
            checksum: match fingerprint_bytes(&head, pass.settings) {
                Fingerprint::Checksum(checksum) => Some(checksum),
                Fingerprint::TooShort | Fingerprint::Compressed => None,
            },
            ..Rotated::default()
        };
        measured.update(sources, &mut pass.positions);
        let most = self.limits.file_bytes.max(measured.least_read());
        measured.count(&head);
        let mut buffer = vec![0u8; CHUNK];
        while measured.length <= most && !measured.whole {
            let read = read_some(&mut reader, &mut buffer)?;
            measured.count(&buffer[..read]);
            measured.whole = read == 0;
        }
        Ok(measured)
    }

    /// Write the copy; `false` when the disk filled up meanwhile.
    fn unpack(
        &mut self,
        pass: &mut Pass,
        gz: File,
        id: &str,
        key: &str,
        length: u64,
    ) -> io::Result<bool> {
        let metadata = gz.metadata()?;
        // No more than was counted, whatever it holds now.
        let mut reader = self.decoder(gz).take(length.saturating_add(1));
        let dir = pass.target.make_child(id, self.group)?;
        let done = dir.put(&format!("{key}.log"), 0o640, self.group, |out| {
            let mut buffer = vec![0u8; CHUNK];
            let mut written = 0u64;
            loop {
                let read = read_some(&mut reader, &mut buffer)?;
                if read == 0 {
                    break;
                }
                if !self.fits(&dir, read as u64).map_err(io::Error::other)? {
                    return Ok(false);
                }
                out.write_all(&buffer[..read])?;
                written += read as u64;
            }
            if written != length {
                return Err(io::Error::other("its length changed"));
            }
            out.set_modified(metadata.modified()?)?;
            Ok(true)
        });
        if matches!(done, Ok(true)) {
            let copy = Copied {
                length,
                modified_ms: modified_ms(&metadata),
            };
            let files = pass.copies.entry(id.to_string()).or_default();
            files.insert(key.to_string(), copy);
        } else {
            // Goes only when it is empty.
            let _ = fs::remove_dir(pass.target.at(id));
        }
        done
    }
}

/// Containers no longer wanted: say what was still waiting. What was read stays known while the
/// container is there, as it may be wanted again.
fn forget(pass: &mut Pass, root: &Dir, state: &mut State, wanted: &BTreeMap<&str, &Wanted>) {
    state.containers.retain(|id, container| {
        if wanted.contains_key(id.as_str()) || pass.unusable.contains_key(id) {
            return true;
        }
        let label = container.label(id);
        container.files.retain(|key, file| {
            file.update_known(&mut pass.positions);
            if file.done() || pass.has_copy(id, key) {
                return true;
            }
            if let Some(loss) = file.loss() {
                pass.out.notes.push(format!(
                    "{label}: {} is not unpacked: it is no longer wanted; {loss}",
                    file.name
                ));
            }
            false
        });
        let there = !matches!(fs::symlink_metadata(root.at(id)), Err(error) if gone(&error));
        !container.files.is_empty() && (there || pass.copies.contains_key(id))
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::checkpoints::CHECKPOINT_FILE_NAME;
    use crate::fingerprint::checksum;
    use flate2::write::GzEncoder;
    use flate2::Compression;
    use std::time::{Duration, SystemTime, UNIX_EPOCH};

    const NO_LIMITS: Limits = Limits {
        file_bytes: 1 << 30,
        total_bytes: 2 << 30,
        keep_free_bytes: 0,
    };

    /// A host: Docker's folder, the target and Vector's data folder.
    struct Host(PathBuf);

    impl Host {
        fn new(name: &str) -> Host {
            let root =
                std::env::temp_dir().join(format!("hsm-unpack-{name}-{}", std::process::id()));
            let _ = fs::remove_dir_all(&root);
            fs::create_dir_all(root.join("containers").join(id('a'))).unwrap();
            fs::create_dir_all(root.join("data")).unwrap();
            Host(root.canonicalize().unwrap())
        }

        fn unpacker(&self, limits: Limits) -> Unpacker {
            // SAFETY: getegid takes nothing and cannot fail.
            let group = unsafe { libc::getegid() };
            Unpacker::new(
                self.0.join("containers"),
                self.0.join("copies"),
                limits,
                Some((0, group)),
            )
        }

        fn run(&self, unpacker: &mut Unpacker, wanted: &[Wanted]) -> Outcome {
            unpacker.pass(
                wanted,
                &self.0.join("data"),
                &FingerprintSettings::default(),
            )
        }

        /// `<id>-json.log.<suffix>` of a container.
        fn log(&self, container: char, suffix: &str) -> PathBuf {
            let id = id(container);
            let dir = self.0.join("containers").join(&id);
            fs::create_dir_all(&dir).unwrap();
            dir.join(format!("{id}-json.log.{suffix}"))
        }

        /// Write a `.gz`, modified at `seconds`.
        fn gz(&self, container: char, number: u32, bytes: &[u8], seconds: u64) {
            let path = self.log(container, &format!("{number}.gz"));
            fs::write(&path, bytes).unwrap();
            let file = File::options().write(true).open(path).unwrap();
            file.set_modified(at(seconds)).unwrap();
        }

        /// The positions of a source, by the content of the file.
        fn positions(&self, source: &str, positions: &[(&[u8], usize)]) {
            let entries: Vec<String> = positions
                .iter()
                .map(|(content, position)| {
                    let end = content.iter().position(|&b| b == b'\n').unwrap() + 1;
                    format!(
                        r#"{{"fingerprint":{{"first_lines_checksum":{}}},"position":{position}}}"#,
                        checksum(&content[..end])
                    )
                })
                .collect();
            let dir = self.0.join("data").join(source);
            fs::create_dir_all(&dir).unwrap();
            let json = format!(r#"{{"version":"1","checkpoints":[{}]}}"#, entries.join(","));
            fs::write(dir.join(CHECKPOINT_FILE_NAME), json).unwrap();
        }

        fn copy_folder(&self, container: char) -> PathBuf {
            self.0.join("copies").join(id(container))
        }

        /// What Vector's include `<target>/<id>/*.log` finds.
        fn copies(&self, container: char) -> Vec<PathBuf> {
            let pattern = self.copy_folder(container).join("*.log");
            glob::glob(pattern.to_str().unwrap())
                .unwrap()
                .map(Result::unwrap)
                .collect()
        }
    }

    impl Drop for Host {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn id(container: char) -> String {
        container.to_string().repeat(64)
    }

    fn at(seconds: u64) -> SystemTime {
        UNIX_EPOCH + Duration::from_secs(seconds)
    }

    fn wanted(container: char) -> Wanted {
        Wanted {
            id: id(container),
            name: format!("app-{container}"),
            sources: BTreeMap::from([("docker".to_string(), i64::MIN)]),
        }
    }

    /// Lines that start with `first`.
    fn text(first: &str, lines: usize) -> Vec<u8> {
        let mut text = format!("{{\"log\":\"{first}\"}}\n").into_bytes();
        for line in 0..lines {
            text.extend_from_slice(format!("{{\"log\":\"{line}\"}}\n").as_bytes());
        }
        text
    }

    fn gzip(content: &[u8]) -> Vec<u8> {
        let mut encoder = GzEncoder::new(Vec::new(), Compression::default());
        encoder.write_all(content).unwrap();
        encoder.finish().unwrap()
    }

    fn mentions(lines: &[String], what: &str) -> usize {
        lines.iter().filter(|line| line.contains(what)).count()
    }

    #[test]
    fn a_file_read_halfway_is_unpacked_and_goes_when_it_is_read() {
        let host = Host::new("flow");
        let log = text("flow", 1000);
        host.gz('a', 1, &gzip(&log), 1_000);
        host.positions("docker", &[(&log, 500)]);
        let mut unpacker = host.unpacker(NO_LIMITS);
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(out.problems, []);
        assert_eq!(mentions(&out.notes, "json.log.1.gz is unpacked"), 1);

        let copies = host.copies('a');
        assert_eq!(copies.len(), 1);
        assert_eq!(fs::read(&copies[0]).unwrap(), log);
        let metadata = fs::metadata(&copies[0]).unwrap();
        assert_eq!(metadata.modified().unwrap(), at(1_000));
        assert_eq!(metadata.mode() & 0o7777, 0o640);
        for folder in [host.0.join("copies"), host.copy_folder('a')] {
            assert_eq!(fs::metadata(folder).unwrap().mode() & 0o7777, 0o750);
        }

        // Not read to the end yet: it stays, and nothing is said again.
        host.positions("docker", &[(&log, log.len() - 1)]);
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        assert_eq!(host.copies('a').len(), 1);

        host.positions("docker", &[(&log, log.len())]);
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        assert!(!host.copy_folder('a').exists());
        // Once to count it, once to write it.
        assert_eq!(unpacker.decompressed, 2);
    }

    /// A source that comes later reads from then on: what the first one read before is not its own,
    /// and unpacking it again would send it again through the first one.
    #[test]
    fn a_source_that_comes_later_does_not_bring_old_files_back() {
        let host = Host::new("later");
        let (old, new) = (text("old", 10), text("new", 10));
        host.gz('a', 2, &gzip(&old), 1_000);
        host.positions("docker", &[(&old, old.len())]);
        let mut unpacker = host.unpacker(NO_LIMITS);
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        // Vector forgot the position meanwhile.
        host.positions("docker", &[]);
        let mut both = wanted('a');
        both.sources.insert("other".into(), 2_000_000);
        assert_eq!(
            host.run(&mut unpacker, std::slice::from_ref(&both)),
            Outcome::default()
        );
        assert!(host.copies('a').is_empty());
        // What was written since is both's.
        host.gz('a', 1, &gzip(&new), 3_000);
        host.positions("docker", &[(&new, new.len())]);
        host.run(&mut unpacker, std::slice::from_ref(&both));
        assert_eq!(host.copies('a').len(), 1);
    }

    /// Vector forgets a position 60 s after it read a deleted file to its end.
    #[test]
    fn a_file_that_was_read_is_not_unpacked_again_when_vector_forgets_it() {
        let host = Host::new("forgotten");
        let (plain, copied) = (text("plain", 10), text("copied", 10));
        // One was read before it was compressed, one is read from the copy.
        host.gz('a', 2, &gzip(&plain), 1_000);
        host.gz('a', 1, &gzip(&copied), 2_000);
        host.positions("docker", &[(&plain, plain.len())]);
        let mut unpacker = host.unpacker(NO_LIMITS);
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 1);
        host.positions("docker", &[(&copied, copied.len())]);
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 0);

        host.positions("docker", &[]);
        let before = unpacker.decompressed;
        for _ in 0..3 {
            assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        }
        assert_eq!(unpacker.decompressed, before);
        // Nor after a restart of the helper, nor when it was not wanted for a while.
        let mut restarted = host.unpacker(NO_LIMITS);
        host.run(&mut restarted, &[]);
        assert_eq!(host.run(&mut restarted, &[wanted('a')]), Outcome::default());
        assert_eq!(restarted.decompressed, 0);
        assert_eq!(host.copies('a').len(), 0);
    }

    #[test]
    fn it_stays_until_the_last_source_has_read_it() {
        let host = Host::new("sources");
        let log = text("two", 10);
        host.gz('a', 1, &gzip(&log), 1_000);
        host.positions("docker", &[(&log, log.len())]);
        let mut both = wanted('a');
        both.sources.insert("other".into(), i64::MIN);
        let mut unpacker = host.unpacker(NO_LIMITS);
        host.run(&mut unpacker, &[both.clone()]);
        assert_eq!(host.copies('a').len(), 1);
        host.positions("other", &[(&log, log.len())]);
        host.run(&mut unpacker, &[both]);
        assert_eq!(host.copies('a').len(), 0);
    }

    #[test]
    fn positions_that_cannot_be_read_change_nothing() {
        let host = Host::new("positions");
        host.gz('a', 1, &gzip(&text("first", 10)), 1_000);
        let mut unpacker = host.unpacker(NO_LIMITS);
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 1);
        host.positions("docker", &[]);
        fs::write(host.0.join("data/docker").join(CHECKPOINT_FILE_NAME), "{").unwrap();
        host.gz('a', 2, &gzip(&text("second", 10)), 2_000);
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(out.problems.len(), 1);
        assert_eq!(host.copies('a').len(), 1);
    }

    #[test]
    fn a_bomb_is_never_written_and_is_reported() {
        let host = Host::new("bomb");
        let mut bomb = text("bomb", 0);
        bomb.resize(32 << 20, 0);
        host.gz('a', 1, &gzip(&bomb), 1_000);
        let fine = text("fine", 10);
        host.gz('a', 2, &gzip(&fine), 2_000);
        host.gz('b', 1, &gzip(&fine), 1_000);
        let mut unpacker = host.unpacker(Limits {
            file_bytes: 1 << 20,
            ..NO_LIMITS
        });
        let both = [wanted('a'), wanted('b')];
        let out = host.run(&mut unpacker, &both);
        assert_eq!(out.problems.len(), 1);
        assert_eq!(out.problems[0].0, id('a'));
        for what in ["app-a", "json.log.1.gz", "limit of 1048576 bytes"] {
            assert!(out.problems[0].1.contains(what), "{out:?}");
        }
        assert_eq!(mentions(&out.notes, "limit of 1048576 bytes"), 1);
        // The other files are not held up by it.
        assert_eq!(host.copies('a').len(), 1);
        assert_eq!(host.copies('b').len(), 1);

        // It stays a problem, is noted once, also when renumbered, and costs nothing more.
        let before = unpacker.decompressed;
        fs::rename(host.log('a', "1.gz"), host.log('a', "3.gz")).unwrap();
        let out = host.run(&mut unpacker, &both);
        assert_eq!((out.notes.len(), out.problems.len()), (0, 1), "{out:?}");
        assert_eq!(unpacker.decompressed, before);

        // Vector had the plain file open and read it to its end after all.
        host.positions("docker", &[(&bomb, bomb.len())]);
        assert_eq!(host.run(&mut unpacker, &both), Outcome::default());
    }

    #[test]
    fn the_total_limit_lets_the_oldest_go_first_and_the_next_wait() {
        let host = Host::new("total");
        let (old, new) = (text("old", 100), text("new", 1));
        host.gz('a', 2, &gzip(&old), 1_000);
        host.gz('a', 1, &gzip(&new), 2_000);
        let mut unpacker = host.unpacker(Limits {
            total_bytes: old.len() as u64 + 1,
            ..NO_LIMITS
        });
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 1);
        assert_eq!(fs::read(&host.copies('a')[0]).unwrap(), old);
        assert_eq!(mentions(&out.notes, "waits for room"), 1);
        assert_eq!(out.problems.len(), 1);
        let before = unpacker.decompressed;
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!((out.notes.len(), out.problems.len()), (0, 1), "{out:?}");
        assert_eq!(unpacker.decompressed, before);

        host.positions("docker", &[(&old, old.len())]);
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(out.problems, []);
        assert_eq!(host.copies('a').len(), 1);
        assert_eq!(fs::read(&host.copies('a')[0]).unwrap(), new);
    }

    #[test]
    fn the_free_space_is_kept_and_a_waiting_file_docker_deletes_is_said() {
        let host = Host::new("free");
        let log = text("free", 10);
        host.gz('a', 1, &gzip(&log), 1_000);
        let mut unpacker = host.unpacker(Limits {
            keep_free_bytes: u64::MAX,
            ..NO_LIMITS
        });
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(out.problems.len(), 1);
        assert!(out.problems[0].1.contains("waits for room"), "{out:?}");
        assert!(!host.copy_folder('a').exists());

        // Filled up while it is written: nothing is left behind.
        let target = Dir::open(&host.0.join("copies")).unwrap();
        let gz = File::open(host.log('a', "1.gz")).unwrap();
        let mut pass = Pass {
            target,
            positions: Positions {
                data_dir: Path::new("/"),
                sources: BTreeMap::new(),
            },
            settings: &FingerprintSettings::default(),
            copies: BTreeMap::new(),
            unusable: BTreeMap::new(),
            no_room: false,
            out: Outcome::default(),
            said: BTreeSet::new(),
        };
        let done = unpacker.unpack(&mut pass, gz, &id('a'), "key", log.len() as u64);
        assert!(!done.unwrap());
        assert!(!host.copy_folder('a').exists());

        fs::remove_file(host.log('a', "1.gz")).unwrap();
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(out.problems, []);
        let deleted = "Docker deleted json.log.1.gz before it was unpacked";
        assert_eq!(mentions(&out.notes, deleted), 1, "{out:?}");

        host.gz('a', 1, &gzip(&log), 2_000);
        unpacker.limits.keep_free_bytes = 0;
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 1);
    }

    #[test]
    fn links_are_refused() {
        let host = Host::new("links");
        let symlink = |target: &Path, link: PathBuf| std::os::unix::fs::symlink(target, link);
        let secret = host.0.join("secret.gz");
        fs::write(&secret, gzip(&text("secret", 1))).unwrap();
        symlink(&secret, host.log('a', "1.gz")).unwrap();
        let elsewhere = host.0.join("elsewhere");
        fs::create_dir(&elsewhere).unwrap();
        let inside = elsewhere.join(format!("{}-json.log.1.gz", id('b')));
        fs::copy(&secret, inside).unwrap();
        symlink(&elsewhere, host.0.join("containers").join(id('b'))).unwrap();
        host.gz('c', 1, &gzip(&text("fine", 1)), 1_000);
        let mut unpacker = host.unpacker(NO_LIMITS);
        let all = [wanted('a'), wanted('b'), wanted('c')];
        let out = host.run(&mut unpacker, &all);
        let ids: Vec<&str> = out.problems.iter().map(|(id, _)| id.as_str()).collect();
        assert_eq!(ids, [id('a'), id('b')]);
        assert_eq!(host.copies('a').len() + host.copies('b').len(), 0);
        assert_eq!(host.copies('c').len(), 1);

        // Nor is anything written through a link.
        let linked = host.0.join("linked");
        symlink(&elsewhere, linked.clone()).unwrap();
        for target in [linked.clone(), linked.join("copies")] {
            fs::create_dir_all(elsewhere.join("copies")).unwrap();
            let mut through = Unpacker::new(host.0.join("containers"), target, NO_LIMITS, None);
            assert_eq!(host.run(&mut through, &all).problems.len(), 3);
        }
        assert!(!elsewhere.join(STATE_FILE).exists());
        assert!(!elsewhere.join("copies").join(STATE_FILE).exists());
    }

    #[test]
    fn a_partial_file_is_tried_again_and_a_damaged_one_becomes_a_problem() {
        let host = Host::new("partial");
        let log = text("partial", 1000);
        let whole = gzip(&log);
        host.gz('a', 1, &whole[..whole.len() / 2], 1_000);
        let mut unpacker = host.unpacker(NO_LIMITS);
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        host.gz('a', 1, &whole, 1_001);
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(fs::read(&host.copies('a')[0]).unwrap(), log);

        for (number, bytes) in [(2, &whole[..20]), (3, b"not gzip".as_slice()), (4, b"")] {
            host.gz('b', number, bytes, 1_000);
        }
        for pass in 1..=BAD_PASSES + 1 {
            let out = host.run(&mut unpacker, &[wanted('b')]);
            let expected = if pass < BAD_PASSES { 0 } else { 3 };
            assert_eq!(out.problems.len(), expected, "pass {pass}: {out:?}");
            let noted = if pass == BAD_PASSES { 3 } else { 0 };
            assert_eq!(mentions(&out.notes, "damaged or cut short"), noted);
        }
        // It is left alone then.
        let before = unpacker.decompressed;
        host.run(&mut unpacker, &[wanted('b')]);
        assert_eq!(unpacker.decompressed, before);
    }

    #[test]
    fn a_file_still_being_compressed_is_left_alone() {
        let host = Host::new("compressing");
        let log = text("compressing", 10);
        host.gz('a', 1, &gzip(&log), 1_000);
        fs::write(host.log('a', "1"), &log).unwrap();
        let mut unpacker = host.unpacker(NO_LIMITS);
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        assert_eq!(unpacker.decompressed, 0);
        fs::remove_file(host.log('a', "1")).unwrap();
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 1);
    }

    #[test]
    fn a_rotation_while_a_copy_waits_changes_nothing() {
        let host = Host::new("rotation");
        let (first, second) = (text("first", 10), text("second", 10));
        host.gz('a', 1, &gzip(&first), 1_000);
        let mut unpacker = host.unpacker(NO_LIMITS);
        host.run(&mut unpacker, &[wanted('a')]);
        let copy = host.copies('a').remove(0);
        fs::rename(host.log('a', "1.gz"), host.log('a', "2.gz")).unwrap();
        host.gz('a', 1, &gzip(&second), 2_000);
        let out = host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!((out.notes.len(), out.problems.len()), (1, 0), "{out:?}");
        assert_eq!(host.copies('a').len(), 2);
        assert!(copy.exists());
        assert_eq!(unpacker.decompressed, 4);

        // Docker deletes the first one: its copy is still read.
        fs::remove_file(host.log('a', "2.gz")).unwrap();
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        assert!(copy.exists());
        host.positions("docker", &[(&first, first.len())]);
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        assert!(!copy.exists());
        assert_eq!(host.copies('a').len(), 1);
    }

    #[test]
    fn nothing_older_than_wanted_is_unpacked() {
        let host = Host::new("since");
        let (old, new) = (text("old", 10), text("new", 10));
        host.gz('a', 2, &gzip(&old), 1_000);
        host.gz('a', 1, &gzip(&new), 2_000);
        let mut recent = wanted('a');
        recent.sources.insert("docker".into(), 2_000_000);
        let mut unpacker = host.unpacker(NO_LIMITS);
        let out = host.run(&mut unpacker, &[recent.clone()]);
        assert_eq!((out.notes.len(), out.problems.len()), (1, 0), "{out:?}");
        assert_eq!(host.copies('a').len(), 1);
        assert_eq!(fs::read(&host.copies('a')[0]).unwrap(), new);
        assert_eq!(unpacker.decompressed, 2);

        // A copy that has become too old is not kept for ever.
        recent.sources.insert("docker".into(), 2_000_001);
        let out = host.run(&mut unpacker, &[recent]);
        assert_eq!(mentions(&out.notes, "older than what is wanted"), 1);
        assert_eq!(host.copies('a').len(), 0);
    }

    #[test]
    fn what_was_not_read_of_a_container_no_longer_wanted_is_said() {
        let host = Host::new("unwanted");
        let log = text("unwanted", 10);
        host.gz('a', 1, &gzip(&log), 1_000);
        host.positions("docker", &[(&log, 30)]);
        let mut unpacker = host.unpacker(NO_LIMITS);
        host.run(&mut unpacker, &[wanted('a')]);
        fs::remove_dir_all(host.0.join("containers").join(id('a'))).unwrap();
        // Still wanted: it is read on from the copy.
        assert_eq!(host.run(&mut unpacker, &[wanted('a')]), Outcome::default());
        host.positions("docker", &[(&log, 40)]);
        let out = host.run(&mut unpacker, &[]);
        let (unread, all) = (log.len() - 40, log.len());
        let lost = format!("{unread} of its {all} bytes were not read");
        assert_eq!(mentions(&out.notes, &lost), 1, "{out:?}");
        assert_eq!(mentions(&out.notes, "app-a"), 1);
        assert!(!host.copy_folder('a').exists());
        assert_eq!(host.run(&mut unpacker, &[]), Outcome::default());
    }

    #[test]
    fn a_restart_adopts_the_copies_and_removes_half_written_ones() {
        let host = Host::new("restart");
        let log = text("restart", 10);
        host.gz('a', 1, &gzip(&log), 1_000);
        host.run(&mut host.unpacker(NO_LIMITS), &[wanted('a')]);
        let half = host.copy_folder('a').join("1-2.3-4.log.tmp");
        // With the state and without it.
        for lost in [false, true] {
            fs::write(&half, "half").unwrap();
            if lost {
                fs::write(host.0.join("copies").join(STATE_FILE), "{").unwrap();
            }
            let mut restarted = host.unpacker(NO_LIMITS);
            let out = host.run(&mut restarted, &[wanted('a')]);
            assert_eq!(out.notes.len(), usize::from(lost), "{out:?}");
            assert_eq!(restarted.decompressed, 0);
            assert_eq!(host.copies('a').len(), 1);
            assert!(!half.exists());
        }
        host.positions("docker", &[(&log, log.len())]);
        host.run(&mut host.unpacker(NO_LIMITS), &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 0);
    }

    #[test]
    fn every_member_of_a_gz_is_unpacked() {
        let host = Host::new("members");
        let (one, two) = (text("one", 10), text("two", 10));
        host.gz('a', 1, &[gzip(&one), gzip(&two)].concat(), 1_000);
        host.run(&mut host.unpacker(NO_LIMITS), &[wanted('a')]);
        let copy = fs::read(&host.copies('a')[0]).unwrap();
        assert_eq!(copy, [one, two].concat());
    }

    /// Vector waits at the last newline: an unfinished last line does not keep the copy for ever.
    #[test]
    fn a_file_is_read_at_the_end_of_its_last_complete_line() {
        let host = Host::new("last-line");
        let mut log = text("last", 10);
        let end = log.len();
        log.extend_from_slice(b"{\"log\":\"cut");
        host.gz('a', 1, &gzip(&log), 1_000);
        let mut unpacker = host.unpacker(NO_LIMITS);
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 1);
        host.positions("docker", &[(&log, end)]);
        host.run(&mut unpacker, &[wanted('a')]);
        assert_eq!(host.copies('a').len(), 0);
    }
}
