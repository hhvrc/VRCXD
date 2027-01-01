//! The in-process speech engine of Windows (SAPI 5), the one `capture/speech.ps1` listens for the
//! wake word with, on one thread that keeps it loaded between commands. It runs on the CPU, opens
//! no microphone and is handed each clip from memory.

use std::ffi::c_void;
use std::mem::ManuallyDrop;
use std::sync::OnceLock;
use std::sync::mpsc::{Receiver, SyncSender, sync_channel};
use std::time::{Duration, Instant};

use tokio::sync::oneshot;
use windows::Win32::Foundation::E_FAIL;
use windows::Win32::Media::Audio::{WAVE_FORMAT_PCM, WAVEFORMATEX};
use windows::Win32::Media::Speech::{
    ISpObjectToken, ISpObjectTokenCategory, ISpPhrase, ISpPhraseAlt, ISpRecoContext, ISpRecoGrammar, ISpRecoResult,
    ISpRecognizer, ISpStream, SPCAT_RECOGNIZERS, SPEI_END_SR_STREAM, SPEI_FALSE_RECOGNITION, SPEI_RECOGNITION,
    SPEI_RESERVED1, SPEI_RESERVED2, SPET_LPARAM_IS_OBJECT, SPET_LPARAM_IS_POINTER, SPET_LPARAM_IS_STRING,
    SPET_LPARAM_IS_TOKEN, SPEVENT, SPEVENTLPARAMTYPE, SPLO_STATIC, SPPROP_ADAPTATION_ON, SPRAF_Active, SPRAF_Dynamic,
    SPRAF_TopLevel, SPRECOGNIZERSTATUS, SPRS_ACTIVE, SPRST_ACTIVE, SPRST_INACTIVE, SPRST_INACTIVE_WITH_PURGE,
    SPSTATEHANDLE, SPWT_LEXICAL_NO_SPECIAL_CHARS, SpInprocRecognizer, SpObjectToken, SpObjectTokenCategory, SpStream,
};
use windows::Win32::System::Com::{
    CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize,
    STREAM_SEEK_CUR,
};
use windows::Win32::UI::Shell::SHCreateMemStream;
use windows::core::{GUID, HRESULT, HSTRING, IUnknown, Interface, PCWSTR, Result, w};

use super::{Heard, Vocabulary, decide};

/// `SPDFID_WaveFormatEx`, which the bindings leave out.
const WAVE_FORMAT: GUID = GUID::from_u128(0xc31adbae_527f_4ff5_a230_f62bb61ff70c);
const PROFILE: PCWSTR = w!("HKEY_CURRENT_USER\\SOFTWARE\\VRCXD\\Speech\\Tokens\\Commands");
const COMMANDS: u64 = 1;
const EVERYDAY: u64 = 2;
/// How many readings of a clip the engine is asked for, to see whether another phrase came close.
const READINGS: usize = 16;

pub(super) struct Job {
    pub(super) pcm: Vec<u8>,
    pub(super) vocabulary: Vocabulary,
    pub(super) deadline: Instant,
    pub(super) reply: oneshot::Sender<Option<String>>,
}

/// The one recognizer thread, started by the first call. Without an English recognizer on the PC
/// the thread ends and sending to it fails, which leaves every command to the voice worker.
pub(super) fn worker() -> Option<&'static SyncSender<Job>> {
    static WORKER: OnceLock<Option<SyncSender<Job>>> = OnceLock::new();
    WORKER
        .get_or_init(|| {
            let (tx, jobs) = sync_channel(1);
            std::thread::Builder::new().name("voice-local".into()).spawn(move || run(jobs)).ok()?;
            Some(tx)
        })
        .as_ref()
}

fn run(jobs: Receiver<Job>) {
    let Ok(_com) = Com::start() else { return };
    let Ok(mut engine) = Engine::load() else { return };
    for job in jobs {
        if job.reply.is_closed() || Instant::now() >= job.deadline {
            continue;
        }
        let heard = engine.listen(&job.pcm, &job.vocabulary.words, job.deadline);
        let failed = heard.is_err();
        let _ = job.reply.send(heard.ok().and_then(|heard| decide(&heard, &job.vocabulary.answers)));
        if failed {
            // Whatever is left of that clip must not be taken for the next one.
            let Ok(fresh) = Engine::load() else { return };
            engine = fresh;
        }
    }
}

struct Com;

