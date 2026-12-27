//! The microphone on Windows: WASAPI in shared mode, so other programs, VRChat first, keep it too.

use std::sync::OnceLock;

use windows::Win32::Devices::FunctionDiscovery::PKEY_Device_FriendlyName;
use windows::Win32::Media::Audio::{
    AUDCLNT_BUFFERFLAGS_SILENT, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
    AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, DEVICE_STATE_ACTIVE, IAudioCaptureClient, IAudioClient, IMMDevice,
    IMMDeviceEnumerator, MMDeviceEnumerator, PlaySoundW, SND_ASYNC, SND_MEMORY, SND_NODEFAULT, WAVE_FORMAT_PCM,
    WAVEFORMATEX, eCapture, eConsole,
};
use windows::Win32::System::Com::{
    CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, STGM_READ,
};
use windows::core::PCWSTR;

use super::{CaptureError, Microphone, READ_WAIT, SAMPLE_RATE, chime_samples};

/// Half a second, in WASAPI's 100 ns: room for a wake word step that was late.
const BUFFER: i64 = 5_000_000;

struct Com;

impl Com {
    fn start() -> Result<Self, CaptureError> {
        // SAFETY: the capture thread is this module's own, and `Drop` undoes a success.
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.ok().map_err(|_| CaptureError::Unavailable)?;
        Ok(Self)
    }
}

impl Drop for Com {
    fn drop(&mut self) {
        // SAFETY: undoes the one successful `CoInitializeEx`, on the same thread.
        unsafe { CoUninitialize() };
    }
}

pub(super) struct Mic {
    capture: IAudioCaptureClient,
    client: IAudioClient,
    // Fields drop in order, and COM has to outlive the interfaces above.
    _com: Com,
}

impl Mic {
    pub(super) fn open(name: &str) -> Result<Self, CaptureError> {
        let com = Com::start()?;
        let device = find(name)?;
        let (client, capture) = start(&device).map_err(|_| CaptureError::Unavailable)?;
        Ok(Self { capture, client, _com: com })
    }
}

impl Drop for Mic {
    fn drop(&mut self) {
        // SAFETY: the client is alive until the fields drop after this.
        let _ = unsafe { self.client.Stop() };
    }
}

pub(super) fn names() -> Vec<String> {
    let Ok(_com) = Com::start() else { return Vec::new() };
    // SAFETY: All interfaces are created and released on this COM thread.
    unsafe {
        let Ok(devices) = CoCreateInstance::<_, IMMDeviceEnumerator>(&MMDeviceEnumerator, None, CLSCTX_ALL) else {
            return Vec::new();
        };
        let Ok(list) = devices.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE) else { return Vec::new() };
        (0..list.GetCount().unwrap_or(0))
            .filter_map(|index| {
                let store = list.Item(index).ok()?.OpenPropertyStore(STGM_READ).ok()?;
                Some(store.GetValue(&PKEY_Device_FriendlyName).ok()?.to_string())
            })
            .collect()
    }
}

fn find(name: &str) -> Result<IMMDevice, CaptureError> {
    // SAFETY: COM is started on this thread and every interface is used on it.
    unsafe {
        let devices: IMMDeviceEnumerator =
            CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).map_err(|_| CaptureError::Unavailable)?;
        if name.is_empty() {
            return devices.GetDefaultAudioEndpoint(eCapture, eConsole).map_err(|_| CaptureError::NotFound);
        }
        let list = devices.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE).map_err(|_| CaptureError::Unavailable)?;
        let count = list.GetCount().map_err(|_| CaptureError::Unavailable)?;
        (0..count)
            .filter_map(|index| list.Item(index).ok())
            .find(|device| is_named(device, name))
            .ok_or(CaptureError::NotFound)
    }
}

/// Whether this is the endpoint's id or the name Windows' sound settings show.
fn is_named(device: &IMMDevice, name: &str) -> bool {
    // SAFETY: the id is freed once and not used after; the property value frees itself.
    unsafe {
        if let Ok(id) = device.GetId() {
            let same = id.to_string().is_ok_and(|id| id == name);
            CoTaskMemFree(Some(id.0 as *const _));
            if same {
                return true;
            }
        }
        device
            .OpenPropertyStore(STGM_READ)
            .and_then(|store| store.GetValue(&PKEY_Device_FriendlyName))
            .is_ok_and(|value| value.to_string() == name)
    }
}

