"""Proxy in front of Ollama on the RunPod pod: only requests carrying "Authorization: Bearer <LLM_API_KEY>" pass.

Same rules as the Kaggle notebook proxy; listens on 0.0.0.0:8000 because the RunPod HTTP proxy connects from outside.
Idle shutdown is the Worker's job (cron), so this proxy keeps no activity file.
"""
import hmac
import os

import aiohttp
from aiohttp import web

EXPECTED = ("Bearer " + os.environ["LLM_API_KEY"].strip()).encode()
UPSTREAM = "http://127.0.0.1:11434"

# The model list holds only names and costs no GPU; the assistant health check (GET {BaseUrl}models) sends no key.
PUBLIC_PATHS = {("GET", "/v1/models")}


async def handle(request):
    public = (request.method, request.path) in PUBLIC_PATHS
    # Bytes, so a non-ASCII header is a plain mismatch instead of a TypeError (500).
    if not public and not hmac.compare_digest(request.headers.get("Authorization", "").encode(), EXPECTED):
        return web.json_response({"error": "unauthorized"}, status=401)
    # Only the OpenAI-compatible API: Ollama's native /api/delete or /api/pull must not be reachable with the team key.
    if not request.path.startswith("/v1/"):
        return web.json_response({"error": "not found"}, status=404)
    headers = {k: v for k, v in request.headers.items() if k.lower() in ("content-type", "accept")}
    async with request.app["session"].request(request.method, UPSTREAM + request.rel_url.path_qs,
                                              data=await request.read(), headers=headers) as upstream:
        response = web.StreamResponse(status=upstream.status,
                                      headers={"Content-Type": upstream.headers.get("Content-Type", "application/json")})
        await response.prepare(request)
        async for chunk in upstream.content.iter_any():
            await response.write(chunk)
        await response.write_eof()
        return response


async def open_session(app):
    app["session"] = aiohttp.ClientSession(timeout=aiohttp.ClientTimeout(total=600))


async def close_session(app):
    await app["session"].close()


app = web.Application(client_max_size=32 * 1024 * 1024)
app.on_startup.append(open_session)
app.on_cleanup.append(close_session)
app.router.add_route("*", "/{tail:.*}", handle)

if __name__ == "__main__":
    web.run_app(app, host="0.0.0.0", port=int(os.environ.get("PROXY_PORT", "8000")), print=None)
