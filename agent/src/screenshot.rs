//! `ProcessScreenshot`: the original's `AddScreenshotMetadata` (`Dotnet/AppApi/Cef/Screenshot.cs`,
//! `PNGFile`, `PNGHelper`). Renames the picture with the world id when asked, writes the VRCX
//! metadata JSON as a `Description` iTXt chunk byte for byte as the original did, and copies the
//! picture to the clipboard when asked.

use std::path::{Path, PathBuf};
use std::time::Duration;

use tracing::{info, warn};

use crate::config::Config;
use crate::png_chunks;
use crate::proto::ProcessScreenshot;

/// The original's own loop: ten tries, a second apart, while VRChat still holds the file.
const MAX_ATTEMPTS: u32 = 10;
const RETRY_DELAY: Duration = Duration::from_secs(1);

/// Only VRChat's own screenshots are touched.
fn is_vrchat_screenshot(path: &Path) -> bool {
    path.is_file()
        && path.extension().is_some_and(|e| e.eq_ignore_ascii_case("png"))
        && path.file_stem().and_then(|s| s.to_str()).is_some_and(|s| s.starts_with("VRChat_"))
}

/// The `drive_c` of the Wine prefix VRChat runs in.
fn drive_c(config: &Config) -> Option<PathBuf> {
    crate::game::wine_prefixes(config).into_iter().map(|p| p.join("drive_c")).find(|p| p.is_dir())
}

/// Where a path VRChat logged is on this PC when VRChat runs under Proton. It logs the Windows path
/// it sees (`C:\users\steamuser\Pictures\VRChat\...`): `C:` is the prefix's `drive_c` and `Z:` the
/// Linux root, as Wine sets a prefix up. Anything else is taken as it is.
fn proton_path(logged: &str, drive_c: Option<&Path>) -> PathBuf {
    let rest = match logged.as_bytes() {
        [_, b':', b'\\' | b'/', ..] => logged[3..].replace('\\', "/"),
        _ => return logged.into(),
    };
    match (logged.as_bytes()[0].to_ascii_lowercase(), drive_c) {
        (b'c', Some(drive_c)) => drive_c.join(rest),
        (b'z', _) => Path::new("/").join(rest),
        _ => logged.into(),
    }
}

pub async fn process(action: ProcessScreenshot, config: &Config) {
    let path =
        if cfg!(windows) { PathBuf::from(&action.path) } else { proton_path(&action.path, drive_c(config).as_deref()) };
    if !is_vrchat_screenshot(&path) {
        warn!("screenshot action for an unexpected path, skipping: {}", action.path);
        return;
    }
    let mut attempts = MAX_ATTEMPTS;
    while !crate::platform::is_file_unlocked(&path) {
        attempts -= 1;
        if attempts == 0 {
            warn!("screenshot still locked after retries, giving up: {}", path.display());
            return;
        }
        tokio::time::sleep(RETRY_DELAY).await;
    }
    let result = tokio::task::spawn_blocking(move || apply(&path, &action)).await;
    if let Err(e) = result {
        warn!("screenshot processing failed: {e}");
    }
}

fn apply(path: &Path, action: &ProcessScreenshot) {
    let mut path = path.to_owned();
    if action.append_world_id && !action.world_id.is_empty() {
        let stem = path.file_stem().unwrap_or_default().to_string_lossy();
        let ext = path.extension().unwrap_or_default().to_string_lossy();
        let renamed = path.with_file_name(format!("{stem}_{}.{ext}", action.world_id));
        match std::fs::rename(&path, &renamed) {
            Ok(()) => path = renamed,
            Err(e) => warn!("failed to rename screenshot {} to {}: {e}", path.display(), renamed.display()),
        }
    }
    if !action.metadata_json.is_empty() {
        match std::fs::read(&path)
            .map_err(|e| e.to_string())
            .and_then(|bytes| with_description(&bytes, &action.metadata_json).ok_or_else(|| "not a PNG".to_owned()))
        {
            Ok(bytes) => match std::fs::write(&path, bytes) {
                Ok(()) => info!("wrote screenshot metadata {}", path.display()),
                Err(e) => warn!("failed to write screenshot metadata {}: {e}", path.display()),
            },
            Err(e) => warn!("failed to write screenshot metadata {}: {e}", path.display()),
        }
    }
    if action.copy_to_clipboard {
        match copy_to_clipboard(&path) {
            Ok(()) => info!("copied screenshot to the clipboard {}", path.display()),
            Err(e) => warn!("failed to copy screenshot to the clipboard {}: {e}", path.display()),
        }
    }
}

