//! Walking a PNG's chunks, as the original's `PNGFile.ReadChunks` (`Dotnet/ScreenshotMetadata/PNGFile.cs`)
//! does. The screenshot metadata and the print cropping each stop at a different chunk, so this
//! only walks and makes chunks; where to stop stays with them.

pub const SIGNATURE: [u8; 8] = [0x89, b'P', b'N', b'G', b'\r', b'\n', 0x1a, b'\n'];

pub fn is_png(bytes: &[u8]) -> bool {
    bytes.starts_with(&SIGNATURE)
}

/// One chunk: where it starts and ends in the file (length, type, data and CRC) and its type.
/// `end` is past the file's end when the file is cut off inside the chunk.
pub struct Chunk<'a> {
    pub start: usize,
    pub end: usize,
    pub kind: &'a [u8],
}

/// The chunks after the signature, in order, for as long as a chunk's length and type are there.
pub fn chunks(png: &[u8]) -> impl Iterator<Item = Chunk<'_>> {
    let mut pos: usize = 8;
    std::iter::from_fn(move || {
        let header = png.get(pos..pos.checked_add(8)?)?;
        let length = u32::from_be_bytes([header[0], header[1], header[2], header[3]]) as usize;
        let chunk = Chunk { start: pos, end: pos.saturating_add(12).saturating_add(length), kind: &header[4..] };
        pos = chunk.end;
        Some(chunk)
    })
}

/// A whole chunk: length, type, data and the CRC-32 over the type and data (`PNGChunk.Crc32`).
pub fn chunk(kind: &[u8; 4], data: &[u8]) -> Vec<u8> {
    let mut crc = crc32fast::Hasher::new();
    crc.update(kind);
    crc.update(data);
    let mut out = Vec::with_capacity(data.len() + 12);
    out.extend_from_slice(&(data.len() as u32).to_be_bytes());
    out.extend_from_slice(kind);
    out.extend_from_slice(data);
    out.extend_from_slice(&crc.finalize().to_be_bytes());
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn crc_matches_the_png_reference() {
        // The IEND chunk's well-known CRC.
        assert_eq!(chunk(b"IEND", &[]), [0, 0, 0, 0, b'I', b'E', b'N', b'D', 0xAE, 0x42, 0x60, 0x82]);
    }

    #[test]
    fn the_walk_stops_where_a_header_is_cut_off() {
        let mut png = SIGNATURE.to_vec();
        png.extend(chunk(b"tEXt", b"ab"));
        png.extend(chunk(b"IEND", &[]));
        assert!(is_png(&png) && !is_png(b"GIF89a"));
        let found: Vec<_> = chunks(&png).map(|c| (c.start, c.end, c.kind.to_vec())).collect();
        assert_eq!(found, [(8, 22, b"tEXt".to_vec()), (22, 34, b"IEND".to_vec())]);
        // Cut inside the second chunk's data: its end is past the file's.
        assert_eq!(chunks(&png[..30]).map(|c| c.end).collect::<Vec<_>>(), [22, 34]);
        // Cut inside its header: the walk ends at the first.
        assert_eq!(chunks(&png[..29]).count(), 1);
    }
}
