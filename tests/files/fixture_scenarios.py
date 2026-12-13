"""Lane 05 scenarios for lane 12's disposable, actual Nextcloud gateway fixture.

Use its authenticated GatewayClient, actual fixture sessions and protected TLS.
This module does not provision a second gateway, identity store, quota ledger,
provider, or container. It never accesses real household data.
"""
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
import hashlib
import os
import urllib.parse
import uuid

CHUNK = 4 * 1024 * 1024
SIZE = 5 * 1024 * 1024 + 37
ROOT = "/api/v1/files"


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def key():
    return str(uuid.uuid4())


def content_path(locator):
    return ROOT + "/content?" + urllib.parse.urlencode({"locator": locator})


def scope(client, session, server_id):
    token = session["accessToken"]
    me = client.call("GET", "/api/v1/auth/me", token)[2]
    server = client.call("GET", "/api/v1/server", token)[2]
    require(str(uuid.UUID(me["userId"])) == session["userId"] and
            me["householdId"] == session["householdId"] and
            me["username"].startswith("marb-test-") and not me["disabled"] and
            str(uuid.UUID(server["id"])) == str(uuid.UUID(server_id)),
            "Disposable session identity mismatch")
    return me


def ensure_fixture(client, a, b, server_id):
    require(os.environ.get("MARB_NEXTCLOUD_FIXTURE") == "1" and
            os.environ.get("MARB_CI_EPHEMERAL_DB") == "1", "Disposable fixture only")
    owner, member = scope(client, a, server_id), scope(client, b, server_id)
    require(owner["role"] == "admin" and owner["householdId"] == member["householdId"] and
            owner["userId"] != member["userId"], "Expected separate disposable private scopes")


def quota(client, token):
    value = client.call("GET", "/api/v1/quotas", token)[2]
    require(value["enforcementAvailable"] is True, "Real quota enforcement unavailable")
    return value


def change_limit(client, token, user_id, limit):
    client.call("PUT", "/api/v1/quotas/users/" + user_id + "/limit", token,
                {"limitBytes": limit}, expect=(204,))


def chunk(client, path, token, offset, data, expect=(200,)):
    return client.call("PUT", path, token, data,
                       {"Content-Type": "application/octet-stream", "Upload-Offset": str(offset)},
                       expect=expect)[2]


@dataclass(frozen=True)
class UploadIntent:
    server_id: str
    owner_id: str
    member_id: str
    name: str
    request_key: str
    upload_id: str
    digest: str
    prior_original: int
    data: bytes = field(repr=False)

    def request(self):
        return {"folder": None, "name": self.name, "sizeBytes": len(self.data), "sha256": self.digest}

    @property
    def path(self):
        return ROOT + "/uploads/" + self.upload_id