impl Com {
    fn start() -> Result<Self> {
        // SAFETY: the thread is this module's own, and `Drop` undoes a success.
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }.ok()?;
        Ok(Self)
    }
}

impl Drop for Com {
    fn drop(&mut self) {
        // SAFETY: undoes the one successful `CoInitializeEx`, on the same thread.
        unsafe { CoUninitialize() };
    }
}

struct Engine {
    commands: ISpRecoGrammar,
    // Held for its dictation, which stays active.
    _everyday: ISpRecoGrammar,
    context: ISpRecoContext,
    recognizer: ISpRecognizer,
    language: u16,
    /// What `commands` holds now; avatars and friends change far less often than commands are said.
    words: Vec<String>,
}

impl Engine {
    fn load() -> Result<Self> {
        // SAFETY: plain COM calls on interfaces this function owns; every out pointer is a local.
        unsafe {
            let recognizer: ISpRecognizer = CoCreateInstance(&SpInprocRecognizer, None, CLSCTX_INPROC_SERVER)?;
            recognizer.SetRecognizer(&english()?)?;
            // The engine otherwise learns from what it hears. It keeps that switch in the speech
            // profile, and the user's is shared with every program, so it gets one of its own.
            recognizer.SetRecoProfile(&profile()?)?;
            recognizer.SetPropertyNum(SPPROP_ADAPTATION_ON, 0)?;
            let mut status = SPRECOGNIZERSTATUS::default();
            recognizer.GetStatus(&mut status)?;
            let context = recognizer.CreateRecoContext()?;
            context.SetNotifyWin32Event()?;
            // The two reserved bits are how SAPI tells a real mask from a stray number.
            let events = [SPEI_RECOGNITION, SPEI_FALSE_RECOGNITION, SPEI_END_SR_STREAM, SPEI_RESERVED1, SPEI_RESERVED2]
                .iter()
                .fold(0u64, |mask, event| mask | 1 << event.0);
            context.SetInterest(events, events)?;
            context.SetMaxAlternates(READINGS as u32)?;
            let commands = context.CreateGrammar(COMMANDS)?;
            // Everyday speech competes with the commands, instead of being forced onto the nearest.
            let everyday = context.CreateGrammar(EVERYDAY)?;
            everyday.LoadDictation(PCWSTR::null(), SPLO_STATIC)?;
            everyday.SetDictationState(SPRS_ACTIVE)?;
            recognizer.SetRecoState(SPRST_INACTIVE)?;
            Ok(Self {
                commands,
                _everyday: everyday,
                context,
                recognizer,
                language: status.aLangID[0],
                words: Vec::new(),
            })
        }
    }

    /// Makes `words` the phrases listened for, each as a rule with its index, plus one, for an id.
    fn learn(&mut self, words: &[String]) -> Result<()> {
        if self.words == words {
            return Ok(());
        }
        self.words.clear();
        // SAFETY: as in `load`; the strings outlive the calls that read them.
        unsafe {
            self.commands.ResetGrammar(self.language)?;
            for (id, phrase) in (1..).zip(words) {
                let mut start = SPSTATEHANDLE::default();
                let attributes = (SPRAF_TopLevel.0 | SPRAF_Active.0 | SPRAF_Dynamic.0) as u32;
                self.commands.GetRule(PCWSTR::null(), id, attributes, true, &mut start)?;
                self.commands.AddWordTransition(
                    start,
                    SPSTATEHANDLE::default(),
                    &HSTRING::from(phrase),
                    w!(" "),
                    SPWT_LEXICAL_NO_SPECIAL_CHARS,
                    1.0,
                    std::ptr::null(),
                )?;
            }
            self.commands.Commit(0)?;
            // Id 0 stands for all of them.
            self.commands.SetRuleIdState(0, SPRS_ACTIVE)?;
        }
        self.words = words.to_vec();
        Ok(())
    }

