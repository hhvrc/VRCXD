//! The wake word, found on this PC's processor by LiveKit WakeWord's streaming models. The crate
//! runs them with tract, which is Rust and has no GPU backend here.

use std::path::{Component, Path, Prefix};

use livekit_wakeword::WakeWordModel;

use super::{CaptureError, SAMPLE_RATE, WakeWord};

pub(super) struct Model {
    model: WakeWordModel,
    threshold: f32,
}

impl Model {
    /// The crate's errors name the file, so they are not passed on.
    pub(super) fn load(path: &str, threshold: f32) -> Result<Self, CaptureError> {
        let path = Path::new(path);
        if !is_local(path) || !path.is_file() {
            return Err(CaptureError::WakeModel);
        }
        let model = WakeWordModel::new(&[path], SAMPLE_RATE).map_err(|_| CaptureError::WakeModel)?;
        Ok(Self { model, threshold: usable(threshold) })
    }
}

impl WakeWord for Model {
    fn heard(&mut self, audio: &[i16]) -> Result<bool, CaptureError> {
        Ok(self.score(audio)? >= self.threshold)
    }

    fn score(&mut self, audio: &[i16]) -> Result<f32, CaptureError> {
        let scores = self.model.predict(audio).map_err(|_| CaptureError::WakeModel)?;
        Ok(scores.values().copied().fold(0.0, f32::max))
    }

    fn reset(&mut self) -> Result<(), CaptureError> {
        self.model.reset().map_err(|_| CaptureError::WakeModel)
    }
}

/// An absolute path that is not a Windows network share, which opening would sign in to.
fn is_local(path: &Path) -> bool {
    path.is_absolute()
        && match path.components().next() {
            Some(Component::Prefix(prefix)) => matches!(prefix.kind(), Prefix::Disk(_) | Prefix::VerbatimDisk(_)),
            _ => true,
        }
}

/// A threshold of zero would start a command at every step.
fn usable(threshold: f32) -> f32 {
    if threshold.is_finite() { threshold.clamp(0.05, 1.0) } else { 0.5 }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_missing_or_broken_model_is_an_error() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("wake.onnx");
        assert_eq!(Model::load(path.to_str().unwrap(), 0.5).err(), Some(CaptureError::WakeModel));
        std::fs::write(&path, b"not a model").unwrap();
        assert_eq!(Model::load(path.to_str().unwrap(), 0.5).err(), Some(CaptureError::WakeModel));
        assert_eq!(Model::load("wake.onnx", 0.5).err(), Some(CaptureError::WakeModel));
    }

    #[cfg(windows)]
    #[test]
    fn a_model_on_a_network_share_is_refused() {
        assert!(is_local(Path::new(r"C:\models\wake.onnx")));
        assert!(!is_local(Path::new(r"\\server\share\wake.onnx")));
        assert!(!is_local(Path::new(r"\\?\UNC\server\share\wake.onnx")));
    }

    #[test]
    fn the_threshold_is_held_to_its_range() {
        assert_eq!([usable(0.0), usable(0.7), usable(9.0), usable(f32::NAN)], [0.05, 0.7, 1.0, 0.5]);
    }
}