/// The PNG with an iTXt chunk holding keyword `Description` and `text` (no compression, no language
/// tag or translated keyword) inserted before the first IDAT or IEND chunk, where the original's
/// `PNGFile.ReadChunks` stops. `None` when it is not a PNG.
pub fn with_description(png: &[u8], text: &str) -> Option<Vec<u8>> {
    if !png_chunks::is_png(png) {
        return None;
    }
    let insert_at =
        png_chunks::chunks(png).find(|c| c.kind == b"IDAT" || c.kind == b"IEND").map_or(png.len(), |c| c.start);
    let mut data = b"Description".to_vec();
    // Keyword separator, compression flag, compression method, empty language tag and its
    // separator, empty translated keyword and its separator.
    data.extend_from_slice(&[0, 0, 0, 0, 0]);
    data.extend_from_slice(text.as_bytes());

    let chunk = png_chunks::chunk(b"iTXt", &data);
    Some([&png[..insert_at], &chunk, &png[insert_at..]].concat())
}

/// The PNG without its first iTXt chunk with this keyword (the original's `PNGHelper.DeleteTextChunk`,
/// which looks only at the chunks before the image data). `None` when it is not a PNG or has none.
pub fn without_text_chunk(png: &[u8], keyword: &str) -> Option<Vec<u8>> {
    if !png_chunks::is_png(png) {
        return None;
    }
    for chunk in png_chunks::chunks(png) {
        if chunk.end > png.len() || chunk.kind == b"IDAT" || chunk.kind == b"IEND" {
            return None;
        }
        let data = &png[chunk.start + 8..chunk.end - 4];
        if chunk.kind == b"iTXt" && data.split(|&b| b == 0).next() == Some(keyword.as_bytes()) {
            return Some([&png[..chunk.start], &png[chunk.end..]].concat());
        }
    }
    None
}

/// DeleteTextMetadata(path, true): the VRChat XMP chunk and VRCX's Description chunk. Whether the
/// file changed.
pub fn delete_metadata(path: &Path) -> std::io::Result<bool> {
    let original = std::fs::read(path)?;
    let mut png = original.clone();
    for keyword in ["XML:com.adobe.xmp", "Description"] {
        if let Some(stripped) = without_text_chunk(&png, keyword) {
            png = stripped;
        }
    }
    if png == original {
        return Ok(false);
    }
    crate::config::write_atomic(path, &png, "png.vrcxd-tmp")?;
    Ok(true)
}

/// Every .png under `dir`, at any depth.
pub fn pngs_under(dir: &Path) -> Vec<std::path::PathBuf> {
    let mut found = Vec::new();
    let mut pending = vec![dir.to_path_buf()];
    while let Some(next) = pending.pop() {
        let Ok(entries) = std::fs::read_dir(&next) else { continue };
        for entry in entries.filter_map(Result::ok) {
            let path = entry.path();
            match entry.file_type() {
                Ok(t) if t.is_dir() => pending.push(path),
                Ok(t) if t.is_file() && path.extension().is_some_and(|e| e == "png") => found.push(path),
                _ => {}
            }
        }
    }
    found
}