    /// Everything the engine makes of the whole clip. After an error, a timeout included, the
    /// engine may still be busy with it.
    fn listen(&mut self, pcm: &[u8], words: &[String], deadline: Instant) -> Result<Vec<Heard>> {
        self.learn(words)?;
        // SAFETY: as in `load`; the stream copies the clip, and the format is read during the call.
        unsafe {
            let memory = SHCreateMemStream(Some(pcm)).ok_or(E_FAIL)?;
            let stream: ISpStream = CoCreateInstance(&SpStream, None, CLSCTX_INPROC_SERVER)?;
            let format = WAVEFORMATEX {
                wFormatTag: WAVE_FORMAT_PCM as u16,
                nChannels: 1,
                nSamplesPerSec: 16_000,
                nAvgBytesPerSec: 32_000,
                nBlockAlign: 2,
                wBitsPerSample: 16,
                cbSize: 0,
            };
            stream.SetBaseStream(&memory, &WAVE_FORMAT, &format)?;
            self.recognizer.SetInput(&stream, false)?;
            self.recognizer.SetRecoState(SPRST_ACTIVE)?;
            let heard = self.collect(deadline)?;
            // Half a clip can sound like a whole command.
            let mut read = 0;
            memory.Seek(0, STREAM_SEEK_CUR, Some(&mut read))?;
            if read != pcm.len() as u64 {
                return Err(E_FAIL.into());
            }
            self.recognizer.SetRecoState(SPRST_INACTIVE_WITH_PURGE)?;
            self.recognizer.SetInput(None::<&IUnknown>, false)?;
            Ok(heard)
        }
    }

    fn collect(&self, deadline: Instant) -> Result<Vec<Heard>> {
        let mut heard = Vec::new();
        loop {
            while let Some(event) = Event::next(&self.context)? {
                match event {
                    Event::Phrase(result) => heard.push(self.read(&result)?),
                    Event::Unclear => {
                        heard.push(Heard { phrase: None, confidence: 0.0, weakest_word: 0.0, rival: None })
                    }
                    Event::End(status) => return status.ok().map(|()| heard),
                    Event::Other => {}
                }
            }
            let left = deadline.saturating_duration_since(Instant::now());
            if left < Duration::from_millis(1) {
                return Err(E_FAIL.into());
            }
            // SAFETY: waits on the event the context made for itself in `load`.
            unsafe { self.context.WaitForNotifyEvent(left.as_millis() as u32)? };
        }
    }

    fn read(&self, result: &ISpRecoResult) -> Result<Heard> {
        let best = Reading::of(result)?;
        let mut heard =
            Heard { phrase: best.phrase, confidence: best.confidence, weakest_word: best.weakest_word, rival: None };
        if best.phrase.is_none() {
            return Ok(heard);
        }
        let mut others: [Option<ISpPhraseAlt>; READINGS] = Default::default();
        let mut count = 0;
        // SAFETY: SAPI writes at most the slice's length of owned interfaces into it.
        unsafe { result.GetAlternates(0, u32::MAX, &mut others, &mut count)? };
        for other in others.iter().flatten() {
            let other = Reading::of(other)?;
            // Everyday readings do not count: they mostly spell the command itself another way.
            if other.phrase.is_some() && other.phrase != best.phrase {
                heard.rival = Some(heard.rival.unwrap_or(f32::MIN).max(other.confidence));
            }
        }
        Ok(heard)
    }
}

/// The recognizer for English, American when there is a choice, whatever Windows' own default is.
fn english() -> Result<ISpObjectToken> {
    // SAFETY: plain COM calls on interfaces this function owns.
    unsafe {
        let category: ISpObjectTokenCategory = CoCreateInstance(&SpObjectTokenCategory, None, CLSCTX_INPROC_SERVER)?;
        category.SetId(SPCAT_RECOGNIZERS, false)?;
        category.EnumTokens(w!("Language=9"), w!("Language=409"))?.Item(0)
    }
}

/// A speech profile that holds nothing but this recognizer's settings. It is outside the category
/// Windows lists profiles from, so it is not offered in the control panel.
fn profile() -> Result<ISpObjectToken> {
    // SAFETY: plain COM calls on an interface this function owns.
    unsafe {
        let token: ISpObjectToken = CoCreateInstance(&SpObjectToken, None, CLSCTX_INPROC_SERVER)?;
        token.SetId(PCWSTR::null(), PROFILE, true)?;
        Ok(token)
    }
}

enum Event {
    Phrase(ISpRecoResult),
    /// Speech the engine could not make out.
    Unclear,
    /// The whole clip has been heard, or could not be read.
    End(HRESULT),
    Other,
}

