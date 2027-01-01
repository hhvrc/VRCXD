"""python -m vrcxd_voice.provision <model>...: download models, each at a pinned revision.

This is the only code of the worker that reaches out for models, and it runs only when asked to.
"""

import argparse
import hashlib
import os
import sys
from dataclasses import dataclass
from pathlib import Path


@dataclass(frozen=True)
class Model:
    repo: str
    revision: str
    files: tuple[str, ...]
    # The weights and their SHA-256, as the revision's LFS pointer has it.
    weights: str
    sha256: str
    size: str


_WHISPER_FILES = ("config.json", "preprocessor_config.json", "tokenizer.json", "vocabulary.*", "model.bin")

MODELS = {
    "large-v3": Model(
        "Systran/faster-whisper-large-v3",
        "edaa852ec7e145841d8ffdb056a99866b5f0a478",
        _WHISPER_FILES,
        "model.bin",
        "69f74147e3334731bc3a76048724833325d2ec74642fb52620eda87352e3d4f1",
        "3.1 GB",
    ),
    "large-v3-turbo": Model(
        "deepdml/faster-whisper-large-v3-turbo-ct2",
        "4df90f75321148c3a29a9e2351b7ddf8f5b115a8",
        _WHISPER_FILES,
        "model.bin",
        "e76620f83d5f5b69efd3d87e3dc180c1bd21df9fbebacfd4335e5e1efcc018da",
        "1.6 GB",
    ),
    "small": Model(
        "Systran/faster-whisper-small",
        "536b0662742c02347bc0e980a01041f333bce120",
        _WHISPER_FILES,
        "model.bin",
        "3e305921506d8872816023e4c273e75d2419fb89b24da97b4fe7bce14170d671",
        "0.5 GB",
    ),
    "qwen3-4b": Model(
        "Qwen/Qwen3-4B-GGUF",
        "bc640142c66e1fdd12af0bd68f40445458f3869b",
        ("Qwen3-4B-Q4_K_M.gguf",),
        "Qwen3-4B-Q4_K_M.gguf",
        "7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5",
        "2.5 GB",
    ),
}


def sha256_of(path: Path) -> str:
    with path.open("rb") as file:
        return hashlib.file_digest(file, "sha256").hexdigest()


def provision(name: str, root: Path, download=None) -> bool:
    """Download one model into root/name. False when its weights are not the pinned ones."""
    if download is None:
        from huggingface_hub import snapshot_download as download

    model = MODELS[name]
    target = root / name
    weights = target / model.weights
    print(f"{name}: {model.repo} ({model.size})", flush=True)
    download(
        repo_id=model.repo, revision=model.revision, local_dir=str(target), allow_patterns=list(model.files), token=False
    )
    if sha256_of(weights) != model.sha256:
        weights.unlink()
        print(f"{name}: the weights have the wrong checksum and were deleted", file=sys.stderr)
        return False
    print(f"{name}: ready in {target}")
    return True


def main() -> int:
    parser = argparse.ArgumentParser(prog="vrcxd_voice.provision", description=__doc__.splitlines()[0])
    parser.add_argument("models", nargs="+", choices=sorted(MODELS), metavar="model", help=", ".join(sorted(MODELS)))
    parser.add_argument("--dir", type=Path, default=Path(os.environ.get("VOICE_MODELS_DIR", "models")))
    args = parser.parse_args()
    # The worker runs as another user and only reads them.
    os.umask(0o022)
    return 0 if all([provision(name, args.dir) for name in args.models]) else 1


if __name__ == "__main__":
    sys.exit(main())
