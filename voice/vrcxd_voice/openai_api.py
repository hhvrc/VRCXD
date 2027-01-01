"""Requests to the OpenAI-compatible services the operator configured, local or hosted."""

import httpx

from .config import Endpoint


class ServiceUnavailable(Exception):
    """A backend did not give a usable answer. The message says what failed, never what was sent."""


def http_client(endpoint: Endpoint, transport: httpx.AsyncBaseTransport | None = None) -> httpx.AsyncClient:
    """A client that talks to the configured address only: no proxy from the environment, no redirect."""
    headers = {"Authorization": f"Bearer {endpoint.api_key}"} if endpoint.api_key else {}
    # No timeout of its own: the command's (VOICE_TIMEOUT_SECONDS) cancels a request that takes too long.
    return httpx.AsyncClient(
        headers=headers, timeout=None, trust_env=False, follow_redirects=False, transport=transport
    )


async def post(client: httpx.AsyncClient, what: str, url: str, **body: object) -> dict:
    try:
        response = await client.post(url, **body)
        if response.status_code != 200:
            raise ServiceUnavailable(f"the {what} answered {response.status_code}")
        data = response.json()
    except httpx.HTTPError as error:
        raise ServiceUnavailable(f"the {what} failed with {type(error).__name__}") from None
    except ValueError:
        raise ServiceUnavailable(f"the {what} did not answer with JSON") from None
    if not isinstance(data, dict):
        raise ServiceUnavailable(f"the {what} answered with something else than an object")
    return data
