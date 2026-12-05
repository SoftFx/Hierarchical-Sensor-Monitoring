//! One matched name of the survey on Windows (#2040, part W2): `crate::files::Survey` finds the
//! names with Vector's own glob, and this opens each one beneath its read root without following
//! a link ([`crate::win::handles`]).
//!
//! * A name reached through a link (a junction, a symbolic link, any reparse point) is not
//!   surveyed, and its source deletes nothing: Vector follows junctions (a documented residual,
//!   ADR-0026), so what the agent sees of that source is not all Vector reads.
//! * Identity is `FILE_ID_INFO` (volume serial number and file id); size, modification and change
//!   time and the link count come from the same handle, and so do the fingerprint and the unread
//!   complete lines. A file with more than one name is surveyed, and the deletion rule keeps it
//!   (`Kept::HardLinked`).
//! * The handle shares read, write and delete: the survey never stands in a writer's way, nor in
//!   Vector's.

use std::path::{Path, PathBuf};

use windows_sys::Win32::Storage::FileSystem::{
    FILE_READ_DATA, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE,
};

use crate::checkpoints::CheckpointIndex;
use crate::files::{complete_lines_end, read_position, Found, SurveyedFile};
use crate::fingerprint::{fingerprint_reader, Fingerprint};
use crate::platform::{self, PathFlavor};
use crate::topology::FileSource;
use crate::win::handles::{open_file_beneath, Facts, OpenError};

/// The deepest of `roots` that `path` is under.
pub fn root_of<'r>(path: &Path, roots: &'r [PathBuf]) -> Option<&'r Path> {
    roots
        .iter()
        .filter(|root| platform::is_under(path, root, PathFlavor::Windows))
        .max_by_key(|root| platform::component_count(root, PathFlavor::Windows))
        .map(PathBuf::as_path)
}

/// Look at one name the glob matched (see the module).
pub(crate) fn survey_file(
    path: &Path,
    source: &FileSource,
    roots: &[PathBuf],
    index: &CheckpointIndex,
) -> Result<Found, String> {
    let Some(root) = root_of(path, roots) else {
        return Ok(Found::Skipped);
    };
    let file = match open_file_beneath(
        root,
        path,
        FILE_READ_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
    ) {
        Ok(file) => file,
        Err(OpenError::NotFound) => return Ok(Found::Skipped),
        Err(OpenError::Link(link)) => {
            return Ok(Found::Linked(format!(
                "{} is reached through a link ({})",
                path.display(),
                link.display()
            )))
        }
        Err(OpenError::Refused(why)) => {
            return Ok(Found::Linked(format!(
                "{} is not followed: {why}",
                path.display()
            )))
        }
        // A folder the pattern matched (opened as a file: access denied) is not a log file; a file
        // this account may not read is a doubt, as on Linux.
        Err(error) => {
            if std::fs::symlink_metadata(path).is_ok_and(|metadata| metadata.is_dir()) {
                return Ok(Found::Skipped);
            }
            return Err(format!("cannot open {}: {error}", path.display()));
        }
    };
    let facts =
        Facts::of(&file).map_err(|error| format!("cannot stat {}: {error}", path.display()))?;
    if facts.directory {
        return Ok(Found::Skipped);
    }
    let fingerprint = fingerprint_reader(&file, &source.fingerprint)
        .map_err(|error| format!("cannot fingerprint {}: {error}", path.display()));
    let complete_end = match fingerprint {
        Ok(Fingerprint::Checksum(checksum)) => {
            let position = read_position(index, checksum, &source.id);
            (position < facts.size)
                .then(|| complete_lines_end(&file, position, facts.size).ok())
                .flatten()
        }
        _ => None,
    };
    Ok(Found::File(SurveyedFile {
        path: path.to_path_buf(),
        source: source.id.clone(),
        id: facts.id(),
        size: facts.size,
        modified: facts.modified(),
        changed: facts.changed(),
        links: u64::from(facts.links),
        fingerprint,
        complete_end,
    }))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::files::Survey;
    use crate::win::handles::tests::{junction, scratch};
    use std::fs;

    fn source(include: &str, data_dir: &Path) -> FileSource {
        fs::create_dir_all(data_dir).unwrap();
        FileSource {
            id: "app".into(),
            include: vec![include.to_string()],
            exclude: Vec::new(),
            fingerprint: crate::fingerprint::FingerprintSettings::default(),
            data_dir: Some(data_dir.to_path_buf()),
            deletion_blockers: Vec::new(),
        }
    }

    fn names(survey: &Survey) -> Vec<String> {
        let mut names: Vec<String> = survey
            .files
            .iter()
            .map(|file| {
                file.path
                    .file_name()
                    .unwrap()
                    .to_string_lossy()
                    .into_owned()
            })
            .collect();
        names.sort();
        names
    }

    /// Vector's glob finds names through a junction; the survey does not follow it, and the
    /// source deletes nothing. A hard link is surveyed with its link count (the rule keeps it).
    #[test]
    fn a_junction_is_not_followed_and_turns_deletion_off_and_a_hard_link_is_kept() {
        let dir = scratch("survey");
        let root = dir.join("logs");
        let app = root.join("app");
        let outside = dir.join("outside");
        fs::create_dir_all(&app).unwrap();
        fs::create_dir_all(&outside).unwrap();
        fs::write(app.join("plain.log"), b"plain line\n").unwrap();
        fs::write(outside.join("deep.log"), b"behind the junction\n").unwrap();
        fs::write(dir.join("other.log"), b"hard linked\n").unwrap();
        fs::hard_link(dir.join("other.log"), app.join("twice.log")).unwrap();
        let pattern = format!(r"{}\*\*.log", root.display());
        let plain = Survey::take(
            &[source(&pattern, &dir.join("data"))],
            std::slice::from_ref(&root),
        );
        assert!(plain.doubts.is_empty(), "{:?}", plain.doubts);
        assert_eq!(names(&plain), vec!["plain.log", "twice.log"]);
        assert!(plain.deletion_off.is_empty());
        let twice = plain
            .files
            .iter()
            .find(|file| file.path.ends_with("twice.log"))
            .unwrap();
        assert_eq!(twice.links, 2);
        let one = plain
            .files
            .iter()
            .find(|file| file.path.ends_with("plain.log"))
            .unwrap();
        assert_eq!((one.links, one.size), (1, 11));
        assert!(matches!(one.fingerprint, Ok(Fingerprint::Checksum(_))));

        junction(&root.join("linked"), &outside);
        let linked = Survey::take(
            &[source(&pattern, &dir.join("data"))],
            std::slice::from_ref(&root),
        );
        // The glob went through the junction (as Vector's does); the survey did not.
        assert_eq!(names(&linked), vec!["plain.log", "twice.log"]);
        let why = linked
            .deletion_off
            .get("app")
            .expect("deletion off for app");
        assert!(why.contains("deep.log") && why.contains("link"), "{why}");
        assert!(linked.doubts.is_empty(), "{:?}", linked.doubts);
        // A name outside every read root is none of the survey's business.
        let elsewhere = Survey::take(
            &[source(
                &format!(r"{}\*.log", outside.display()),
                &dir.join("data"),
            )],
            std::slice::from_ref(&root),
        );
        assert!(elsewhere.files.is_empty() && elsewhere.deletion_off.is_empty());
        fs::remove_dir_all(&dir).unwrap();
    }
}