fn start(device: &IMMDevice) -> windows::core::Result<(IAudioClient, IAudioCaptureClient)> {
    let format = WAVEFORMATEX {
        wFormatTag: WAVE_FORMAT_PCM as u16,
        nChannels: 1,
        nSamplesPerSec: SAMPLE_RATE,
        nAvgBytesPerSec: SAMPLE_RATE * 2,
        nBlockAlign: 2,
        wBitsPerSample: 16,
        cbSize: 0,
    };
    // Windows converts from the device's own rate and channels.
    let flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
    // SAFETY: COM is started on this thread and `format` outlives the call that reads it.
    unsafe {
        let client: IAudioClient = device.Activate(CLSCTX_ALL, None)?;
        client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, BUFFER, 0, &format, None)?;
        let capture: IAudioCaptureClient = client.GetService()?;
        client.Start()?;
        Ok((client, capture))
    }
}

impl Microphone for Mic {
    fn read(&mut self) -> Result<Vec<i16>, CaptureError> {
        // Taking what has gathered wakes the PC less than WASAPI's event, which fires every 10 ms.
        std::thread::sleep(READ_WAIT);
        self.drain()
    }
}
impl Mic {
    pub(super) fn drain(&mut self) -> Result<Vec<i16>, CaptureError> {
        let mut samples = Vec::new();
        // SAFETY: a packet is `frames` one-channel 16-bit samples, copied before it is released.
        unsafe {
            while self.capture.GetNextPacketSize().map_err(|_| CaptureError::Lost)? > 0 {
                let (mut data, mut frames, mut flags) = (std::ptr::null_mut(), 0, 0);
                self.capture
                    .GetBuffer(&mut data, &mut frames, &mut flags, None, None)
                    .map_err(|_| CaptureError::Lost)?;
                if flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 != 0 || data.is_null() {
                    samples.resize(samples.len() + frames as usize, 0);
                } else {
                    let bytes = std::slice::from_raw_parts(data, frames as usize * 2);
                    samples.extend(bytes.as_chunks::<2>().0.iter().map(|&sample| i16::from_le_bytes(sample)));
                }
                self.capture.ReleaseBuffer(frames).map_err(|_| CaptureError::Lost)?;
            }
        }
        Ok(samples)
    }
}

/// Windows plays it on a thread of its own, so there is nothing to keep.
#[derive(Default)]
pub(super) struct Chime(());

impl Chime {
    pub(super) fn play(&mut self) {
        // It plays after this returns, so its memory has to stay.
        static WAV: OnceLock<Vec<u8>> = OnceLock::new();
        let wav = WAV.get_or_init(|| wav(&chime_samples()));
        // SAFETY: with SND_MEMORY the name is a pointer to a whole WAV file, which is never freed.
        let _ = unsafe { PlaySoundW(PCWSTR(wav.as_ptr().cast()), None, SND_MEMORY | SND_ASYNC | SND_NODEFAULT) };
    }
}

fn wav(samples: &[i16]) -> Vec<u8> {
    let length = samples.len() as u32 * 2;
    let mut wav = b"RIFF".to_vec();
    wav.extend((36 + length).to_le_bytes());
    wav.extend(b"WAVEfmt \x10\0\0\0\x01\0\x01\0");
    wav.extend(SAMPLE_RATE.to_le_bytes());
    wav.extend((SAMPLE_RATE * 2).to_le_bytes());
    wav.extend(b"\x02\0\x10\0data");
    wav.extend(length.to_le_bytes());
    wav.extend(samples.iter().flat_map(|sample| sample.to_le_bytes()));
    wav
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_wav_header_matches_its_samples() {
        let wav = wav(&[1, -1, 2]);
        assert_eq!(wav.len(), 44 + 6);
        assert_eq!(wav[4..8], 42u32.to_le_bytes());
        assert_eq!(wav[24..28], 16_000u32.to_le_bytes());
        assert_eq!(wav[40..], [6, 0, 0, 0, 1, 0, 255, 255, 2, 0]);
    }
}
