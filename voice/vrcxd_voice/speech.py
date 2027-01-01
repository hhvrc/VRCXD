"""Speech to text: faster-whisper in this process, or an OpenAI-compatible transcription service."""

import asyncio
import io
import logging
import math
import wave
from collections.abc import Iterable
from concurrent.futures import ThreadPoolExecutor
from typing import Any, Protocol

import httpx
import numpy as np

from .config import Endpoint, LocalWhisper
from .languages import pick_language
from .openai_api import ServiceUnavailable, http_client, post
from .protocol import SAMPLE_RATE

# Below this no allowed language fits, and Whisper would make up a sentence in the wrong one.
MIN_LANGUAGE_PROBABILITY = 0.1
# Whisper's own limits for a failed decode. It retries such a decode at a higher temperature, which is
# where it invents text; here the recording is not understood instead.
MIN_AVERAGE_LOGPROB = -1.0
MAX_COMPRESSION_RATIO = 2.4
MAX_NO_SPEECH_PROBABILITY = 0.6
# A looping decode can hold the GPU long after the HTTP deadline. Leave room for
# a full short utterance and reject anything that may have been cut off.
MAX_DECODE_TOKENS = 96


class Speech(Protocol):
    async def transcribe(self, audio: bytes, language: str) -> str | None:
        """What was said, or None when nothing was understood."""
        ...

    async def close(self) -> None: ...


def to_samples(audio: bytes) -> np.ndarray:
    return np.frombuffer(audio, dtype="<i2").astype(np.float32) / 32768.0


def find_speech(samples: np.ndarray) -> np.ndarray | None:
    """The recording from its first to its last speech, or None: Whisper hallucinates on silence.

    Silero's model comes with faster-whisper and runs on the CPU.
    """
    from faster_whisper.vad import get_speech_timestamps

    if not samples.size:
        return None
    spans = get_speech_timestamps(samples)
    return samples[spans[0]["start"] : spans[-1]["end"]] if spans else None


def join_segments(segments: Iterable[Any]) -> str | None:
    """The segments' text, or None when Whisper itself doubts any of them."""
    texts = []
    for segment in segments:
        if (
            len(segment.tokens) >= MAX_DECODE_TOKENS - 1
            or not math.isfinite(segment.avg_logprob)
            or segment.avg_logprob < MIN_AVERAGE_LOGPROB
            or segment.compression_ratio > MAX_COMPRESSION_RATIO
            or segment.no_speech_prob > MAX_NO_SPEECH_PROBABILITY
        ):
            return None
        texts.append(segment.text.strip())
    return " ".join(texts).strip() or None


class WhisperSpeech:
    def __init__(self, model: Any, languages: tuple[str, ...], concurrency: int = 1, find=find_speech) -> None:
        # Its own threads, no more than may use the GPU at once: a run cannot be stopped, so one whose
        # request timed out keeps its thread, and the next waits instead of running beside it.
        self._threads = ThreadPoolExecutor(concurrency, thread_name_prefix="whisper")
        self._model = model
        self._languages = languages
        self._find_speech = find

    @classmethod
    def load(cls, config: LocalWhisper, languages: tuple[str, ...], concurrency: int) -> "WhisperSpeech":
        from faster_whisper import WhisperModel

        # Its debug log times the speech in each recording; only problems are of interest.
        logging.getLogger("faster_whisper").setLevel(logging.WARNING)
        model = WhisperModel(
            config.model_dir,
            device=config.device,
            compute_type=config.compute_type,
            cpu_threads=config.cpu_threads,
            num_workers=concurrency,
            local_files_only=True,
        )
        speech = cls(model, languages, concurrency)
        # The first run compiles kernels and allocates memory, and fails here if CUDA does not work.
        speech._decode(np.zeros(SAMPLE_RATE, dtype=np.float32), languages[0])
        find_speech(np.zeros(SAMPLE_RATE, dtype=np.float32))
        return speech

    async def transcribe(self, audio: bytes, language: str) -> str | None:
        return await asyncio.get_running_loop().run_in_executor(self._threads, self._transcribe, audio, language)

    async def close(self) -> None:
        self._threads.shutdown(wait=False, cancel_futures=True)

    def _transcribe(self, audio: bytes, language: str) -> str | None:
        samples = self._find_speech(to_samples(audio))
        if samples is None:
            return None
        if language == "auto":
            if len(self._languages) == 1:
                language = self._languages[0]
            else:
                _, _, probabilities = self._model.detect_language(samples)
                language, probability = pick_language(dict(probabilities), self._languages)
                if probability < MIN_LANGUAGE_PROBABILITY:
                    return None
        return self._decode(samples, language)

    def _decode(self, samples: np.ndarray, language: str) -> str | None:
        # No prompt or hotwords from the command list: they make Whisper hear a command in noise.
        segments, _ = self._model.transcribe(
            samples,
            language=language,
            beam_size=1,
            max_new_tokens=MAX_DECODE_TOKENS,
            temperature=0.0,
            condition_on_previous_text=False,
            without_timestamps=True,
        )
        return join_segments(segments)


class RemoteSpeech:
    """POST /audio/transcriptions of a service the operator configured. It gets the recording."""

    def __init__(
        self,
        endpoint: Endpoint,
        languages: tuple[str, ...],
        find=find_speech,
        transport: httpx.AsyncBaseTransport | None = None,
    ) -> None:
        self._endpoint = endpoint
        self._languages = languages
        self._find_speech = find
        self._client = http_client(endpoint, transport)

    async def transcribe(self, audio: bytes, language: str) -> str | None:
        # Silence stays here: nothing is sent unless somebody spoke.
        samples = await asyncio.to_thread(self._find_speech, to_samples(audio))
        if samples is None:
            return None
        if language == "auto" and len(self._languages) == 1:
            language = self._languages[0]
        fields = {"model": self._endpoint.model, "response_format": "json", "temperature": "0"}
        if language != "auto":
            fields["language"] = language
        data = await post(
            self._client,
            "transcription service",
            f"{self._endpoint.url}/audio/transcriptions",
            data=fields,
            files={"file": ("command.wav", to_wav(samples), "audio/wav")},
        )
        text = data.get("text")
        if not isinstance(text, str):
            raise ServiceUnavailable("the transcription service answered without a text")
        return text.strip() or None

    async def close(self) -> None:
        await self._client.aclose()


def to_wav(samples: np.ndarray) -> bytes:
    buffer = io.BytesIO()
    with wave.open(buffer, "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(SAMPLE_RATE)
        wav.writeframes((samples * 32768.0).astype("<i2").tobytes())
    return buffer.getvalue()
