//! Saving prints, stickers and emoji into the UGC folder (the original's `ImageSaving.cs`
//! SavePrintToFile, SaveStickerToFile, SaveEmojiToFile, CropPrintImage and CropAllPrints). The
//! server downloads the image with the account's session and sends its bytes; this writes them.

use std::path::{Path, PathBuf};

use serde_json::json;

use super::{Answer, blocking, folders};
use crate::config::Config;
use crate::png_chunks;
use crate::proto::{ActionStatus, Capability, CropPrints, MediaKind, SaveMedia};
use crate::screenshot::pngs_under;
use crate::settings::Settings;

pub const CAPABILITIES: [Capability; 1] = [Capability::SaveMedia];

/// Not `.png`, so that a temporary file is never taken for a picture (`pngs_under`).
const TEMP_EXTENSION: &str = "png.vrcxd-tmp";
const INVALID: &str = "\"<>|:*?\\/";

/// MakeValidFileName: no path separators, no characters Windows refuses, no trailing dots.
pub fn valid_file_name(name: &str) -> String {
    let kept: String = name.chars().filter(|c| !(c.is_control() || INVALID.contains(*c))).collect();
    kept.trim_end_matches('.').to_string()
}

fn folder_of(kind: MediaKind) -> Option<&'static str> {
    match kind {
        MediaKind::Print => Some("Prints"),
        MediaKind::Sticker => Some("Stickers"),
        MediaKind::Emoji => Some("Emoji"),
        MediaKind::Unspecified => None,
    }
}

/// Where the file goes: `<ugc>/<Prints|Stickers|Emoji>/<month>/<name>`.
pub fn target(ugc: &Path, media: &SaveMedia) -> Option<PathBuf> {
    let kind = folder_of(media.kind())?;
    let name = valid_file_name(&media.file_name);
    if name.is_empty() {
        return None;
    }
    Some(ugc.join(kind).join(valid_file_name(&media.month_folder)).join(name))
}

/// Writes the file unless it is there already: its path, or None when it existed.
pub fn save(ugc: &Path, media: &SaveMedia) -> std::io::Result<Option<PathBuf>> {
    let path = target(ugc, media).ok_or_else(|| std::io::Error::other("not a print, sticker or emoji file name"))?;
    if path.exists() {
        return Ok(None);
    }
    crate::config::write_atomic(&path, &media.data, TEMP_EXTENSION)?;
    if media.kind() == MediaKind::Print && media.crop {
        // CropPrintImage answering false: the print stays as saved.
        let _ = crop_file(&path);
    }
    Ok(Some(path))
}

/// The iTXt chunks before the image data, whole (length, type, data, CRC).
fn text_chunks(png: &[u8]) -> Vec<&[u8]> {
    png_chunks::chunks(png)
        .take_while(|c| c.end <= png.len() && c.kind != b"IDAT" && c.kind != b"IEND")
        .filter(|c| c.kind == b"iTXt")
        .map(|c| &png[c.start..c.end])
        .collect()
}

/// The chunks put in before the first IDAT.
fn with_chunks(png: &[u8], chunks: &[&[u8]]) -> Vec<u8> {
    let at = png_chunks::chunks(png).find(|c| c.kind == b"IDAT").map_or(png.len(), |c| c.start);
    let mut out = png[..at].to_vec();
    for chunk in chunks {
        out.extend_from_slice(chunk);
    }
    out.extend_from_slice(&png[at..]);
    out
}

/// CropPrint: a 2048x1440 print cut to its 1920x1080 picture at (64, 69), keeping its iTXt
/// chunks. None when it is not a print-sized PNG.
pub fn crop(png: &[u8]) -> Option<Vec<u8>> {
    if !png_chunks::is_png(png) {
        return None;
    }
    let mut decoder = png::Decoder::new(std::io::Cursor::new(png));
    decoder.set_transformations(png::Transformations::EXPAND);
    let mut reader = decoder.read_info().ok()?;
    let mut buf = vec![0; reader.output_buffer_size()?];
    let frame = reader.next_frame(&mut buf).ok()?;
    if frame.width != 2048 || frame.height != 1440 {
        return None;
    }
    let pixel = frame.line_size / frame.width as usize;
    let (x, y, w, h) = (64usize, 69usize, 1920usize, 1080usize);
    let mut cropped = Vec::with_capacity(w * h * pixel);
    for row in y..y + h {
        let start = row * frame.line_size + x * pixel;
        cropped.extend_from_slice(&buf[start..start + w * pixel]);
    }
    let mut out = Vec::new();
    {
        let mut encoder = png::Encoder::new(&mut out, w as u32, h as u32);
        encoder.set_color(frame.color_type);
        encoder.set_depth(frame.bit_depth);
        let mut writer = encoder.write_header().ok()?;
        writer.write_image_data(&cropped).ok()?;
    }
    Some(with_chunks(&out, &text_chunks(png)))
}

