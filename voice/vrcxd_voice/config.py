"""The worker's settings, read once from VOICE_* environment variables (README.md lists them)."""

import ipaddress
import os
from collections.abc import Mapping
from dataclasses import dataclass, field
from urllib.parse import urlsplit

from .languages import normalize_language

MIN_TOKEN_LENGTH = 32


class ConfigError(Exception):
    """A setting is missing or wrong. The message names the variable and never its value."""


@dataclass(frozen=True)
class Endpoint:
    """An OpenAI-compatible API: its base URL, up to and including /v1, and what to ask it with."""

    url: str
    model: str
    # Kept out of repr, so that no log line or traceback can show it.
    api_key: str | None = field(default=None, repr=False)


@dataclass(frozen=True)
class LocalWhisper:
    model_dir: str
    device: str
    compute_type: str
    cpu_threads: int


@dataclass(frozen=True)
class Config:
    token: str = field(repr=False)
    speech: LocalWhisper | Endpoint
    llm: Endpoint | None
    languages: tuple[str, ...]
    concurrency: int
    queue: int
    timeout: float
    host: str
    port: int
    coordinator_token: str | None = field(default=None, repr=False)


def is_local_host(host: str) -> bool:
    """Whether a host is certainly on this machine or network.

    A name with a dot could resolve to anything, so only addresses, localhost and the single-label
    names of a compose network count. Anything else needs the operator's consent.
    """
    try:
        address = ipaddress.ip_address(host)
    except ValueError:
        return "." not in host
    return address.is_loopback or address.is_private


def _endpoint(env: Mapping[str, str], prefix: str, sends: str) -> Endpoint | None:
    url = env.get(f"{prefix}_URL", "").strip().rstrip("/")
    if not url:
        return None
    try:
        parts = urlsplit(url)
        host = parts.hostname
        parts.port  # Raises when the port is not a number.
    except ValueError:
        host = None
    if not host or parts.scheme not in ("http", "https"):
        raise ConfigError(f"{prefix}_URL is not an http(s) URL")
    if parts.username is not None or parts.query or parts.fragment:
        raise ConfigError(f"{prefix}_URL must not hold credentials, a query or a fragment; use {prefix}_API_KEY")
    if not is_local_host(host):
        if parts.scheme != "https":
            raise ConfigError(f"{prefix}_URL leaves this network and must be https")
        if not _bool(env, f"{prefix}_HOSTED_CONSENT"):
            raise ConfigError(
                f"{prefix}_URL sends {sends} to another service; set {prefix}_HOSTED_CONSENT=true to allow that"
            )
    model = env.get(f"{prefix}_MODEL", "").strip()
    if not model:
        raise ConfigError(f"{prefix}_MODEL is required with {prefix}_URL")
    return Endpoint(url, model, env.get(f"{prefix}_API_KEY", "").strip() or None)


def _bool(env: Mapping[str, str], name: str) -> bool:
    value = env.get(name, "").strip().lower()
    if value in ("", "false", "0"):
        return False
    if value in ("true", "1"):
        return True
    raise ConfigError(f"{name} must be true or false")


def _int(env: Mapping[str, str], name: str, default: int, low: int, high: int) -> int:
    raw = env.get(name, "").strip()
    try:
        value = int(raw) if raw else default
    except ValueError:
        value = low - 1
    if not low <= value <= high:
        raise ConfigError(f"{name} must be a whole number from {low} to {high}")
    return value


def load(env: Mapping[str, str] = os.environ) -> Config:
    token = env.get("VOICE_TOKEN", "").strip()
    if len(token) < MIN_TOKEN_LENGTH or not all("!" <= c <= "~" for c in token):
        raise ConfigError(f"VOICE_TOKEN must be at least {MIN_TOKEN_LENGTH} printable ASCII characters without spaces")

    speech: LocalWhisper | Endpoint | None = _endpoint(env, "VOICE_STT", "your recordings")
    if speech is None:
        device = env.get("VOICE_DEVICE", "").strip() or "cpu"
        if device not in ("cpu", "cuda"):
            raise ConfigError("VOICE_DEVICE must be cpu or cuda")
        speech = LocalWhisper(
            model_dir=env.get("VOICE_WHISPER_DIR", "").strip() or "/models/whisper",
            device=device,
            compute_type=env.get("VOICE_COMPUTE_TYPE", "").strip() or ("int8_float16" if device == "cuda" else "int8"),
            cpu_threads=_int(env, "VOICE_CPU_THREADS", 0, 0, 256),
        )

    languages = []
    for raw in (env.get("VOICE_LANGUAGES", "").strip() or "en,no").split(","):
        code = normalize_language(raw)
        if code is None or code == "auto":
            raise ConfigError("VOICE_LANGUAGES must be a comma-separated list of Whisper language codes, such as en,no")
        languages.append(code)

    coordinator = env.get("VOICE_COORDINATOR_TOKEN", "").strip() or None
    if coordinator and (coordinator == token or len(coordinator) < MIN_TOKEN_LENGTH
                        or not all("!" <= c <= "~" for c in coordinator)):
        raise ConfigError("VOICE_COORDINATOR_TOKEN must be a distinct printable credential")

    return Config(
        coordinator_token=coordinator,
        token=token,
        speech=speech,
        llm=_endpoint(env, "VOICE_LLM", "what you said and your command list"),
        languages=tuple(dict.fromkeys(languages)),
        concurrency=_int(env, "VOICE_CONCURRENCY", 1, 1, 8),
        queue=_int(env, "VOICE_QUEUE", 2, 0, 32),
        timeout=float(_int(env, "VOICE_TIMEOUT_SECONDS", 15, 1, 120)),
        host=env.get("VOICE_HOST", "").strip() or "127.0.0.1",
        port=_int(env, "VOICE_PORT", 8090, 1, 65535),
    )
