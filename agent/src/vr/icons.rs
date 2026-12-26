//! The icons Vr.vue draws in the overlays' lines: its lucide icons (ISC licence, lucide.dev) as the
//! SVG they are made of, and the coloured status dots (`i.x-user-status` in vr.css, cut to shape by
//! images/masks/*.svg), and the region flags of VrLocation.vue (cut from images/flags.png).

/// lucide's own drawing size.
const VIEW: f32 = 24.0;
/// `--status-online`, `--status-joinme`, `--status-askme`, `--status-busy` and `--status-offline-alt`.
const ONLINE: &str = "#67c23a";
const JOIN_ME: &str = "#00b8ff";
const ASK_ME: &str = "#ff9500";
const BUSY: &str = "#ff2c2c";
const OTHER: &str = "#808080";
/// `--offx` in flags.css, and the height its 72 by 52 flags have at that width.
pub const FLAG_WIDTH: f32 = 20.0;
pub const FLAG_HEIGHT: f32 = FLAG_WIDTH / 72.0 * 52.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Icon {
    ArrowRight,
    Ban,
    CalendarCheck,
    CalendarPlus,
    Check,
    Circle,
    CircleX,
    Clock,
    Footprints,
    GraduationCap,
    Heart,
    HeartHandshake,
    HeartPlus,
    Info,
    Loader,
    Lock,
    Megaphone,
    MessageSquare,
    Music,
    NotebookPen,
    Pencil,
    Play,
    /// `<Play class="rotate-180">`: someone left.
    PlayBack,
    Send,
    Tag,
    ThumbsDown,
    TriangleAlert,
    TvMinimalPlay,
    Volume,
    VolumeX,
    X,
}