impl Event {
    fn next(context: &ISpRecoContext) -> Result<Option<Self>> {
        let mut event = SPEVENT::default();
        let mut fetched = 0;
        // SAFETY: room for the one event asked for.
        unsafe { context.GetEvents(1, &mut event, &mut fetched)? };
        if fetched == 0 {
            return Ok(None);
        }
        // The low half is the event, the high half says what `lParam` holds.
        let kind = event._bitfield & 0xffff;
        // SAFETY: the event was just handed over, and its `lParam` is taken this once.
        let object = unsafe { take(SPEVENTLPARAMTYPE(event._bitfield >> 16), event.lParam.0 as *mut c_void) };
        Ok(Some(if kind == SPEI_RECOGNITION.0 {
            Self::Phrase(object.ok_or(E_FAIL)?.cast()?)
        } else if kind == SPEI_FALSE_RECOGNITION.0 {
            Self::Unclear
        } else if kind == SPEI_END_SR_STREAM.0 {
            Self::End(HRESULT(event.lParam.0 as i32))
        } else {
            Self::Other
        }))
    }
}

/// Takes over what an event's `lParam` holds, as `sphelper.h`'s SpClearEvent releases it: the
/// reference comes back, and memory is freed.
///
/// # Safety
/// `raw` must be what `holds` says, and must not be used again.
unsafe fn take(holds: SPEVENTLPARAMTYPE, raw: *mut c_void) -> Option<IUnknown> {
    if raw.is_null() {
        return None;
    }
    if holds == SPET_LPARAM_IS_TOKEN || holds == SPET_LPARAM_IS_OBJECT {
        // SAFETY: a counted reference that the receiver of the event owns.
        return Some(unsafe { IUnknown::from_raw(raw) });
    }
    if holds == SPET_LPARAM_IS_POINTER || holds == SPET_LPARAM_IS_STRING {
        // SAFETY: COM task memory that the receiver of the event frees.
        unsafe { CoTaskMemFree(Some(raw)) };
    }
    None
}

struct Reading {
    phrase: Option<usize>,
    confidence: f32,
    weakest_word: f32,
}

