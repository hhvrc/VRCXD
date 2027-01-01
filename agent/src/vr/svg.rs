//! What the HMD and wrist overlays share in drawing, as the original drew both halves from one
//! page (vr.html): the font stack, the name colours, escaping, and rasterising the SVG with resvg
//! for `SetOverlayRaw`.

use std::sync::{Arc, OnceLock};

/// The font stack both overlays draw with.
pub const FONTS: &str =
    "Segoe UI, Noto Sans, Noto Sans CJK JP, Microsoft YaHei, Segoe UI Emoji, Noto Color Emoji, sans-serif";

const NAME: &str = "#d4d4d8";
const NAME_FRIEND: &str = "#fafafa";
const NAME_FAVORITE: &str = "#fbbf24";

/// Text made safe for XML, in an element or an attribute: the SVG the overlays are drawn from,
/// and the desktop toast.
pub fn escape(text: &str) -> String {
    text.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;").replace('"', "&quot;").replace('\'', "&apos;")
}

/// `text-overflow: ellipsis` on one line, by characters.
pub fn ellipsis(text: &str, max: usize) -> String {
    if text.chars().count() <= max {
        return text.to_owned();
    }
    let mut cut: String = text.chars().take(max.saturating_sub(1)).collect();
    cut.push('…');
    cut
}

/// A colour safe to put in an attribute: #rgb, #rrggbb or #rrggbbaa.
pub fn is_colour(colour: &str) -> bool {
    colour
        .strip_prefix('#')
        .is_some_and(|hex| matches!(hex.len(), 3 | 4 | 6 | 8) && hex.chars().all(|c| c.is_ascii_hexdigit()))
}

/// A player name's colour: a custom tag's colour wins, as the original's inline style did, then
/// favorites, then friends.
pub fn name_colour(colour: &str, favorite: bool, friend: bool) -> &str {
    if is_colour(colour) {
        colour
    } else if favorite {
        NAME_FAVORITE
    } else if friend {
        NAME_FRIEND
    } else {
        NAME
    }
}

fn options() -> &'static resvg::usvg::Options<'static> {
    static OPTIONS: OnceLock<resvg::usvg::Options<'static>> = OnceLock::new();
    OPTIONS.get_or_init(|| {
        let mut db = resvg::usvg::fontdb::Database::new();
        db.load_system_fonts();
        resvg::usvg::Options { fontdb: Arc::new(db), ..resvg::usvg::Options::default() }
    })
}

/// How wide a line of text comes out in the overlays' fonts, for what is drawn after it on the
/// same line: SVG has no inline layout. An estimate where the PC has no font to measure with.
pub fn text_width(text: &str, size: f32, weight: u32) -> f32 {
    let svg = format!(
        r#"<svg xmlns="http://www.w3.org/2000/svg"><text font-family="{FONTS}" font-size="{size}" font-weight="{weight}">{}</text></svg>"#,
        escape(text)
    );
    let measured = resvg::usvg::Tree::from_str(&svg, options()).map_or(0.0, |tree| tree.root().bounding_box().width());
    if measured > 0.0 { measured } else { text.chars().count() as f32 * size * 0.55 }
}

/// The SVG as straight RGBA for `SetOverlayRaw`; None when it does not parse.
pub fn render(svg: &str, width: u32, height: u32) -> Option<Vec<u8>> {
    let tree = resvg::usvg::Tree::from_str(svg, options()).ok()?;
    let mut pixmap = resvg::tiny_skia::Pixmap::new(width, height)?;
    resvg::render(&tree, resvg::tiny_skia::Transform::default(), &mut pixmap.as_mut());
    let mut rgba = pixmap.take();
    // tiny-skia keeps premultiplied alpha.
    for px in rgba.as_chunks_mut::<4>().0 {
        let a = px[3] as u32;
        if a != 0 && a != 255 {
            for c in &mut px[..3] {
                *c = ((*c as u32 * 255 + a / 2) / a).min(255) as u8;
            }
        }
    }
    Some(rgba)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn names_take_the_tag_colour_then_favorite_then_friend() {
        assert!(is_colour("#abc") && is_colour("#ff00aa80") && !is_colour("red\" onload=\"x") && !is_colour(""));
        assert_eq!(name_colour("#ff00aa", true, true), "#ff00aa");
        assert_eq!(name_colour("red", true, true), NAME_FAVORITE, "not a colour that is safe in an attribute");
        assert_eq!(name_colour("", false, true), NAME_FRIEND);
        assert_eq!(name_colour("", false, false), NAME);
    }

    #[test]
    fn text_is_escaped_and_cut_with_an_ellipsis() {
        assert_eq!(escape(r#"<a & "b">"#), "&lt;a &amp; &quot;b&quot;&gt;");
        assert_eq!(escape("it's"), "it&apos;s");
        assert_eq!(ellipsis("abcdef", 6), "abcdef");
        assert_eq!(ellipsis("abcdefg", 6), "abcde…");
    }
}