def begin_large_upload(client, a, b, server_id):
    """Persist a real 4 MiB chunk, then return an intent for gateway restart/resume."""
    ensure_fixture(client, a, b, server_id)
    ta, tb = a["accessToken"], b["accessToken"]
    prior = quota(client, ta)
    require(prior["reservedBytes"] == 0 and prior["temporaryBytes"] == 0,
            "Fixture must begin without unsettled transfer holds")
    change_limit(client, ta, a["userId"], prior["originalBytes"] + 64 * 1024 * 1024)
    pattern = bytes(range(256))
    data = (pattern * ((SIZE + 255) // 256))[:SIZE]
    digest = hashlib.sha256(data).hexdigest()
    name, request_key = "marb-test-large-" + uuid.uuid4().hex + ".bin", key()
    request = {"folder": None, "name": name, "sizeBytes": SIZE, "sha256": digest}
    created = client.call("POST", ROOT + "/uploads", ta, request, {"Idempotency-Key": request_key})[2]
    require(created["state"] == "receiving" and created["receivedBytes"] == 0 and
            created["chunkBytes"] >= CHUNK, "Invalid upload admission")
    intent = UploadIntent(server_id, a["userId"], b["userId"], name, request_key, created["id"],
                          digest, prior["originalBytes"], data)
    require(chunk(client, intent.path, ta, 0, data[:CHUNK])["receivedBytes"] == CHUNK,
            "Canonical gateway rejected or failed to retain a full client chunk")
    require(chunk(client, intent.path, ta, 0, data[:CHUNK])["receivedBytes"] == CHUNK,
            "Exact repeated chunk advanced offset")
    chunk(client, intent.path, ta, 0, b"z", expect=(409,))
    chunk(client, intent.path, ta, CHUNK + 1, b"x", expect=(409,))
    client.call("GET", intent.path, tb, expect=(403, 404))
    listing = client.call("GET", ROOT + "/uploads?limit=100", ta)[2]
    require(any(x["id"] == intent.upload_id and x["receivedBytes"] == CHUNK for x in listing["items"]),
            "Durable recovery list did not expose the known transfer")
    return intent


def finish_large_upload(client, a, b, intent):
    """Call after a real process restart to qualify restart durability."""
    ensure_fixture(client, a, b, intent.server_id)
    require(a["userId"] == intent.owner_id and b["userId"] == intent.member_id,
            "Upload resumed under different scope")
    ta = a["accessToken"]
    state = client.call("GET", intent.path, ta)[2]
    require(state["receivedBytes"] == CHUNK and state["state"] == "receiving", "Durable offset changed")
    replay = client.call("POST", ROOT + "/uploads", ta, intent.request(), {"Idempotency-Key": intent.request_key})[2]
    require(replay["id"] == intent.upload_id and replay["receivedBytes"] == CHUNK,
            "Upload idempotency replay changed")
    chunk(client, intent.path, ta, CHUNK, intent.data[CHUNK:])
    result = client.call("POST", intent.path + "/complete", ta)[2]
    require(result["state"] == "complete" and result["receivedBytes"] == SIZE, "Provider commit incomplete")
    entry = result["file"]
    require(entry["name"] == intent.name and entry["sizeBytes"] == SIZE and entry["assetId"],
            "Invalid committed file/catalog identity")
    confirmed = client.call("POST", intent.path + "/complete", ta)[2]
    require(confirmed["file"]["id"] == entry["id"], "Finalization replay changed identity")
    verify_bytes(client, content_path(entry["locator"]), ta, entry["etag"], intent)
    used = quota(client, ta)
    require(used["originalBytes"] == intent.prior_original + SIZE and used["reservedBytes"] == 0 and
            used["temporaryBytes"] == 0, "Quota did not commit exactly once")
    return entry


def verify_bytes(client, path, token, etag, intent):
    _, _, body = client.call("GET", path, token, headers={"If-Match": etag}, binary=True)
    require(len(body) == SIZE and hashlib.sha256(body).hexdigest() == intent.digest, "Provider bytes differ")
    _, _, part = client.call("GET", path, token, headers={"If-Match": etag, "Range": "bytes=10-29"},
                             expect=(206,), binary=True)
    require(part == intent.data[10:30], "Provider range differs")


def qualify_grants_and_recycle(client, a, b, intent, entry):
    ensure_fixture(client, a, b, intent.server_id)
    ta, tb = a["accessToken"], b["accessToken"]
    path = content_path(entry["locator"])
    shared = ROOT + "/shared/" + a["userId"] + "/" + entry["assetId"]
    client.call("GET", path, tb, expect=(403, 404))
    client.call("GET", shared, tb, expect=(403, 404))
    grants = []
    try:
        for operation in ("files.read", "files.download"):
            g = client.call("POST", "/api/v1/shares", ta,
                            {"resourceId": entry["assetId"], "granteeId": b["userId"],
                             "operation": operation, "lifetimeMinutes": 10}, {"Idempotency-Key": key()})[2]
            grants.append(g["id"])
        require(client.call("GET", shared, tb)[2]["assetId"] == entry["assetId"], "Shared canonical ID differs")
        verify_bytes(client, shared + "/content", tb, entry["etag"], intent)
        client.call("DELETE", "/api/v1/shares/" + grants.pop(), ta, expect=(204,))
        client.call("GET", shared + "/content", tb, expect=(403, 404))
        client.call("GET", shared, tb)
        client.call("DELETE", "/api/v1/shares/" + grants.pop(), ta, expect=(204,))
        client.call("GET", shared, tb, expect=(403, 404))
    finally:
        for grant in grants:
            client.call("DELETE", "/api/v1/shares/" + grant, ta, expect=(204,))
    before = quota(client, ta)["originalBytes"]
    client.call("POST", ROOT + "/trash", ta, {"locator": entry["locator"], "etag": '"stale"'},
                {"Idempotency-Key": key()}, expect=(409,))
    body = {"locator": entry["locator"], "etag": entry["etag"]}
    trash_key = key()
    recycled = client.call("POST", ROOT + "/trash", ta, body, {"Idempotency-Key": trash_key})[2]
    require(recycled["state"] == "trashed", "Recycle outcome not confirmed")
    require(client.call("POST", ROOT + "/trash", ta, body, {"Idempotency-Key": trash_key})[2]["id"] == recycled["id"],
            "Recycle replay changed identity")
    require(quota(client, ta)["originalBytes"] == before, "Recycle incorrectly released retained bytes")
    client.call("GET", path, ta, expect=(404, 409))
    restore = ROOT + "/trash/" + recycled["id"] + "/restore"
    client.call("POST", restore, tb, expect=(403, 404))
    restored = client.call("POST", restore, ta)[2]
    require(restored["id"] == entry["id"] and restored["assetId"] == entry["assetId"], "Restore identity changed")
    verify_bytes(client, content_path(restored["locator"]), ta, restored["etag"], intent)
    require(quota(client, ta)["originalBytes"] == before, "Restore double charged bytes")
    return {"grantRevocation": "PASS", "managedRecycleRestore": "PASS"}


def qualify_quota_race(client, a, b, server_id):
    ensure_fixture(client, a, b, server_id)
    ta, tb = a["accessToken"], b["accessToken"]
    initial = quota(client, tb)
    require(initial["originalBytes"] == initial["temporaryBytes"] == initial["reservedBytes"] == 0,
            "Quota race requires empty disposable second account")
    change_limit(client, ta, b["userId"], 2048)
    digest = hashlib.sha256(bytes(1024)).hexdigest()
    def reserve(index):
        return client.call("POST", ROOT + "/uploads", tb,
                           {"folder": None, "name": "race-" + str(index) + "-" + uuid.uuid4().hex + ".bin",
                            "sizeBytes": 1024, "sha256": digest}, {"Idempotency-Key": key()}, expect=(200, 429))
    with ThreadPoolExecutor(max_workers=2) as pool:
        results = list(pool.map(reserve, (1, 2)))
    accepted = [body for status, _, body in results if status == 200]
    try:
        require(len(accepted) == 1 and sum(status == 429 for status, _, _ in results) == 1,
                "Concurrent pair of holds did not enforce exactly one admission")
        require(quota(client, tb)["reservedBytes"] == 2048, "Paired reservation total differs")
    finally:
        for upload in accepted:
            client.call("DELETE", ROOT + "/uploads/" + upload["id"], tb)
    require(quota(client, tb)["reservedBytes"] == 0, "Known cancelled transfer retained quota")
    return {"quotaRace": "PASS"}
