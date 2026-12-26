"""python -m vrcxd_voice: load the models, then serve."""

import logging
import sys

import uvicorn

from .app import create_app
from .chooser import LlmChooser
from .config import Config, ConfigError, LocalWhisper, load
from .speech import RemoteSpeech, WhisperSpeech

log = logging.getLogger("vrcxd_voice")


def main() -> int:
    logging.basicConfig(level=logging.WARNING, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    log.setLevel(logging.INFO)
    try:
        config = load()
    except ConfigError as error:
        log.error("%s", error)
        return 2

    if isinstance(config.speech, LocalWhisper):
        log.info("loading Whisper on %s (%s)", config.speech.device, config.speech.compute_type)
        try:
            speech = WhisperSpeech.load(config.speech, config.languages, config.concurrency)
        except Exception as error:
            # No command has come in yet, so the message holds nothing private.
            log.error("Whisper did not load: %s: %s", type(error).__name__, error)
            return 1
    else:
        log.info("recordings go to the transcription service in VOICE_STT_URL")
        speech = RemoteSpeech(config.speech, config.languages)
    log.info("language model: %s", "for requests with allowAi" if config.llm else "none")

    uvicorn.run(
        create_app(config, speech, LlmChooser(config.llm) if config.llm else None),
        host=config.host,
        port=config.port,
        access_log=False,
        log_level="warning",
        server_header=False,
        # Connections beyond this are refused before their headers are looked at.
        limit_concurrency=64,
        timeout_graceful_shutdown=5,
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
