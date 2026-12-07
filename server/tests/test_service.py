import secrets
from concurrent.futures import ThreadPoolExecutor
from uuid import uuid4

import httpx
import pytest
from fastapi.testclient import TestClient

from auth_service.service import Configuration, create_app


@pytest.fixture
def service(tmp_path):
    now = [1_800_000_000]
    calls = []

    def upstream(request):
        calls.append(request)
        assert request.headers["Authorization"] == "Bearer owner-key-for-test"
        assert request.url.params["expire_in_seconds"] == "300"
        return httpx.Response(200, json={"token": "st-test-credential", "expires_at": now[0] + 300})

    config = Configuration(str(tmp_path / "access.sqlite3"), "owner-key-for-test", "test-app", "translation-for-test")
    app = create_app(config, upstream=httpx.Client(transport=httpx.MockTransport(upstream)), clock=lambda: now[0])
    with TestClient(app) as client:
        yield client, app.state.database, calls, now, config


def activate(client, db, *, invite=None, device_id=None, token=None):
    body = {
        "invite_code": invite or db.create_invite("friend")["invite_code"],
        "device_id": device_id or str(uuid4()),
        "device_name": "Friend's computer",
        "device_token": token or "tt-device-" + secrets.token_urlsafe(32),
    }
    response = client.post("/v1/activate", json=body)
    return body, response


def test_public_and_unauthorized_endpoints_do_not_expose_credentials(service):
    client, *_ = service
    assert client.get("/healthz").json() == {"status": "ok"}
    assert client.get("/docs").status_code == 404
    for endpoint in ("/v1/configuration", "/v1/credentials"):
        response = client.get(endpoint)
        assert response.status_code == 401
        assert "owner-key" not in response.text
        assert "translation-for-test" not in response.text
        assert response.headers["Cache-Control"] == "no-store"


def test_invites_bind_to_one_device_and_activation_retries_are_idempotent(service):
    client, db, *_ = service
    body, response = activate(client, db)
    assert response.status_code == 200
    assert response.json()["configuration"]["translation"]["app_secret"] == "translation-for-test"
    assert "owner-key" not in response.text
    assert client.post("/v1/activate", json=body).status_code == 200
    _, other = activate(client, db, invite=body["invite_code"])
    assert other.status_code == 403
    with open(db.path, "rb") as stored:
        contents = stored.read()
    assert body["invite_code"].encode() not in contents
    assert body["device_token"].encode() not in contents


def test_expired_invite_is_rejected(service):
    client, db, _, now, _ = service
    invite = db.create_invite("expired", hours=1)
    now[0] += 3601
    _, response = activate(client, db, invite=invite["invite_code"])
    assert response.status_code == 403


def test_concurrent_redemption_cannot_share_an_invite(service):
    client, db, *_ = service
    invite = db.create_invite("one person")["invite_code"]
    with ThreadPoolExecutor(max_workers=2) as workers:
        responses = list(workers.map(lambda _: activate(client, db, invite=invite)[1].status_code, range(2)))
    assert sorted(responses) == [200, 403]


def test_temporary_credentials_cache_refresh_and_device_revocation(service):
    client, db, calls, now, _ = service
    body, response = activate(client, db)
    assert response.status_code == 200
    headers = {"Authorization": "Bearer " + body["device_token"]}
    first = client.get("/v1/credentials", headers=headers)
    second = client.get("/v1/credentials", headers=headers)
    assert first.json() == second.json()
    assert len(calls) == 1
    now[0] += 220
    assert client.get("/v1/credentials", headers=headers).status_code == 200
    assert len(calls) == 2
    assert db.set_enabled(body["device_id"], False)
    assert client.get("/v1/credentials", headers=headers).status_code == 401
    assert client.get("/v1/configuration", headers=headers).status_code == 401
    assert len(calls) == 2


def test_upstream_error_bodies_are_redacted(tmp_path):
    config = Configuration(str(tmp_path / "access.sqlite3"), "test-owner", "app", "test-translation")
    upstream = httpx.Client(transport=httpx.MockTransport(
        lambda _: httpx.Response(401, text="owner API key and other sensitive diagnostics")))
    app = create_app(config, upstream=upstream)
    with TestClient(app) as client:
        body, _ = activate(client, app.state.database)
        response = client.get("/v1/credentials", headers={"Authorization": "Bearer " + body["device_token"]})
        assert response.status_code == 503
        assert response.json() == {"detail": "credentials_unavailable"}


def test_request_errors_do_not_echo_device_secrets_and_requests_are_bounded(service):
    client, db, *_ = service
    body, _ = activate(client, db)
    body["device_name"] = "x" * 81
    response = client.post("/v1/activate", json=body)
    assert response.status_code == 422
    assert body["device_token"] not in response.text
    assert client.post("/v1/activate", content="x" * 8193).status_code == 413


def test_activation_attempts_are_rate_limited(service):
    client, db, *_ = service
    for _ in range(10):
        _, response = activate(client, db, invite="tt-invite-" + "a" * 43)
        assert response.status_code == 403
    _, response = activate(client, db)
    assert response.status_code == 429
    assert response.headers["Retry-After"] == "60"


def test_configuration_rejects_insecure_upstream_or_invalid_lifetime(tmp_path):
    for options in ({"qwen_token_url": "http://example.test/tokens"}, {"token_ttl": 1801}):
        with pytest.raises(ValueError):
            Configuration(str(tmp_path / "unused.sqlite3"), "key", "app", "secret", **options)