/// CropPrintImage: whether the file was a print and is now cropped.
pub fn crop_file(path: &Path) -> std::io::Result<bool> {
    let Some(cropped) = crop(&std::fs::read(path)?) else { return Ok(false) };
    crate::config::write_atomic(path, &cropped, TEMP_EXTENSION)?;
    Ok(true)
}

fn ugc(config: &Config) -> Option<PathBuf> {
    folders::ugc_photos(config, &Settings::current())
}

pub async fn save_media(media: SaveMedia, config: &Config) -> Answer {
    let config = config.clone();
    blocking(move || match ugc(&config) {
        Some(dir) => match save(&dir, &media) {
            Ok(path) => Answer::json(json!({ "path": path.map(|p| p.display().to_string()).unwrap_or_default() })),
            Err(e) => Answer::failed(e.to_string()),
        },
        None => Answer::status(ActionStatus::NotFound, "The UGC folder is not known on this PC"),
    })
    .await
}

/// CropAllPrints: every PNG under the Prints folder; how many were cropped.
pub async fn crop_prints(confirm: CropPrints, config: &Config) -> Answer {
    if !confirm.confirm {
        return Answer::not_confirmed();
    }
    let config = config.clone();
    blocking(move || {
        let Some(dir) = ugc(&config) else { return Answer::json(json!({ "cropped": 0 })) };
        let cropped = pngs_under(&dir.join("Prints")).iter().filter(|p| crop_file(p).unwrap_or(false)).count();
        Answer::json(json!({ "cropped": cropped }))
    })
    .await
}

#[cfg(test)]
mod tests {
    use super::*;

