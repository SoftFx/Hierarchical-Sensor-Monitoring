//! The `local` folder (#2118 part 8, ADR-0026 point 15 as amended): a second `--config-dir` of
//! Vector beside the one HSM writes, for a Vector configuration the host's administrator makes by
//! hand. The agent never writes or deletes in it; it only lists it, to tell how many files it holds
//! and whether they changed since it last validated them. What it lists is what Vector 0.63 loads
//! of a configuration folder (checked against the bundled binary): the files named `*.toml`,
//! `*.yaml`, `*.yml` and `*.json` in it and in its component folders (`sources`, `transforms`,
//! `sinks`, `enrichment_tables`, `tests`). Anything else there Vector ignores, and so does this.

use std::fs;
use std::path::{Path, PathBuf};
use std::time::SystemTime;

/// The folder's name, beside `config` in the state folder.
pub const DIR: &str = "local";

/// The extensions Vector reads a configuration file by.
const EXTENSIONS: [&str; 4] = ["toml", "yaml", "yml", "json"];

/// The subfolders whose files Vector loads as one component each.
const COMPONENT_FOLDERS: [&str; 5] = [
    "sources",
    "transforms",
    "sinks",
    "enrichment_tables",
    "tests",
];

/// One configuration file of the folder: its path, size and last change. Two listings that differ
/// mean the folder changed (a file added, removed, replaced or edited).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Entry {
    pub path: PathBuf,
    pub len: u64,
    pub modified: Option<SystemTime>,
}

/// The configuration files Vector loads from `dir`, sorted by path. A missing folder is an error:
/// Vector does not start without it.
pub fn listing(dir: &Path) -> Result<Vec<Entry>, String> {
    let mut entries = Vec::new();
    add_files(dir, &mut entries)?;
    for folder in COMPONENT_FOLDERS {
        let sub = dir.join(folder);
        if fs::metadata(&sub).is_ok_and(|meta| meta.is_dir()) {
            add_files(&sub, &mut entries)?;
        }
    }
    entries.sort_by(|a, b| a.path.cmp(&b.path));
    Ok(entries)
}

fn add_files(dir: &Path, entries: &mut Vec<Entry>) -> Result<(), String> {
    let list = fs::read_dir(dir).map_err(|error| super::io_error("list", dir, error))?;
    for entry in list {
        let entry = entry.map_err(|error| super::io_error("list", dir, error))?;
        let path = entry.path();
        let config = path
            .extension()
            .and_then(|extension| extension.to_str())
            .is_some_and(|extension| EXTENSIONS.contains(&extension.to_ascii_lowercase().as_str()));
        if !config {
            continue;
        }
        // What Vector would open: a link is followed, as Vector follows it.
        let Ok(meta) = fs::metadata(&path) else {
            continue;
        };
        if !meta.is_file() {
            continue;
        }
        entries.push(Entry {
            path,
            len: meta.len(),
            modified: meta.modified().ok(),
        });
    }
    Ok(())
}

/// The first error line of what [`super::summary`] made of `vector validate`'s answer: the first of
/// its lines, without the exit code.
pub fn first_error(summary: &str) -> String {
    let message = summary
        .split_once(": ")
        .filter(|(head, _)| head.starts_with("vector validate"))
        .map_or(summary, |(_, rest)| rest);
    message.split("; ").next().unwrap_or(message).to_string()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_listing_has_what_vector_loads_and_nothing_else() {
        let dir = std::env::temp_dir().join(format!("hsm-local-listing-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(dir.join("sinks")).unwrap();
        fs::create_dir_all(dir.join("other")).unwrap();
        for name in [
            "a.toml",
            "b.YAML",
            "c.json",
            "readme.txt",
            "sinks/s.yml",
            "other/o.toml",
        ] {
            fs::write(dir.join(name), "x").unwrap();
        }
        let names: Vec<String> = listing(&dir)
            .unwrap()
            .iter()
            .map(|entry| {
                entry
                    .path
                    .strip_prefix(&dir)
                    .unwrap()
                    .to_string_lossy()
                    .replace('\\', "/")
            })
            .collect();
        assert_eq!(names, ["a.toml", "b.YAML", "c.json", "sinks/s.yml"]);
        fs::remove_dir_all(&dir).unwrap();
        assert!(listing(&dir).is_err(), "a missing folder is an error");
    }

    #[test]
    fn the_first_error_line_drops_the_exit_code_and_the_rest() {
        assert_eq!(
            first_error("vector validate exited 78: duplicate sink id found: out; second line"),
            "duplicate sink id found: out"
        );
        assert_eq!(first_error("cannot list /x: gone"), "cannot list /x: gone");
    }
}
