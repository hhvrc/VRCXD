//! Read-only counterpart of VRCX's ScreenshotMetadata folder browser.
//! The page requests metadata separately so a search never transfers image pixels.

use std::fs::{self, File};
use std::io::{self, Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::UNIX_EPOCH;

use base64::{Engine, engine::general_purpose::STANDARD};
use serde_json::json;

use super::{Answer, blocking, folders};
use crate::config::Config;
use crate::png_chunks::SIGNATURE;
use crate::proto::{ActionStatus, ReadPhotos};

const CHUNK: u64 = 1024 * 1024;

pub async fn read(request: ReadPhotos, config: &Config) -> Answer {
    let config = config.clone();
    blocking(move || {
        let Some(base) = folders::photos(&config).and_then(|p| p.canonicalize().ok()).filter(|p| p.is_dir()) else {
            return missing();
        };
        browse(&base, &request)
    })
    .await
}

fn missing() -> Answer {
    Answer::status(ActionStatus::NotFound, "Photo unavailable or changed. Refresh the photos folder.")
}

fn photo(base: &Path, name: &str) -> Option<PathBuf> {
    if name.contains([':', '\\', '\0']) || !name.to_ascii_lowercase().ends_with(".png") {
        return None;
    }
    let path = folders::inside(base, name)?.canonicalize().ok()?;
    (path.starts_with(base) && path.extension()?.eq_ignore_ascii_case("png") && path.is_file()).then_some(path)
}

fn modified(meta: &fs::Metadata) -> Option<u64> {
    meta.modified().ok()?.duration_since(UNIX_EPOCH).ok()?.as_millis().try_into().ok()
}

// Follow PNG chunk lengths rather than reading the often multi-megabyte IDAT.
// Some older metadata writers appended text after IEND.
fn metadata(mut file: File) -> io::Result<Vec<u8>> {
    let mut header = [0; 8];
    file.read_exact(&mut header)?;
    if header != SIGNATURE {
        return Err(io::ErrorKind::InvalidData.into());
    }
    let mut out = SIGNATURE.to_vec();
    while file.read_exact(&mut header).is_ok() {
        let len = u32::from_be_bytes(header[..4].try_into().unwrap()) as usize + 4;
        if matches!(&header[4..], b"IHDR" | b"iTXt" | b"tEXt" | b"IEND") {
            if out.len() + len + 8 > CHUNK as usize {
                return Err(io::ErrorKind::InvalidData.into());
            }
            out.extend_from_slice(&header);
            let start = out.len();
            out.resize(start + len, 0);
            file.read_exact(&mut out[start..])?;
        } else {
            file.seek(SeekFrom::Current(len as i64))?;
        }
    }
    Ok(out)
}

fn browse(base: &Path, request: &ReadPhotos) -> Answer {
    if !request.relative_path.is_empty() {
        let Some(path) = photo(base, &request.relative_path) else { return missing() };
        let Ok(mut file) = File::open(path) else { return missing() };
        let Ok(info) = file.metadata() else { return missing() };
        let mut signature = [0; 8];
        if modified(&info) != Some(request.modified_ms)
            || request.offset >= info.len()
            || file.read_exact(&mut signature).is_err()
            || signature != SIGNATURE
            || file.seek(SeekFrom::Start(request.offset)).is_err()
        {
            return missing();
        }
        let mut bytes = vec![0; (info.len() - request.offset).min(CHUNK) as usize];
        if file.read_exact(&mut bytes).is_err()
            || file.metadata().ok().as_ref().and_then(modified) != Some(request.modified_ms)
        {
            return missing();
        }
        return Answer::json(json!({"data": STANDARD.encode(bytes), "size": info.len()}));
    }

    let mut dirs = vec![base.to_owned()];
    let mut names = Vec::new();
    while let Some(dir) = dirs.pop() {
        let Ok(entries) = fs::read_dir(dir) else { continue };
        for entry in entries.flatten() {
            let Ok(kind) = entry.file_type() else { continue };
            let path = entry.path();
            if kind.is_dir() {
                if !is_link(&path) {
                    dirs.push(path);
                }
            } else if kind.is_file() && path.extension().is_some_and(|e| e.eq_ignore_ascii_case("png")) {
                let Some(relative) = path.strip_prefix(base).ok().and_then(Path::to_str) else { continue };
                let name = relative.replace(std::path::MAIN_SEPARATOR, "/");
                if name > request.after && name.len() <= 4096 {
                    names.push(name);
                }
            }
        }
    }
    names.sort_unstable();
    let mut files = Vec::new();
    let mut bytes = 0;
    let mut more = false;
    for path in names {
        // Keep the encoded JSON response below the socket's 4 MiB frame limit.
        if files.len() >= 1024 || bytes >= 1024 * 1024 {
            more = true;
            break;
        }
        let Some(full) = photo(base, &path) else { continue };
        let Ok(info) = full.metadata() else { continue };
        let Some(time) = modified(&info) else { continue };
        let mut row = json!({"path":path, "modifiedMs":time, "size":info.len()});
        if request.metadata_only {
            let Ok(data) = File::open(full).and_then(metadata) else { continue };
            let encoded = STANDARD.encode(data);
            bytes += encoded.len();
            row["metadata"] = encoded.into();
        }
        bytes += path.len() * 6 + 128;
        files.push(row);
    }
    Answer::json(json!({"files":files,"more":more}))
}

// Windows junctions may present themselves as directories.
#[cfg(windows)]
fn is_link(path: &Path) -> bool {
    use std::os::windows::fs::MetadataExt;
    !fs::symlink_metadata(path).is_ok_and(|m| m.file_attributes() & 0x400 == 0)
}

#[cfg(not(windows))]
fn is_link(path: &Path) -> bool {
    path.is_symlink()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::png_chunks::chunk;

    #[test]
    fn listing_search_and_versioned_reads_are_confined_to_photos() {
        let temp = tempfile::tempdir().unwrap();
        let base = temp.path().canonicalize().unwrap();
        let bytes = [SIGNATURE.to_vec(), chunk(b"IDAT", &[7; 256]), chunk(b"iTXt", b"Description")].concat();
        fs::write(base.join("shot.PNG"), &bytes).unwrap();
        fs::write(base.join("other.txt"), "ignore").unwrap();
        let answer = browse(&base, &ReadPhotos { metadata_only: true, ..Default::default() });
        let data: serde_json::Value = serde_json::from_str(&answer.json).unwrap();
        let files = data["files"].as_array().unwrap();
        assert_eq!(files.len(), 1);
        assert_eq!(
            STANDARD.decode(files[0]["metadata"].as_str().unwrap()).unwrap(),
            [SIGNATURE.to_vec(), chunk(b"iTXt", b"Description")].concat()
        );
        let mut request = ReadPhotos {
            relative_path: "shot.PNG".into(),
            modified_ms: files[0]["modifiedMs"].as_u64().unwrap(),
            offset: 8,
            ..Default::default()
        };
        let reply: serde_json::Value = serde_json::from_str(&browse(&base, &request).json).unwrap();
        assert_eq!(STANDARD.decode(reply["data"].as_str().unwrap()).unwrap(), &bytes[8..]);
        request.modified_ms += 1;
        assert_eq!(browse(&base, &request), missing());
        for path in ["../shot.PNG", "other.txt", "shot.PNG:stream.png", "/shot.PNG"] {
            assert!(photo(&base, path).is_none());
        }
    }
}