    fn png_of(width: u32, height: u32) -> Vec<u8> {
        let mut out = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut out, width, height);
            encoder.set_color(png::ColorType::Rgb);
            encoder.set_depth(png::BitDepth::Eight);
            let mut writer = encoder.write_header().unwrap();
            let mut data = vec![255u8; (width * height * 3) as usize];
            // A red pixel where the picture starts.
            if width > 64 && height > 69 {
                let start = (69 * width as usize + 64) * 3;
                data[start..start + 3].copy_from_slice(&[255, 0, 0]);
            }
            writer.write_image_data(&data).unwrap();
        }
        out
    }

    // Turning on print cropping failed on a PC that had saved no print: there was no Prints folder.
    #[tokio::test]
    async fn upstream_1135_cropping_all_prints_with_no_prints_folder_crops_none() {
        use crate::platform::tests::in_child;
        let dir = tempfile::tempdir().unwrap();
        let test = concat!(module_path!(), "::upstream_1135_cropping_all_prints_with_no_prints_folder_crops_none");
        // The agent's settings name the UGC folder: not this PC's, whose prints would be cropped.
        let data = dir.path().as_os_str();
        if !in_child(test, &[("LOCALAPPDATA", data), ("XDG_STATE_HOME", data)]) {
            return;
        }
        let (app, photos) = (dir.path().join("VRChat"), dir.path().join("photos"));
        std::fs::create_dir_all(&app).unwrap();
        std::fs::create_dir_all(&photos).unwrap();
        std::fs::write(app.join("config.json"), json!({ "picture_output_folder": photos }).to_string()).unwrap();
        let config = Config { vrchat_log_dir: app.display().to_string(), ..Default::default() };
        assert_eq!(ugc(&config), Some(photos.clone()));

        let answer = crop_prints(CropPrints { confirm: true }, &config).await;

        assert_eq!(answer, Answer::json(json!({ "cropped": 0 })));
        assert!(!photos.join("Prints").exists());
    }

    #[test]
    fn file_names_are_made_valid() {
        assert_eq!(valid_file_name("a/b\\c:d*e?.png"), "abcde.png");
        assert_eq!(valid_file_name("name..."), "name");
        assert_eq!(valid_file_name("2024-11"), "2024-11");
    }

    // A separate UGC location keeps saved prints and stickers out of the screenshot backup.
    #[test]
    fn upstream_1036_1041_custom_ugc_folder_separates_prints_and_stickers() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("custom");
        let settings = Settings { ugc_folder: root.display().to_string(), ..Default::default() };
        let dir = folders::ugc_photos(&Config::default(), &settings).unwrap();
        for (kind, subdir) in [(MediaKind::Print, "Prints"), (MediaKind::Sticker, "Stickers")] {
            let media = SaveMedia {
                kind: kind as i32,
                month_folder: "2026-12".into(),
                file_name: "test.png".into(),
                data: vec![1, 2, 3],
                ..Default::default()
            };
            let path = save(&dir, &media).unwrap().unwrap();
            assert_eq!(path, root.join(subdir).join("2026-12/test.png"));
            assert_eq!(std::fs::read(path).unwrap(), media.data);
        }
    }

    #[test]
    fn saving_writes_once_into_the_kinds_folder() {
        let dir = tempfile::tempdir().unwrap();
        let media = SaveMedia {
            kind: MediaKind::Sticker as i32,
            month_folder: "2024-11".into(),
            file_name: "Me_2024-11-03_inv_x.png".into(),
            data: vec![1, 2, 3],
            ..Default::default()
        };
        let path = save(dir.path(), &media).unwrap().unwrap();
        assert_eq!(path, dir.path().join("Stickers").join("2024-11").join("Me_2024-11-03_inv_x.png"));
        assert_eq!(std::fs::read(&path).unwrap(), vec![1, 2, 3]);
        assert!(save(dir.path(), &media).unwrap().is_none());
    }

    #[test]
    fn a_print_is_cut_to_its_picture_with_its_text_kept() {
        let print = crate::screenshot::with_description(&png_of(2048, 1440), "note").unwrap();
        let cropped = crop(&print).unwrap();
        let mut reader = png::Decoder::new(std::io::Cursor::new(&cropped)).read_info().unwrap();
        let mut buf = vec![0; reader.output_buffer_size().unwrap()];
        let frame = reader.next_frame(&mut buf).unwrap();
        assert_eq!((frame.width, frame.height), (1920, 1080));
        assert_eq!(&buf[..3], &[255, 0, 0]);
        assert_eq!(text_chunks(&cropped).len(), 1);
        // Anything not print-sized is left alone.
        assert!(crop(&png_of(100, 50)).is_none());
    }

    #[test]
    fn a_cut_off_png_keeps_its_chunks_in_order() {
        let png = crate::screenshot::with_description(&png_of(4, 4), "note").unwrap();
        let idat = png.windows(4).position(|w| w == b"IDAT").unwrap() - 4;
        assert_eq!(text_chunks(&png[..idat + 10]).len(), 1, "the image data cut off");
        assert!(text_chunks(&png[..idat - 3]).is_empty(), "the text chunk cut off");
        let cut = &png[..idat + 10];
        assert_eq!(with_chunks(cut, &[b"CHUNK"]), [&cut[..idat], b"CHUNK", &cut[idat..]].concat());
        let head = &png[..idat];
        assert_eq!(with_chunks(head, &[b"CHUNK"]), [head, b"CHUNK"].concat());
        // A chunk after the image data is not the iTXt before it.
        let mut late = png.clone();
        late.truncate(png.len() - 12);
        late.extend_from_slice(text_chunks(&png)[0]);
        late.extend_from_slice(&png[png.len() - 12..]);
        assert_eq!(text_chunks(&late).len(), 1);
    }

    // A print uploaded from the app kept its blank border: it has no metadata, and is cropped like
    // any other.
    #[test]
    fn upstream_1180_a_saved_print_without_metadata_is_cropped_in_place() {
        let dir = tempfile::tempdir().unwrap();
        let media = SaveMedia {
            kind: MediaKind::Print as i32,
            month_folder: "2024-11".into(),
            file_name: "print.png".into(),
            data: png_of(2048, 1440),
            crop: true,
            ..Default::default()
        };
        let path = save(dir.path(), &media).unwrap().unwrap();
        let size = |path: &Path| {
            let reader = png::Decoder::new(std::io::Cursor::new(std::fs::read(path).unwrap())).read_info().unwrap();
            (reader.info().width, reader.info().height)
        };
        assert_eq!(size(&path), (1920, 1080));
        // Cropped once: it is no longer print-sized.
        assert!(!crop_file(&path).unwrap());

        let other = path.with_file_name("small.png");
        std::fs::write(&other, png_of(100, 50)).unwrap();
        assert!(!crop_file(&other).unwrap());
        assert_eq!(std::fs::read(&other).unwrap(), png_of(100, 50));
        std::fs::write(&other, png_of(2048, 1440)).unwrap();
        assert!(crop_file(&other).unwrap());
        assert_eq!(size(&other), (1920, 1080));

        let mut left: Vec<_> =
            std::fs::read_dir(path.parent().unwrap()).unwrap().map(|e| e.unwrap().file_name()).collect();
        left.sort();
        assert_eq!(left, ["print.png", "small.png"], "no temporary file is left beside them");
        assert!(crop_file(&path.with_file_name("missing.png")).is_err());
    }
}