impl Reading {
    fn of(phrase: &ISpPhrase) -> Result<Self> {
        // SAFETY: GetPhrase returns one block that holds the elements too; it is freed after the
        // last read, and nothing below returns early.
        unsafe {
            let raw = phrase.GetPhrase()?;
            let base = ManuallyDrop::new(std::ptr::read(raw)).Base;
            let words = if base.pElements.is_null() {
                &[]
            } else {
                std::slice::from_raw_parts(base.pElements, base.Rule.ulCountOfElements as usize)
            };
            let reading = Self {
                phrase: (base.ullGrammarID == COMMANDS).then(|| (base.Rule.ulId as usize).checked_sub(1)).flatten(),
                confidence: base.Rule.SREngineConfidence,
                weakest_word: words.iter().map(|word| word.SREngineConfidence).reduce(f32::min).unwrap_or(0.0),
            };
            CoTaskMemFree(Some(raw.cast()));
            Ok(reading)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::Media::Speech::{
        ISpPhraseBuilder, SPET_LPARAM_IS_UNDEFINED, SPPHRASE, SPPHRASEELEMENT, SpPhraseBuilder,
    };
    use windows::Win32::System::Com::CoTaskMemAlloc;

    impl Engine {
        /// Puts typed words through the loaded grammars. No audio is made or played.
        fn typed(&mut self, text: &str, words: &[String]) -> Result<Vec<Heard>> {
            self.learn(words)?;
            let typed: Vec<HSTRING> = text.split(' ').map(HSTRING::from).collect();
            let elements: Vec<SPPHRASEELEMENT> = typed
                .iter()
                .map(|word| SPPHRASEELEMENT {
                    pszDisplayText: PCWSTR(word.as_ptr()),
                    pszLexicalForm: PCWSTR(word.as_ptr()),
                    ..Default::default()
                })
                .collect();
            let mut phrase = SPPHRASE::default();
            phrase.Base.cbSize = size_of::<SPPHRASE>() as u32;
            phrase.Base.LangID = self.language;
            phrase.Base.Rule.ulCountOfElements = elements.len() as u32;
            phrase.Base.pElements = elements.as_ptr();
            // SAFETY: InitFromPhrase copies the phrase, whose pointers are to the locals above.
            unsafe {
                let builder: ISpPhraseBuilder = CoCreateInstance(&SpPhraseBuilder, None, CLSCTX_INPROC_SERVER)?;
                builder.InitFromPhrase(&phrase)?;
                self.recognizer.SetRecoState(SPRST_ACTIVE)?;
                self.recognizer.EmulateRecognition(&builder)?;
            }
            let heard = self.collect(Instant::now() + Duration::from_secs(3))?;
            // SAFETY: a plain COM call.
            unsafe { self.recognizer.SetRecoState(SPRST_INACTIVE_WITH_PURGE)? };
            Ok(heard)
        }
    }

    fn words(list: &[&str]) -> Vec<String> {
        list.iter().map(|s| s.to_string()).collect()
    }

    /// CI's Windows may come without a recognizer, which the agent treats as nothing recognized.
    fn engine() -> Option<(Engine, Com)> {
        let com = Com::start().unwrap();
        let engine = Engine::load().ok();
        if engine.is_none() {
            eprintln!("no English recognizer on this PC");
        }
        engine.map(|engine| (engine, com))
    }

    #[test]
    fn an_event_s_reference_is_released_and_its_memory_freed() {
        let _com = Com::start().unwrap();
        // SAFETY: the references and blocks are made here for `take` to own.
        unsafe {
            let object: IUnknown = SHCreateMemStream(None).unwrap().cast().unwrap();
            let count = || {
                (object.vtable().AddRef)(object.as_raw());
                (object.vtable().Release)(object.as_raw())
            };
            let before = count();
            for holds in [SPET_LPARAM_IS_TOKEN, SPET_LPARAM_IS_OBJECT] {
                let taken = take(holds, object.clone().into_raw());
                assert_eq!((taken.as_ref(), count()), (Some(&object), before + 1));
                drop(taken);
                assert_eq!(count(), before);
                assert!(take(holds, std::ptr::null_mut()).is_none());
            }
            // Windows ends the process on a block that is not freed the way it was made.
            for holds in [SPET_LPARAM_IS_POINTER, SPET_LPARAM_IS_STRING] {
                assert!(take(holds, CoTaskMemAlloc(16)).is_none());
            }
            assert!(take(SPET_LPARAM_IS_UNDEFINED, object.as_raw()).is_none());
            assert_eq!(count(), before);
        }
    }

    #[test]
    fn the_engine_does_not_learn_from_what_it_hears() {
        let Some((engine, _com)) = engine() else { return };
        let mut learning = -1;
        // SAFETY: plain COM calls with a local out pointer.
        unsafe {
            engine.recognizer.GetPropertyNum(SPPROP_ADAPTATION_ON, &mut learning).unwrap();
            let id = engine.recognizer.GetRecoProfile().unwrap().GetId().unwrap();
            // The switch is saved in the profile, so it must not be the user's.
            assert!(id.to_string().unwrap().eq_ignore_ascii_case(&PROFILE.to_string().unwrap()));
            CoTaskMemFree(Some(id.as_ptr().cast()));
        }
        assert_eq!(learning, 0);
    }

    #[test]
    fn typed_words_match_only_the_current_vocabulary() {
        let Some((mut engine, _com)) = engine() else { return };
        let first = words(&["turn on hat", "turn off hat", "don't move"]);
        for (index, phrase) in first.iter().enumerate() {
            let heard = engine.typed(phrase, &first).unwrap();
            assert_eq!(heard.iter().map(|h| h.phrase).collect::<Vec<_>>(), [Some(index)], "{phrase}");
        }
        let heard = engine.typed("open the window please", &first).unwrap();
        assert!(heard.iter().all(|h| h.phrase.is_none()));
        let second = words(&["mute"]);
        assert_eq!(engine.typed("mute", &second).unwrap()[0].phrase, Some(0));
        assert!(engine.typed("turn on hat", &second).unwrap().iter().all(|h| h.phrase.is_none()));
    }

    #[test]
    fn one_engine_hears_clip_after_clip_and_gives_up_at_the_deadline() {
        let Some((mut engine, _com)) = engine() else { return };
        let list = words(&["turn on hat", "turn off hat", "mute"]);
        // Bursts of noise, without words in them.
        let mut seed = 1u32;
        let noise: Vec<u8> = (0..32_000)
            .flat_map(|sample| {
                seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                let loud = sample / 4_000 % 3 == 0;
                (if loud { (seed >> 17) as i32 - 16_384 } else { 0 } as i16).to_le_bytes()
            })
            .collect();
        let far = || Instant::now() + Duration::from_secs(30);
        for _ in 0..2 {
            let heard = engine.listen(&noise, &list, far()).unwrap();
            assert!(heard.iter().all(|h| h.phrase.is_none()), "{heard:?}");
            assert!(engine.listen(&[0; 32_000], &list, far()).unwrap().is_empty());
        }
        assert!(engine.listen(&noise, &list, Instant::now()).is_err());
    }
}
