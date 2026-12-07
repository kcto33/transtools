from __future__ import annotations

import hashlib
import json
import secrets
import sqlite3
import threading
import time
from collections import OrderedDict
from contextlib import asynccontextmanager, contextmanager
from dataclasses import dataclass, field
from pathlib import Path
from typing import Callable
from uuid import UUID

import httpx
from fastapi import FastAPI, Header, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import BaseModel, ConfigDict, Field


@dataclass(frozen=True)
class Configuration:
    database: str
    qwen_api_key: str = field(repr=False)
    youdao_app_id: str
    youdao_app_secret: str = field(repr=False)
    qwen_token_url: str = "https://dashscope.aliyuncs.com/api/v1/tokens"
    qwen_endpoint: str = "https://dashscope.aliyuncs.com/compatible-mode/v1"
    qwen_model: str = "qwen3.8-flash"
    qwen_quick_model: str | None = None
    qwen_speech_model: str = "qwen3-asr-flash"
    youdao_endpoint: str = "https://openapi.youdao.com/api"
    youdao_domain: str = "general"
    token_ttl: int = 300

    def __post_init__(self):
        if not 120 <= self.token_ttl <= 1800:
            raise ValueError("token_ttl must be between 120 and 1800 seconds")
        if not self.qwen_api_key or not self.youdao_app_id or not self.youdao_app_secret:
            raise ValueError("Provider credentials must be configured")
        for endpoint in (self.qwen_token_url, self.qwen_endpoint, self.youdao_endpoint):
            url = httpx.URL(endpoint)
            if url.scheme != "https" or not url.host or url.userinfo or url.query or url.fragment:
                raise ValueError("Provider endpoints must be plain HTTPS URLs")

    @classmethod
    def load(cls, path: str) -> Configuration:
        return cls(**json.loads(Path(path).read_text(encoding="utf-8")))

    def client_configuration(self) -> dict:
        return {
            "lookup": {
                "endpoint": self.qwen_endpoint,
                "model": self.qwen_model,
                "quick_model": self.qwen_quick_model,
                "speech_model": self.qwen_speech_model,
            },
            "translation": {
                "provider": "youdao",
                "endpoint": self.youdao_endpoint,
                "app_id": self.youdao_app_id,
                "app_secret": self.youdao_app_secret,
                "domain": self.youdao_domain,
            },
        }


