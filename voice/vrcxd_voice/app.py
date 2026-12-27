"""The HTTP interface: POST /v1/command, POST /v1/rehearse, POST /v1/answer and GET /ready."""

import asyncio
import contextlib
import hmac
import logging
import time
from collections.abc import Awaitable, Callable

from starlette.applications import Starlette
from starlette.requests import ClientDisconnect, Request
from starlette.responses import JSONResponse, Response
from starlette.routing import Route

from .chooser import Chooser
from .config import Config
from .matcher import Matched, Unmatched, match
from .openai_api import ServiceUnavailable
from .protocol import DIALOGUE, MAX_BODY_BYTES, BadRequest, Command, Rehearsal, parse_answer, parse_command, parse_question, parse_rehearsal
from .speech import Speech

# How long a client may take to send its body, so that a stalled one does not keep its place.
BODY_SECONDS = 10.0

log = logging.getLogger("vrcxd_voice")


class _TooLarge(Exception):
    pass


class Worker:
    def __init__(self, config: Config, speech: Speech, chooser: Chooser | None) -> None:
        self._token = config.token.encode()
        self._coordinator = (config.coordinator_token or config.token).encode()
        self._timeout = config.timeout
        self._capacity = config.concurrency + config.queue
        self._admitted = 0
        self._running = asyncio.Semaphore(config.concurrency)
        self._speech = speech
        self._chooser = chooser

    async def ready(self, request: Request) -> Response:
        # The speech model is loaded before the port opens, so an answer at all means ready. The
        # language model is not part of this: most commands do not need it.
        return JSONResponse({"ready": True})

    async def command(self, request: Request) -> Response:
        return await self._serve(request, "command", parse_command, self._recognize)

    async def answer(self, request: Request) -> Response:
        return await self._serve(request, "answer", parse_answer, self._answer)

    async def _answer(self, parsed: tuple[str, bool]) -> tuple[dict[str, object], str]:
        if self._chooser is None:
            raise ServiceUnavailable("No language model configured")
        question, grounded = parsed
        text = await self._chooser.answer(question, grounded=grounded)
        return {"text": text}, "lookup" if grounded else "conversation"

    async def route(self, request: Request) -> Response:
        async def plan(question: str) -> tuple[dict[str, object], str]:
            if self._chooser is None:
                raise ServiceUnavailable("No language model configured")
            state = request.headers.get("VRCXD-Dialogue")
            if state is not None:
                if state not in DIALOGUE:
                    raise BadRequest("invalid dialogue state")
                return await self._chooser.dialogue(question, state), "dialogue"
            research = request.headers.get("VRCXD-Research") == "available"
            return await self._chooser.route(question, research), "route"
        return await self._serve(request, "route", parse_question, plan)

    async def rehearse(self, request: Request) -> Response:
        return await self._serve(request, "rehearse", parse_rehearsal, self._rehearse)

    async def _serve[T](
        self,
        request: Request,
        name: str,
        parse: Callable[[bytes], T],
        run: Callable[[T], Awaitable[tuple[dict[str, object], str]]],
    ) -> Response:
        # Before anything of the body is read, and without telling a missing token from a wrong one.
        if not self._authorized(request):
            return _error(401, "unauthorized", {"WWW-Authenticate": "Bearer"})
        # Counted before the body is read too, which bounds the memory recordings can take.
        if self._admitted >= self._capacity:
            return _error(429, "busy", {"Retry-After": "1"})
        self._admitted += 1
        started = time.monotonic()
        step = "upload"
        try:
            async with asyncio.timeout(BODY_SECONDS):
                body = await _read_body(request)
            parsed = parse(body)
            del body
            step = "queue"
            async with asyncio.timeout(self._timeout):
                async with self._running:
                    step = "processing"
                    content, step = await run(parsed)
            response = JSONResponse(content)
        except BadRequest as error:
            response = _error(400, str(error))
        except _TooLarge:
            response = _error(413, "the body is too large")
        except ClientDisconnect:
            response = _error(400, "the body is incomplete")
        except TimeoutError:
            response = _error(408 if step == "upload" else 503, "timeout")
        except ServiceUnavailable as error:
            log.warning("%s", error)
            response = _error(503, "a recognition service is unavailable")
        except Exception as error:
            # Only the type: a message or a traceback of a library could quote what was said.
            log.error("%s failed with %s", name, type(error).__name__)
            response = _error(500, "internal error")
        finally:
            self._admitted -= 1
        # Neither what was said nor what was chosen, only how it went.
        log.info(
            "%s status=%d step=%s ms=%d", name, response.status_code, step, (time.monotonic() - started) * 1000
        )
        return response

    def _authorized(self, request: Request) -> bool:
        scheme, _, token = request.headers.get("authorization", "").partition(" ")
        if scheme.lower() != "bearer":
            return False
        value = token.strip().encode()
        if request.url.path in ("/v1/route", "/v1/answer", "/v1/rehearse"):
            if hmac.compare_digest(value, self._coordinator):
                return True
        return hmac.compare_digest(value, self._token)

    async def _rehearse(self, rehearsal: Rehearsal) -> tuple[dict[str, object], str]:
        # Only the agent's setup asks for this, to show how a phrase is heard. The matcher and the
        # language model have no part in it.
        transcript = await self._speech.transcribe(rehearsal.audio, rehearsal.language)
        return {"transcript": transcript or None}, "speech" if transcript else "none"

    async def _recognize(self, command: Command) -> tuple[dict[str, object], str]:
        id, step = await self._choose(command)
        return {"id": id}, step

    async def _choose(self, command: Command) -> tuple[int | None, str]:
        if not command.choices:
            return None, "none"
        transcript = await self._speech.transcribe(command.audio, command.language)
        if not transcript:
            return None, "none"
        found = match(transcript, command.choices)
        if isinstance(found, Matched):
            return found.id, "matcher"
        # Command selection still requires consent independently of conversation.
        if isinstance(found, Unmatched) and command.allow_ai and self._chooser is not None:
            return await self._chooser.choose(transcript, command.choices), "model"
        return None, "none"


async def _read_body(request: Request) -> bytes:
    body = bytearray()
    async for chunk in request.stream():
        body += chunk
        if len(body) > MAX_BODY_BYTES:
            raise _TooLarge
    return bytes(body)


def _error(status: int, message: str, headers: dict[str, str] | None = None) -> JSONResponse:
    return JSONResponse({"error": message}, status, headers)


def create_app(config: Config, speech: Speech, chooser: Chooser | None) -> Starlette:
    worker = Worker(config, speech, chooser)

    @contextlib.asynccontextmanager
    async def lifespan(_: Starlette):
        yield
        await speech.close()
        if chooser is not None:
            await chooser.close()

    return Starlette(
        routes=[
            Route("/v1/route", worker.route, methods=["POST"]),
            Route("/v1/answer", worker.answer, methods=["POST"]),
            Route("/v1/command", worker.command, methods=["POST"]),
            Route("/v1/rehearse", worker.rehearse, methods=["POST"]),
            Route("/ready", worker.ready, methods=["GET"]),
        ],
        lifespan=lifespan,
    )
