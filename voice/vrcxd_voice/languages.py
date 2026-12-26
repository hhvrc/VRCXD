"""The language codes Whisper knows, and how a request's language maps onto them."""

# faster_whisper.tokenizer._LANGUAGE_CODES. Copied, so that a request is checked without loading it.
WHISPER_LANGUAGES = frozenset(
    "af am ar as az ba be bg bn bo br bs ca cs cy da de el en es et eu fa fi fo fr gl gu ha haw he hi hr ht hu "
    "hy id is it ja jw ka kk km kn ko la lb ln lo lt lv mg mi mk ml mn mr ms mt my ne nl nn no oc pa pl ps pt ro "
    "ru sa sd si sk sl sn so sq sr su sv sw ta te tg th tk tl tr tt uk ur uz vi yi yo yue zh".split()
)

# Whisper's "no" is Bokmål, which systems report as "nb". It often hears short Norwegian as one of its
# neighbours, so their share counts for Norwegian unless they are allowed languages themselves.
_NORWEGIAN_NEIGHBOURS = ("nn", "da", "sv")


def normalize_language(value: str) -> str | None:
    """'auto' or a Whisper code; None for a language Whisper does not know. Regions are dropped."""
    code = value.strip().lower().replace("_", "-").split("-", 1)[0]
    if code == "nb":
        return "no"
    return code if code == "auto" or code in WHISPER_LANGUAGES else None


def pick_language(probabilities: dict[str, float], allowed: tuple[str, ...]) -> tuple[str, float]:
    """The allowed language the recording most likely is, and how likely."""
    scores = {code: probabilities.get(code, 0.0) for code in allowed}
    if "no" in scores:
        scores["no"] += sum(probabilities.get(code, 0.0) for code in _NORWEGIAN_NEIGHBOURS if code not in scores)
    best = max(allowed, key=scores.__getitem__)
    return best, scores[best]