impl Icon {
    fn shapes(self) -> &'static str {
        match self {
            Self::ArrowRight => r#"<path d="M5 12h14"/><path d="m12 5 7 7-7 7"/>"#,
            Self::Ban => r#"<circle cx="12" cy="12" r="10"/><path d="M4.929 4.929 19.07 19.071"/>"#,
            Self::CalendarCheck => {
                r#"<path d="M8 2v3"/><path d="M16 2v3"/><rect x="3" y="3" width="18" height="18" rx="2"/><path d="M3 9h18"/><path d="m9 15 2 2 4-4"/>"#
            }
            Self::CalendarPlus => {
                r#"<path d="M16 18h6"/><path d="M16 2v3"/><path d="M19 15v6"/><path d="M21 11.5V5a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h8.3"/><path d="M3 9h18"/><path d="M8 2v3"/>"#
            }
            Self::Check => r#"<path d="M20 6 9 17l-5-5"/>"#,
            Self::Circle => r#"<circle cx="12" cy="12" r="10"/>"#,
            Self::CircleX => r#"<circle cx="12" cy="12" r="10"/><path d="m15 9-6 6"/><path d="m9 9 6 6"/>"#,
            Self::Clock => r#"<circle cx="12" cy="12" r="10"/><path d="M12 6v6l4 2"/>"#,
            Self::Footprints => {
                r#"<path d="M4 16v-2.38C4 11.5 2.97 10.5 3 8c.03-2.72 1.49-6 4.5-6C9.37 2 10 3.8 10 5.5c0 3.11-2 5.66-2 8.68V16a2 2 0 1 1-4 0Z"/><path d="M20 20v-2.38c0-2.12 1.03-3.12 1-5.62-.03-2.72-1.49-6-4.5-6C14.63 6 14 7.8 14 9.5c0 3.11 2 5.66 2 8.68V20a2 2 0 1 0 4 0Z"/><path d="M16 17h4"/><path d="M4 13h4"/>"#
            }
            Self::GraduationCap => {
                r#"<path d="M21.42 10.922a1 1 0 0 0-.019-1.838L12.83 5.18a2 2 0 0 0-1.66 0L2.6 9.08a1 1 0 0 0 0 1.832l8.57 3.908a2 2 0 0 0 1.66 0z"/><path d="M22 10v6"/><path d="M6 12.5V16a6 3 0 0 0 12 0v-3.5"/>"#
            }
            Self::Heart => {
                r#"<path d="M2 9.5a5.5 5.5 0 0 1 9.591-3.676.56.56 0 0 0 .818 0A5.49 5.49 0 0 1 22 9.5c0 2.29-1.5 4-3 5.5l-5.492 5.313a2 2 0 0 1-3 .019L5 15c-1.5-1.5-3-3.2-3-5.5"/>"#
            }
            Self::HeartHandshake => {
                r#"<path d="M19.414 14.414C21 12.828 22 11.5 22 9.5a5.5 5.5 0 0 0-9.591-3.676.6.6 0 0 1-.818.001A5.5 5.5 0 0 0 2 9.5c0 2.3 1.5 4 3 5.5l5.535 5.362a2 2 0 0 0 2.879.052 2.12 2.12 0 0 0-.004-3 2.124 2.124 0 1 0 3-3 2.124 2.124 0 0 0 3.004 0 2 2 0 0 0 0-2.828l-1.881-1.882a2.41 2.41 0 0 0-3.409 0l-1.71 1.71a2 2 0 0 1-2.828 0 2 2 0 0 1 0-2.828l2.823-2.762"/>"#
            }
            Self::HeartPlus => {
                r#"<path d="m14.479 19.374-.971.939a2 2 0 0 1-3 .019L5 15c-1.5-1.5-3-3.2-3-5.5a5.5 5.5 0 0 1 9.591-3.676.56.56 0 0 0 .818 0A5.49 5.49 0 0 1 22 9.5a5.2 5.2 0 0 1-.219 1.49"/><path d="M15 15h6"/><path d="M18 12v6"/>"#
            }
            Self::Info => r#"<circle cx="12" cy="12" r="10"/><path d="M12 16v-4"/><path d="M12 8h.01"/>"#,
            Self::Loader => r#"<path d="M21 12a9 9 0 1 1-6.219-8.56"/>"#,
            Self::Lock => r#"<rect width="18" height="11" x="3" y="11" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/>"#,
            Self::Megaphone => {
                r#"<path d="M11 6a13 13 0 0 0 8.4-2.8A1 1 0 0 1 21 4v12a1 1 0 0 1-1.6.8A13 13 0 0 0 11 14H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z"/><path d="M6 14a12 12 0 0 0 2.4 7.2 2 2 0 0 0 3.2-2.4A8 8 0 0 1 10 14"/><path d="M8 6v8"/>"#
            }
            Self::MessageSquare => {
                r#"<path d="M22 17a2 2 0 0 1-2 2H6.828a2 2 0 0 0-1.414.586l-2.202 2.202A.71.71 0 0 1 2 21.286V5a2 2 0 0 1 2-2h16a2 2 0 0 1 2 2z"/>"#
            }
            Self::Music => {
                r#"<path d="M21 16V3a1 1 0 0 0-1.28-.96l-10 2.917a1 1 0 0 0-.72.96V19"/><circle cx="18" cy="16" r="3"/><circle cx="6" cy="19" r="3"/>"#
            }
            Self::NotebookPen => {
                r#"<path d="M13.4 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-7.4"/><path d="M2 6h4"/><path d="M2 10h4"/><path d="M2 14h4"/><path d="M2 18h4"/><path d="M21.378 5.626a1 1 0 1 0-3.004-3.004l-5.01 5.012a2 2 0 0 0-.506.854l-.837 2.87a.5.5 0 0 0 .62.62l2.87-.837a2 2 0 0 0 .854-.506z"/>"#
            }
            Self::Pencil => {
                r#"<path d="M21.174 6.812a1 1 0 0 0-3.986-3.987L3.842 16.174a2 2 0 0 0-.5.83l-1.321 4.352a.5.5 0 0 0 .623.622l4.353-1.32a2 2 0 0 0 .83-.497z"/><path d="m15 5 4 4"/>"#
            }
            Self::Play => {
                r#"<path d="M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z"/>"#
            }
            Self::PlayBack => {
                r#"<path transform="rotate(180 12 12)" d="M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z"/>"#
            }
            Self::Send => {
                r#"<path d="M14.536 21.686a.5.5 0 0 0 .937-.024l6.5-19a.496.496 0 0 0-.635-.635l-19 6.5a.5.5 0 0 0-.024.937l7.93 3.18a2 2 0 0 1 1.112 1.11z"/><path d="m21.854 2.147-10.94 10.939"/>"#
            }
            Self::Tag => {
                r#"<path d="M12.586 2.586A2 2 0 0 0 11.172 2H4a2 2 0 0 0-2 2v7.172a2 2 0 0 0 .586 1.414l8.704 8.704a2.426 2.426 0 0 0 3.42 0l6.58-6.58a2.426 2.426 0 0 0 0-3.42z"/><circle cx="7.5" cy="7.5" r=".5"/>"#
            }
            Self::ThumbsDown => {
                r#"<path d="M9 18.12 10 14H4.17a2 2 0 0 1-1.92-2.56l2.33-8A2 2 0 0 1 6.5 2H20a2 2 0 0 1 2 2v8a2 2 0 0 1-2 2h-2.76a2 2 0 0 0-1.79 1.11L12 22a3.13 3.13 0 0 1-3-3.88Z"/><path d="M17 14V2"/>"#
            }
            Self::TriangleAlert => {
                r#"<path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3"/><path d="M12 9v4"/><path d="M12 17h.01"/>"#
            }
            Self::TvMinimalPlay => {
                r#"<path d="M15.033 9.44a.647.647 0 0 1 0 1.12l-4.065 2.352a.645.645 0 0 1-.968-.56V7.648a.645.645 0 0 1 .967-.56z"/><path d="M7 21h10"/><rect x="2" y="3" width="20" height="14" rx="2"/>"#
            }
            Self::Volume => {
                r#"<path d="M11 4.702a.705.705 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.705.705 0 0 0 11 19.298z"/><path d="M16 9a5 5 0 0 1 0 6"/><path d="M19.364 18.364a9 9 0 0 0 0-12.728"/>"#
            }
            Self::VolumeX => {
                r#"<path d="M11 4.702a.7.7 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.7.7 0 0 0 11 19.298z"/><path d="m16.5 14.5 5-5"/><path d="m16.5 9.5 5 5"/>"#
            }
            Self::X => r#"<path d="M18 6 6 18"/><path d="m6 6 12 12"/>"#,
        }
    }

    /// The icon as a `size` pixel square with its top left corner at `x`, `y`. The original's
    /// loader spins; this one stands still, so the texture is not redrawn just to turn it.
    pub fn svg(self, x: f32, y: f32, size: f32, colour: &str) -> String {
        format!(
            r#"<g transform="translate({x} {y}) scale({})" fill="none" stroke="{colour}" stroke-width="2" stroke-linecap="round" stroke-linejoin="round">{}</g>"#,
            size / VIEW,
            self.shapes()
        )
    }
}