fn copy_to_clipboard(path: &Path) -> Result<(), String> {
    let decoder = png::Decoder::new(std::io::BufReader::new(std::fs::File::open(path).map_err(|e| e.to_string())?));
    let mut decoder = decoder;
    decoder.set_transformations(png::Transformations::normalize_to_color8() | png::Transformations::ALPHA);
    let mut reader = decoder.read_info().map_err(|e| e.to_string())?;
    let mut pixels = vec![0; reader.output_buffer_size().ok_or("picture too large")?];
    let frame = reader.next_frame(&mut pixels).map_err(|e| e.to_string())?;
    pixels.truncate(frame.buffer_size());
    let rgba = match frame.color_type {
        png::ColorType::Rgba => pixels,
        png::ColorType::GrayscaleAlpha => pixels.as_chunks::<2>().0.iter().flat_map(|&[g, a]| [g, g, g, a]).collect(),
        other => return Err(format!("unexpected colour type {other:?}")),
    };
    let image = arboard::ImageData { width: frame.width as usize, height: frame.height as usize, bytes: rgba.into() };
    arboard::Clipboard::new().and_then(|mut c| c.set_image(image)).map_err(|e| e.to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A 1x1 PNG: signature, IHDR, IDAT, IEND.
    fn tiny_png() -> Vec<u8> {
        let mut out = Vec::new();
        let mut encoder = png::Encoder::new(&mut out, 1, 1);
        encoder.set_color(png::ColorType::Rgba);
        encoder.write_header().unwrap().write_image_data(&[1, 2, 3, 4]).unwrap();
        out
    }

    #[test]
    fn the_chunk_goes_before_the_image_data_and_reads_back() {
        let png = tiny_png();
        let out = with_description(&png, r#"{"application":"VRCX"}"#).unwrap();
        // Signature (8) + IHDR (8 + 13 + 4): the iTXt chunk comes right after.
        assert_eq!(&out[33 + 4..33 + 8], b"iTXt");
        let decoder = png::Decoder::new(std::io::Cursor::new(&out));
        let reader = decoder.read_info().unwrap();
        let text = &reader.info().utf8_text[0];
        assert_eq!(text.keyword, "Description");
        assert_eq!(text.get_text().unwrap(), r#"{"application":"VRCX"}"#);
    }

    #[test]
    fn deleting_metadata_takes_out_the_chunks_it_names() {
        let png = tiny_png();
        let tagged = with_description(&png, "{\"application\":\"VRCX\"}").unwrap();
        assert_eq!(without_text_chunk(&tagged, "Description").unwrap(), png);
        assert!(without_text_chunk(&tagged, "XML:com.adobe.xmp").is_none());
        assert!(without_text_chunk(&png, "Description").is_none());
        assert!(without_text_chunk(b"not a png", "Description").is_none());

        let dir = tempfile::tempdir().unwrap();
        std::fs::create_dir_all(dir.path().join("2025-01")).unwrap();
        let file = dir.path().join("2025-01").join("VRChat_a.png");
        std::fs::write(&file, &tagged).unwrap();
        assert_eq!(pngs_under(dir.path()), vec![file.clone()]);
        assert!(delete_metadata(&file).unwrap());
        assert_eq!(std::fs::read(&file).unwrap(), png);
        assert_eq!(std::fs::read_dir(dir.path().join("2025-01")).unwrap().count(), 1, "no temporary file is left");
        assert!(!delete_metadata(&file).unwrap());
    }

    #[test]
    fn a_cut_off_png_is_read_as_far_as_it_goes() {
        let png = tiny_png();
        let idat = png.windows(4).position(|w| w == b"IDAT").unwrap() - 4;
        // The image data's header is there, its data cut off: the chunk still goes before it.
        let cut = &png[..idat + 10];
        let out = with_description(cut, "x").unwrap();
        assert_eq!(&out[idat + 4..idat + 8], b"iTXt");
        assert_eq!(&out[out.len() - 10..], &cut[idat..]);
        // No image data at all: it goes at the end.
        assert_eq!(&with_description(&png[..idat], "x").unwrap()[idat + 4..idat + 8], b"iTXt");
        // A text chunk cut off is not taken out.
        let tagged = with_description(&png, "x").unwrap();
        assert!(without_text_chunk(&tagged[..idat + 10], "Description").is_none());
        assert!(without_text_chunk(&tagged[..idat + 29], "Description").is_some());
    }

    #[test]
    fn not_a_png_is_left_alone() {
        assert!(with_description(b"GIF89a", "x").is_none());
    }

    #[test]
    fn only_vrchat_screenshots_are_touched() {
        let dir = tempfile::tempdir().unwrap();
        let ours = dir.path().join("VRChat_2025-01-01_00-00-00.000_1920x1080.png");
        let other = dir.path().join("holiday.png");
        std::fs::write(&ours, tiny_png()).unwrap();
        std::fs::write(&other, tiny_png()).unwrap();
        assert!(is_vrchat_screenshot(&ours));
        assert!(!is_vrchat_screenshot(&other));
        assert!(!is_vrchat_screenshot(&dir.path().join("VRChat_missing.png")));
    }

    #[test]
    fn a_windows_path_from_proton_is_found_in_the_prefix() {
        let dir = tempfile::tempdir().unwrap();
        let logs = dir.path().join("pfx/drive_c/users/steamuser/AppData/LocalLow/VRChat/VRChat");
        let pictures = dir.path().join("pfx/drive_c/users/steamuser/Pictures/VRChat/2025-01");
        std::fs::create_dir_all(&logs).unwrap();
        std::fs::create_dir_all(&pictures).unwrap();
        std::fs::write(pictures.join("VRChat_a.png"), tiny_png()).unwrap();

        let config = Config { vrchat_log_dir: logs.to_string_lossy().into(), ..Default::default() };
        let drive_c = drive_c(&config).unwrap();
        assert_eq!(drive_c, dir.path().join("pfx/drive_c"));
        let found = proton_path(r"C:\users\steamuser\Pictures\VRChat\2025-01\VRChat_a.png", Some(&drive_c));
        assert!(is_vrchat_screenshot(&found), "{}", found.display());
        assert_eq!(found, pictures.join("VRChat_a.png"));

        // Z: is the Linux root, and a path that is no drive path, or on a drive the prefix does not
        // say where to find, stays as it was logged.
        assert_eq!(proton_path(r"Z:\home\me\Pictures\VRChat_a.png", None), Path::new("/home/me/Pictures/VRChat_a.png"));
        assert_eq!(proton_path("/home/me/VRChat_a.png", Some(&drive_c)), Path::new("/home/me/VRChat_a.png"));
        assert_eq!(proton_path(r"D:\shots\VRChat_a.png", Some(&drive_c)), Path::new(r"D:\shots\VRChat_a.png"));
        assert_eq!(proton_path(r"C:\shots\VRChat_a.png", None), Path::new(r"C:\shots\VRChat_a.png"));
    }

    /// Nothing of the agent's still has the file open.
    fn assert_released(path: &Path) {
        #[cfg(windows)]
        {
            // A virus scanner may look at a file just written; a handle left open stays open.
            let released = (0..40).any(|_| {
                let unlocked = crate::platform::is_file_unlocked(path);
                if !unlocked {
                    std::thread::sleep(Duration::from_millis(50));
                }
                unlocked
            });
            assert!(released, "{} is still open", path.display());
        }
        #[cfg(target_os = "linux")]
        {
            let held = std::fs::read_dir("/proc/self/fd")
                .unwrap()
                .filter_map(Result::ok)
                .any(|fd| std::fs::read_link(fd.path()).is_ok_and(|target| target == path));
            assert!(!held, "{} is still open", path.display());
        }
    }

    // Users could not delete a screenshot: it stayed "in use" after its metadata was written.
    #[tokio::test]
    async fn upstream_1798_a_processed_screenshot_is_not_held_open() {
        let dir = tempfile::tempdir().unwrap();
        let shot = dir.path().canonicalize().unwrap().join("VRChat_a.png");
        // Windows' canonical form is a `\\?\` path, which the plain one stands for.
        let shot = if cfg!(windows) { dir.path().join("VRChat_a.png") } else { shot };
        std::fs::write(&shot, tiny_png()).unwrap();
        let action = ProcessScreenshot {
            path: shot.to_string_lossy().into(),
            metadata_json: "{}".into(),
            append_world_id: true,
            world_id: "wrld_x".into(),
            copy_to_clipboard: false,
        };
        process(action, &Config::default()).await;
        let renamed = shot.with_file_name("VRChat_a_wrld_x.png");
        assert!(std::fs::read(&renamed).unwrap().windows(4).any(|w| w == b"iTXt"));
        assert_released(&renamed);

        assert!(delete_metadata(&renamed).unwrap());
        assert_released(&renamed);
        std::fs::remove_file(&renamed).unwrap();
        assert!(!renamed.exists());
    }

    // Users could not tell afterwards which world a picture was taken in: the line VRChat logs for
    // it gives the file, which gets the world's id in its name and in its metadata.
    #[tokio::test]
    async fn upstream_483_a_logged_screenshot_gets_the_world_it_was_taken_in() {
        let dir = tempfile::tempdir().unwrap();
        let shot = dir.path().join("VRChat_2023-01-01_12-00-00.000_1920x1080.png");
        std::fs::write(&shot, tiny_png()).unwrap();
        let line = format!("2023.01.01 12:00:00 Log        -  [VRC Camera] Took screenshot to: {}", shot.display());
        let mut context = crate::log_parser::LogContext::default();
        let (_, entry) =
            crate::log_parser::parse_line(&mut context, &line, chrono::DateTime::UNIX_EPOCH, chrono::Utc::now())
                .expect("a screenshot entry");
        let crate::proto::log_entry::Entry::Screenshot(logged) = entry else { panic!("{entry:?}") };
        // What the server answers that line with while the account is in wrld_x.
        let action = ProcessScreenshot {
            path: logged.text,
            metadata_json: r#"{"application":"VRCX","world":{"id":"wrld_x"}}"#.into(),
            append_world_id: true,
            world_id: "wrld_x".into(),
            copy_to_clipboard: false,
        };

        process(action, &Config::default()).await;

        let renamed = dir.path().join("VRChat_2023-01-01_12-00-00.000_1920x1080_wrld_x.png");
        let written = std::fs::read(renamed).unwrap();
        let reader = png::Decoder::new(std::io::Cursor::new(&written)).read_info().unwrap();
        let text = &reader.info().utf8_text[0];
        assert_eq!(text.keyword, "Description");
        assert!(text.get_text().unwrap().contains("wrld_x"));
    }

    // VRChat began writing its own metadata into pictures, and they stopped getting VRCX's.
    #[test]
    fn upstream_1317_1311_a_picture_with_vrchats_own_metadata_gets_vrcxs_too() {
        let plain = tiny_png();
        let xmp = png_chunks::chunk(b"iTXt", b"XML:com.adobe.xmp\0\0\0\0\0<x:xmpmeta/>");
        // Signature and IHDR, then VRChat's chunk, then the image.
        let from_vrchat = [&plain[..33], &xmp, &plain[33..]].concat();
        let dir = tempfile::tempdir().unwrap();
        let shot = dir.path().join("VRChat_a.png");
        std::fs::write(&shot, &from_vrchat).unwrap();
        let action = ProcessScreenshot {
            path: shot.to_string_lossy().into(),
            metadata_json: r#"{"application":"VRCX"}"#.into(),
            ..Default::default()
        };
        apply(&shot, &action);

        let written = std::fs::read(&shot).unwrap();
        let reader = png::Decoder::new(std::io::Cursor::new(&written)).read_info().unwrap();
        let texts: Vec<_> =
            reader.info().utf8_text.iter().map(|t| (t.keyword.clone(), t.get_text().unwrap())).collect();
        assert_eq!(
            texts,
            [
                ("XML:com.adobe.xmp".to_owned(), "<x:xmpmeta/>".to_owned()),
                ("Description".to_owned(), r#"{"application":"VRCX"}"#.to_owned()),
            ]
        );
        // VRCX's chunk is found behind VRChat's, and taking both out leaves the picture.
        assert_eq!(without_text_chunk(&written, "Description"), Some(from_vrchat));
        assert!(delete_metadata(&shot).unwrap());
        assert_eq!(std::fs::read(&shot).unwrap(), plain);
    }

    #[test]
    fn the_world_id_is_appended_and_metadata_written() {
        let dir = tempfile::tempdir().unwrap();
        let shot = dir.path().join("VRChat_2025-01-01.png");
        std::fs::write(&shot, tiny_png()).unwrap();
        let action = ProcessScreenshot {
            path: shot.to_string_lossy().into(),
            metadata_json: "{}".into(),
            append_world_id: true,
            world_id: "wrld_x".into(),
            copy_to_clipboard: false,
        };
        apply(&shot, &action);
        let renamed = dir.path().join("VRChat_2025-01-01_wrld_x.png");
        assert!(renamed.is_file() && !shot.exists());
        assert!(std::fs::read(&renamed).unwrap().windows(4).any(|w| w == b"iTXt"));
    }

    // On Linux no picture got its metadata or new name: VRChat logs the Windows path it sees.
    #[cfg(target_os = "linux")]
    #[tokio::test]
    async fn upstream_1037_a_picture_logged_under_proton_is_renamed_and_tagged() {
        let dir = tempfile::tempdir().unwrap();
        let logs = dir.path().join("pfx/drive_c/users/steamuser/AppData/LocalLow/VRChat/VRChat");
        let pictures = dir.path().join("pfx/drive_c/users/steamuser/Pictures/VRChat");
        std::fs::create_dir_all(&logs).unwrap();
        std::fs::create_dir_all(&pictures).unwrap();
        std::fs::write(pictures.join("VRChat_a.png"), tiny_png()).unwrap();
        let config = Config { vrchat_log_dir: logs.to_string_lossy().into(), ..Default::default() };
        let action = ProcessScreenshot {
            path: r"C:\users\steamuser\Pictures\VRChat\VRChat_a.png".into(),
            metadata_json: r#"{"application":"VRCX"}"#.into(),
            append_world_id: true,
            world_id: "wrld_x".into(),
            copy_to_clipboard: false,
        };

        process(action, &config).await;

        let written = std::fs::read(pictures.join("VRChat_a_wrld_x.png")).unwrap();
        assert_eq!(without_text_chunk(&written, "Description"), Some(tiny_png()));
    }
}