def fingerprint(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


class Database:
    def __init__(self, path: str, clock: Callable[[], float] = time.time):
        self.path = path
        self.clock = clock
        Path(path).parent.mkdir(parents=True, exist_ok=True)
        with self.connect() as db:
            db.executescript("""
                CREATE TABLE IF NOT EXISTS invites (
                    id TEXT PRIMARY KEY,
                    code_hash TEXT UNIQUE NOT NULL,
                    label TEXT NOT NULL,
                    expires_at INTEGER NOT NULL,
                    device_id TEXT
                );
                CREATE TABLE IF NOT EXISTS devices (
                    id TEXT PRIMARY KEY,
                    name TEXT NOT NULL,
                    label TEXT NOT NULL,
                    token_hash TEXT UNIQUE NOT NULL,
                    enabled INTEGER NOT NULL DEFAULT 1,
                    created_at INTEGER NOT NULL,
                    last_seen INTEGER NOT NULL
                );
            """)

    @contextmanager
    def connect(self):
        db = sqlite3.connect(self.path, timeout=10)
        db.row_factory = sqlite3.Row
        try:
            with db:
                yield db
        finally:
            db.close()

    def create_invite(self, label: str, hours: int = 168) -> dict:
        if not label.strip() or not 1 <= hours <= 8760:
            raise ValueError("A label and an expiry between 1 and 8760 hours are required")
        invite = "tt-invite-" + secrets.token_urlsafe(32)
        invite_id = secrets.token_hex(8)
        expires = int(self.clock()) + hours * 3600
        with self.connect() as db:
            db.execute("INSERT INTO invites VALUES (?, ?, ?, ?, NULL)",
                       (invite_id, fingerprint(invite), label.strip()[:100], expires))
        return {"id": invite_id, "label": label, "invite_code": invite, "expires_at": expires}

    def activate(self, invite: str, device_id: str, name: str, token: str) -> None:
        now = int(self.clock())
        token_hash = fingerprint(token)
        with self.connect() as db:
            db.execute("BEGIN IMMEDIATE")
            row = db.execute("SELECT * FROM invites WHERE code_hash = ?", (fingerprint(invite),)).fetchone()
            if row is None or row["expires_at"] <= now:
                raise HTTPException(403, "invite_unavailable")
            if row["device_id"] is not None:
                previous = db.execute("SELECT * FROM devices WHERE id = ?", (device_id,)).fetchone()
                # Retrying a request after a lost response must not consume another invite.
                if (row["device_id"] == device_id and previous is not None and previous["enabled"]
                        and secrets.compare_digest(previous["token_hash"], token_hash)):
                    return
                raise HTTPException(403, "invite_unavailable")
            if db.execute("SELECT 1 FROM devices WHERE id = ? OR token_hash = ?", (device_id, token_hash)).fetchone():
                raise HTTPException(409, "device_already_registered")
            db.execute("INSERT INTO devices VALUES (?, ?, ?, ?, 1, ?, ?)",
                       (device_id, name.strip()[:80], row["label"], token_hash, now, now))
            db.execute("UPDATE invites SET device_id = ? WHERE id = ?", (device_id, row["id"]))

    def authenticate(self, token: str) -> str:
        with self.connect() as db:
            row = db.execute("SELECT id FROM devices WHERE token_hash = ? AND enabled = 1",
                             (fingerprint(token),)).fetchone()
            if row is None:
                raise HTTPException(401, "activation_required")
            db.execute("UPDATE devices SET last_seen = ? WHERE id = ?", (int(self.clock()), row["id"]))
            return row["id"]

    def set_enabled(self, device_id: str, enabled: bool) -> bool:
        with self.connect() as db:
            return db.execute("UPDATE devices SET enabled = ? WHERE id = ?", (int(enabled), device_id)).rowcount == 1

    def list_devices(self) -> list[dict]:
        with self.connect() as db:
            return [dict(row) for row in db.execute(
                "SELECT id, name, label, enabled, created_at, last_seen FROM devices ORDER BY created_at DESC")]


class RateLimiter:
    def __init__(self):
        self._lock = threading.Lock()
        self._buckets: OrderedDict[str, tuple[int, int]] = OrderedDict()

    def check(self, identity: str, limit: int) -> None:
        minute = int(time.monotonic() // 60)
        with self._lock:
            window, count = self._buckets.pop(identity, (minute, 0))
            count = count + 1 if window == minute else 1
            self._buckets[identity] = (minute, count)
            if len(self._buckets) > 4096:
                self._buckets.popitem(last=False)
            if count > limit:
                raise HTTPException(429, "rate_limited", headers={"Retry-After": "60"})


class ActivationRequest(BaseModel):
    model_config = ConfigDict(extra="forbid")
    invite_code: str = Field(pattern=r"^tt-invite-[A-Za-z0-9_-]{43}$")
    device_id: UUID
    device_name: str = Field(min_length=1, max_length=80)
    # The client generates and DPAPI-saves this before activation, making retries idempotent.
    device_token: str = Field(pattern=r"^tt-device-[A-Za-z0-9_-]{43}$")


def create_app(config: Configuration, *, upstream: httpx.Client | None = None,
               clock: Callable[[], float] = time.time) -> FastAPI:
    db = Database(config.database, clock)
    limiter = RateLimiter()
    client = upstream or httpx.Client(timeout=15, follow_redirects=False)

    @asynccontextmanager
    async def lifespan(_app):
        try:
            yield
        finally:
            if upstream is None:
                client.close()

    app = FastAPI(docs_url=None, redoc_url=None, openapi_url=None, lifespan=lifespan)
    cache: dict[str, tuple[str, int]] = {}
    issue_lock = threading.Lock()
    app.state.database = db

    @app.middleware("http")
    async def protect_responses(request: Request, call_next):
        try:
            length = int(request.headers.get("content-length", "0") or "0")
        except ValueError:
            return JSONResponse({"detail": "invalid_request"}, status_code=400)
        if length > 8192:
            response = JSONResponse({"detail": "request_too_large"}, status_code=413)
        else:
            response = await call_next(request)
        response.headers["Cache-Control"] = "no-store"
        response.headers["Pragma"] = "no-cache"
        response.headers["X-Content-Type-Options"] = "nosniff"
        return response

    @app.exception_handler(RequestValidationError)
    async def validation_error(_request, _error):
        # Validation errors normally echo input fields, which can include activation secrets.
        return JSONResponse({"detail": "invalid_request"}, status_code=422)

    @app.exception_handler(sqlite3.Error)
    async def database_error(_request, _error):
        return JSONResponse({"detail": "service_unavailable"}, status_code=503)

    def authenticate(authorization: str | None) -> str:
        if not authorization or not authorization.startswith("Bearer tt-device-") or len(authorization) != 60:
            raise HTTPException(401, "activation_required")
        return db.authenticate(authorization[7:])

    @app.get("/healthz")
    def health():
        return {"status": "ok"}

    @app.post("/v1/activate")
    def activate(body: ActivationRequest, request: Request):
        limiter.check("activate:" + fingerprint(request.client.host if request.client else "unknown"), 10)
        db.activate(body.invite_code, str(body.device_id), body.device_name, body.device_token)
        return {"device_id": str(body.device_id), "configuration": config.client_configuration()}

    @app.get("/v1/configuration")
    def configuration(authorization: str | None = Header(default=None)):
        device_id = authenticate(authorization)
        limiter.check("configuration:" + device_id, 10)
        return config.client_configuration()

    @app.get("/v1/credentials")
    def credentials(authorization: str | None = Header(default=None)):
        device_id = authenticate(authorization)
        limiter.check("credentials:" + device_id, 20)
        # These are low-volume refreshes. Serialize issuance to collapse concurrent refreshes.
        with issue_lock:
            cached = cache.get(device_id)
            if cached is not None and cached[1] > clock() + 90:
                return {"token": cached[0], "expires_at": cached[1], "lookup": config.client_configuration()["lookup"]}
            try:
                response = client.post(config.qwen_token_url, params={"expire_in_seconds": config.token_ttl},
                                       headers={"Authorization": "Bearer " + config.qwen_api_key})
                response.raise_for_status()
                payload = response.json()
                token, expires = payload["token"], int(payload["expires_at"])
                if not isinstance(token, str) or not token.startswith("st-") or not clock() + 30 < expires <= clock() + config.token_ttl + 30:
                    raise ValueError("invalid temporary credentials")
            except (httpx.HTTPError, ValueError, TypeError, KeyError):
                # Upstream bodies and exceptions can contain sensitive information. Never relay them.
                raise HTTPException(503, "credentials_unavailable") from None
            cache[device_id] = (token, expires)
            return {"token": token, "expires_at": expires, "lookup": config.client_configuration()["lookup"]}

    return app