/// The colour of an avatar's release status, as Vr.vue's hud-feed writes it: a public one in the
/// online colour, any other in the ask me one.
pub fn release_colour(release_status: &str) -> &'static str {
    if release_status == "public" { ONLINE } else { ASK_ME }
}

/// An instance region's flag with its top left corner at `x`, `y`. A region without a flag of its
/// own gets the question mark flags.css falls back to.
pub fn flag(region: &str, x: f32, y: f32) -> String {
    let png = match region {
        "us" | "usw" => include_bytes!("../../assets/vr/region_us.png").as_slice(),
        "use" => include_bytes!("../../assets/vr/region_use.png"),
        "eu" => include_bytes!("../../assets/vr/region_eu.png"),
        "jp" => include_bytes!("../../assets/vr/region_jp.png"),
        _ => include_bytes!("../../assets/vr/region_unknown.png"),
    };
    format!(
        r#"<image x="{x}" y="{y}" width="{FLAG_WIDTH}" height="{FLAG_HEIGHT}" href="data:image/png;base64,{}"/>"#,
        crate::actions::notify::base64(png)
    )
}

/// A VRChat status as Vr.vue's statusClass shows it: "active" is a green disc, and the others have
/// a shape as well as a colour. A status it does not know is the grey disc.
pub fn status_dot(status: &str, x: f32, y: f32, size: f32) -> String {
    // The masks are 512 units wide and cut out of the disc `border-radius: 50%` makes.
    let (colour, mask) = match status {
        "active" => (ONLINE, "M0,0h512v512H0z"),
        "join me" => (
            JOIN_ME,
            "M0,512h512V0H0V512z M83.7,290.7l140.2-179c5.3-6.6,11.9-12.1,19.8-14.3c5-1.9,10.9-1.8,16.1-1.8c11,0,21.5,4.4,28.2,12.8l138.1,183.9c12,15,7.6,36.9-9.9,49.1c-5.9,4.1-12.4,6.5-19,7.5c-3.4,0.8-7,1.2-10.7,1.2h-77.4l-109.4,0h-80.7c-2.9,0-5.6-0.3-8.3-0.7c-6.8-0.7-13.4-3-19.3-7.1C74.1,330,70.6,307,83.7,290.7z",
        ),
        "ask me" => (ASK_ME, "M0,0v238.8c103.3-41.5,200.8-38.3,257.6,18.5c56.3,56.3,59.9,152.5,19.6,254.7H512V0H0z"),
        "busy" => (
            BUSY,
            "M0,0v512h512V0H0z M456,271.76c0,22.71-18,41.13-40.2,41.13H96.2c-22.2,0-40.2-18.41-40.2-41.13v-31.53c0-22.71,18-41.13,40.2-41.13h319.6c22.2,0,40.2,18.41,40.2,41.13V271.76z",
        ),
        _ => (OTHER, "M0,0h512v512H0z"),
    };
    format!(
        r##"<g transform="translate({x} {y}) scale({})"><clipPath id="disc"><circle cx="256" cy="256" r="256"/></clipPath><path clip-path="url(#disc)" fill="{colour}" fill-rule="evenodd" d="{mask}"/></g>"##,
        size / 512.0
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::vr::svg::render;

    fn draw(shape: &str) -> Vec<[u8; 4]> {
        let svg = format!(r#"<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64">{shape}</svg>"#);
        render(&svg, 64, 64).expect("renders").as_chunks::<4>().0.to_vec()
    }

    #[test]
    fn upstream_50_each_status_has_the_originals_colour_and_shape() {
        let at = |status: &str, x: usize, y: usize| draw(&status_dot(status, 0.0, 0.0, 64.0))[y * 64 + x];
        assert_eq!(at("active", 32, 32), [0x67, 0xc2, 0x3a, 255]);
        assert_eq!(at("active", 1, 1)[3], 0, "a disc, not a square");
        // join me has a triangle cut out of its middle, busy a bar, and ask me its lower left.
        assert_eq!(at("join me", 32, 30)[3], 0);
        assert_eq!(at("join me", 32, 55), [0x00, 0xb8, 0xff, 255]);
        assert_eq!(at("busy", 32, 32)[3], 0);
        assert_eq!(at("busy", 32, 12), [0xff, 0x2c, 0x2c, 255]);
        assert_eq!(at("ask me", 18, 46)[3], 0);
        assert_eq!(at("ask me", 45, 18), [0xff, 0x95, 0x00, 255]);
        assert_eq!(at("offline", 32, 32), [0x80, 0x80, 0x80, 255]);
    }

    #[test]
    fn each_region_has_its_own_flag_and_an_unknown_one_a_question_mark() {
        let drawn = |region: &str| draw(&flag(region, 10.0, 10.0));
        let flags = ["us", "use", "eu", "jp", "mars"].map(drawn);
        for (i, pixels) in flags.iter().enumerate() {
            assert!(pixels[17 * 64 + 20][3] == 255, "flag {i} draws");
            assert!(pixels[17 * 64 + 32][3] == 0 && pixels[27 * 64 + 20][3] == 0, "flag {i} keeps its size");
            assert!(!flags[..i].contains(pixels), "flag {i} looks like another");
        }
        assert!(drawn("usw") == flags[0]);
    }

    #[test]
    fn every_icon_draws_inside_its_square() {
        use Icon::*;
        let all = [
            ArrowRight,
            Ban,
            CalendarCheck,
            CalendarPlus,
            Check,
            Circle,
            CircleX,
            Clock,
            Footprints,
            GraduationCap,
            Heart,
            HeartHandshake,
            HeartPlus,
            Info,
            Loader,
            Lock,
            Megaphone,
            MessageSquare,
            Music,
            NotebookPen,
            Pencil,
            Play,
            PlayBack,
            Send,
            Tag,
            ThumbsDown,
            TriangleAlert,
            TvMinimalPlay,
            Volume,
            VolumeX,
            X,
        ];
        let mut drawn: Vec<Vec<[u8; 4]>> = Vec::new();
        for icon in all {
            let pixels = draw(&icon.svg(20.0, 20.0, 24.0, "#a1a1aa"));
            assert!(pixels.contains(&[0xa1, 0xa1, 0xaa, 255]), "{icon:?} draws nothing");
            for (i, p) in pixels.iter().enumerate() {
                let (x, y) = (i % 64, i / 64);
                assert!(p[3] == 0 || ((20..44).contains(&x) && (20..44).contains(&y)), "{icon:?} at {x},{y}");
            }
            assert!(!drawn.contains(&pixels), "{icon:?} looks like another icon");
            drawn.push(pixels);
        }
    }
}
