#!/usr/bin/env python3
"""Real HTTPS gateway acceptance. Explicitly disposable synthetic accounts only.

No provider credential access, no disabling TLS checks, no destructive user-data
operations. Unique run directory is retained for evidence/fixture teardown.
This is NOT a fake gateway. Nonzero exit for failed or missing checks.
"""
import concurrent.futures
import hashlib
import json
import os
import ssl
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

LIMIT = 8 * 1024 * 1024
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None

def required(name):
    value = os.environ.get(name)
    if not value:
        raise RuntimeError("Required fixture environment missing: " + name)
    return value

def origin(value):
    u = urllib.parse.urlsplit(value)
    if u.scheme != "https" or not u.hostname or u.username or u.password or u.path not in ("", "/") or u.query or u.fragment:
        raise RuntimeError("Fixture must have an authenticated HTTPS origin")
    return value.rstrip("/")

class Client:
    def __init__(self, base, token):
        self.base = base
        self.token = token
        self.opener = urllib.request.build_opener(
            urllib.request.HTTPSHandler(context=ssl.create_default_context()), NoRedirect()
        )
    def call(self, method, path, body=None, *, headers=None, expect=(200,), binary=False, timeout=120):
        if not path.startswith("/api/v1/") or "\r" in path or "\n" in path:
            raise RuntimeError("Unsafe fixture request")
        h = {"Authorization": "Bearer " + self.token, "Cache-Control": "no-store", "Accept-Encoding": "identity"}
        h.update(headers or {})
        if isinstance(body, (dict, list)):
            body = json.dumps(body).encode()
            h["Content-Type"] = "application/json"
        request = urllib.request.Request(self.base + path, data=body, headers=h, method=method)
        try:
            response = self.opener.open(request, timeout=timeout)
        except urllib.error.HTTPError as e:
            response = e
        with response:
            if response.status not in expect:
                raise RuntimeError("Unexpected status " + str(response.status) + " for " + method + " " + path.split("?")[0])
            if response.status >= 400:
                return response.status, response.headers, None
            data = response.read((LIMIT if binary else 1024 * 1024) + 1)
            if len(data) > (LIMIT if binary else 1024 * 1024):
                raise RuntimeError("Unexpected response length")
            return response.status, response.headers, data if binary else json.loads(data) if data else None
    def get(self, path, **kwargs):
        return self.call("GET", path, **kwargs)[2]
    def post(self, path, body=None, key=None, **kwargs):
        return self.call("POST", path, body, headers={"Idempotency-Key": key or str(uuid.uuid4())}, **kwargs)[2]
    def chunk(self, upload, offset, data, expect=(200,)):
        return self.call("PUT", "/api/v1/files/uploads/" + upload, data,
                         headers={"Content-Type": "application/octet-stream", "Upload-Offset": str(offset),
                                  "Content-Length": str(len(data))}, expect=expect)[2]

def q(path, **params):
    return path + "?" + urllib.parse.urlencode({k: v for k, v in params.items() if v is not None})

def require(test, message):
    if not test:
        raise RuntimeError(message)

def verify_scope(client, expected_user, expected_server):
    me = client.get("/api/v1/auth/me")
    server = client.get("/api/v1/server")
    require(me["userId"] == expected_user and server["id"] == expected_server and not me["disabled"],
            "Fixture session identity mismatch")
    require(me["username"].startswith("marb-test-"), "Refusing non-synthetic user")
    return me

def run():
    require(required("MARB_DISPOSABLE_FIXTURE") == "YES", "Disposable fixture required")
    base = origin(required("MARB_TEST_ORIGIN"))
    server = required("MARB_TEST_SERVER_ID")
    a = Client(base, required("MARB_TEST_TOKEN_A"))
    b = Client(base, required("MARB_TEST_TOKEN_B"))
    uid_a = required("MARB_TEST_USER_A")
    uid_b = required("MARB_TEST_USER_B")
    require(uid_a != uid_b, "Two distinct fixture accounts required")
    ma = verify_scope(a, uid_a, server)
    mb = verify_scope(b, uid_b, server)
    require(ma["householdId"] == mb["householdId"], "Same-household fixture required to test isolation")
    root = "/api/v1/files"
    upload_root = root + "/uploads"
    label = "marb-test-" + uuid.uuid4().hex
    results = {}
    def passed(name):
        results[name] = "PASS"
        print("PASS " + name, flush=True)
    folder_key = str(uuid.uuid4())
    folder = a.post(root + "/folders", {"folder": None, "name": label}, folder_key)
    replay = a.post(root + "/folders", {"folder": None, "name": label}, folder_key)
    require(folder["id"] == replay["id"] and folder["directory"], "Folder idempotency failed")
    loc = folder["locator"]
    passed("folder-create-and-replay")
    b.call("GET", q(root, folder=loc), expect=(403,404))
    passed("same-household-private-folder-isolation")
    content = (b"Marb deterministic qualification data\n" * 4096) + b"\x00\xff"
    checksum = hashlib.sha256(content).hexdigest()
    request = {"folder": loc, "name": "resume.bin", "sizeBytes": len(content), "sha256": checksum}
    key = str(uuid.uuid4())
    state = a.post(upload_root, request, key)
    ident = state["id"]
    require(state["receivedBytes"] == 0 and state["state"] == "receiving", "Upload did not start")
    first = content[:4096]
    a.chunk(ident, 0, first)
    a.chunk(ident, 0, first)
    a.chunk(ident, 0, bytes(len(first)), expect=(409,))
    a.chunk(ident, len(first)+1, b"x", expect=(409,))
    # New HTTP client simulates loss of process/connection, not just chunk retry.
    a = Client(base, required("MARB_TEST_TOKEN_A"))
    state = a.get(upload_root + "/" + ident)
    require(state["receivedBytes"] == len(first), "Durable offset lost")
    require(a.post(upload_root, request, key)["id"] == ident, "Idempotent begin failed")
    b.call("GET", upload_root + "/" + ident, expect=(403,404))
    a.chunk(ident, len(first), content[len(first):])
    state = a.post(upload_root + "/" + ident + "/complete", timeout=3600)
    require(state["state"] == "complete" and state["receivedBytes"] == len(content), "Upload not verified")
    f = state["file"]
    require(a.post(upload_root + "/" + ident + "/complete", timeout=3600)["file"]["id"] == f["id"], "Finalization replay failed")
    passed("interrupted-resume-replay-checksum")
    path = q(root + "/content", locator=f["locator"])
    b.call("GET", path, expect=(403,404))
    passed("private-file-and-upload-isolation")
    _, h, data = a.call("GET", path, headers={"If-Match": f["etag"]}, binary=True)
    require(hashlib.sha256(data).hexdigest() == checksum and h.get("ETag") == f["etag"], "Full download mismatch")
    _, h, data = a.call("GET", path, headers={"Range": "bytes=10-29", "If-Match": f["etag"]}, expect=(206,), binary=True)
    require(data == content[10:30] and h.get("Content-Range") == "bytes 10-29/" + str(len(content)), "Range mismatch")
    a.call("GET", path, headers={"Range":"bytes="+str(len(content)+10)+"-"}, expect=(416,), binary=True)
    a.call("GET", path, headers={"If-Match":'"stale"'}, expect=(409,))
    passed("range-and-stale-version")
    copy = a.post(root + "/copy", {"locator":f["locator"], "folder":loc, "name":"copy.bin","etag":f["etag"]}, timeout=3600)
    require(copy["state"] == "complete" and copy["file"]["id"] != f["id"], "Copy did not create independent object")
    data = a.call("GET", q(root + "/content", locator=copy["file"]["locator"]), binary=True)[2]
    require(hashlib.sha256(data).hexdigest() == checksum, "Copy content mismatch")
    moved = a.post(root + "/move", {"locator": copy["file"]["locator"], "folder":loc,"name":"renamed.bin","etag":copy["file"]["etag"]})
    require(moved["id"] == copy["file"]["id"] and moved["name"] == "renamed.bin", "Rename identity mismatch")
    a.call("POST", root + "/move", {"locator":f["locator"], "folder":loc, "name":"renamed.bin","etag":f["etag"]},
           headers={"Idempotency-Key":str(uuid.uuid4())}, expect=(409,))
    found = a.get(q(root + "/search", folder=loc, q="renamed"))
    require(any(x["id"] == moved["id"] for x in found["items"]), "Search did not return renamed object")
    passed("copy-rename-no-overwrite-search")
    require(f.get("assetId"), "Canonical asset ID missing from completed upload")
    shared = root + "/shared/" + uid_a + "/" + f["assetId"]
    b.call("GET", shared, expect=(403,404))
    b.call("GET", shared+"/content", expect=(403,404))
    grants = []
    try:
        for operation in ("files.read", "files.download"):
            grant = a.post("/api/v1/shares", {"resourceId":f["assetId"], "granteeId":uid_b, "operation":operation,"lifetimeMinutes":10})
            grants.append(grant["id"])
        info = b.get(shared)
        require(info["assetId"] == f["assetId"] and info["sizeBytes"] == len(content), "Shared metadata mismatch")
        require(hashlib.sha256(b.call("GET",shared+"/content",binary=True)[2]).hexdigest()==checksum, "Shared content mismatch")
        b.call("GET", path, expect=(403,404))
        a.call("DELETE","/api/v1/shares/"+grants[1],expect=(204,))
        b.call("GET",shared+"/content",expect=(403,404))
        b.get(shared)
        a.call("DELETE","/api/v1/shares/"+grants[0],expect=(204,))
        b.call("GET",shared,expect=(403,404))
        grants.clear()
        passed("gateway-share-revocation")
    finally:
        for grant_id in grants:
            a.call("DELETE","/api/v1/shares/"+grant_id,expect=(204,404))
    a.call("POST",root+"/trash",{"locator":f["locator"],"etag":'"stale"'},
           headers={"Idempotency-Key":str(uuid.uuid4())},expect=(409,))
    trash_key=str(uuid.uuid4())
    trash=a.post(root+"/trash",{"locator":f["locator"],"etag":f["etag"]},trash_key)
    require(trash["state"]=="trashed" and trash["sizeBytes"]==len(content),"Recycle receipt mismatch")
    require(a.post(root+"/trash",{"locator":f["locator"],"etag":f["etag"]},trash_key)["id"]==trash["id"],"Recycle replay mismatch")
    a.call("GET",path,expect=(404,409))
    require(not any(x["id"]==f["id"] for x in a.get(q(root,folder=loc))["items"]),"Recycled file still visible")
    require(any(x["id"]==trash["id"] for x in a.get(root+"/trash")["items"]),"Recycle listing missing")
    b.call("POST",root+"/trash/"+trash["id"]+"/restore",expect=(403,404))
    restored=a.post(root+"/trash/"+trash["id"]+"/restore")
    require(restored["id"]==f["id"] and restored["assetId"]==f["assetId"],"Restore identity mismatch")
    require(hashlib.sha256(a.call("GET",q(root+"/content",locator=restored["locator"]),binary=True)[2]).hexdigest()==checksum,"Restore bytes mismatch")
    require(a.post(root+"/trash/"+trash["id"]+"/restore")["id"]==f["id"],"Restore replay mismatch")
    f=restored
    passed("gateway-trash-restore")
    child=a.post(root+"/folders",{"folder":loc,"name":"move-folder"})
    child_copy=a.post(root+"/copy",{"locator":f["locator"],"folder":child["locator"],"name":"inside.bin","etag":f["etag"]},timeout=3600)
    require(child_copy["state"]=="complete","Folder fixture copy failed")
    child=next(x for x in a.get(q(root,folder=loc))["items"] if x["id"]==child["id"])
    renamed=a.post(root+"/move",{"locator":child["locator"],"folder":loc,"name":"moved-folder","etag":child["etag"]})
    require(renamed["id"]==child["id"] and renamed["directory"],"Folder move identity mismatch")
    nested=a.get(q(root,folder=renamed["locator"]))["items"]
    require(any(x["id"]==child_copy["file"]["id"] for x in nested),"Folder move lost descendant")
    passed("folder-move-with-descendant")
    versions=a.get(q(root+"/versions",locator=f["locator"]))
    require(isinstance(versions,list),"Invalid historical version list")
    version_locator=os.environ.get("MARB_TEST_VERSIONED_FILE_LOCATOR")
    expected_version_hash=os.environ.get("MARB_TEST_VERSION_SHA256")
    if version_locator and expected_version_hash:
        entries=a.get(q(root+"/versions",locator=version_locator))
        require(len(entries)>0,"Seeded historical version missing")
        recovered=a.post(root+"/versions/recover",{"locator":entries[0]["locator"],"folder":loc,"name":"historical.bin"},timeout=3600)
        require(recovered["state"]=="complete","Historical recovery incomplete")
        require(hashlib.sha256(a.call("GET",q(root+"/content",locator=recovered["file"]["locator"]),binary=True)[2]).hexdigest()==expected_version_hash,"Historical bytes mismatch")
        passed("gateway-version-restore-as-copy")
    else:
        results["gateway-version-restore-as-copy"]="BLOCKED: seeded historical version fixture required"
    bad = a.post(upload_root, {"folder":loc,"name":"bad.bin","sizeBytes":3,"sha256":"0"*64})
    a.chunk(bad["id"], 0, b"bad")
    a.call("POST", upload_root + "/" + bad["id"] + "/complete", expect=(409,), timeout=3600)
    a.call("DELETE", upload_root + "/" + bad["id"])
    require(not any(x["name"]=="bad.bin" for x in a.get(q(root,folder=loc))["items"]), "Bad file became visible")
    passed("checksum-rejection-and-cancellation")
    a.call("POST", upload_root, {"folder":loc,"name":"too-big.bin","sizeBytes":68719476737,"sha256":"0"*64},
           headers={"Idempotency-Key":str(uuid.uuid4())}, expect=(413,))
    a.call("POST", root + "/folders", {"folder":loc,"name":"../escape"}, headers={"Idempotency-Key":str(uuid.uuid4())}, expect=(400,))
    passed("oversize-and-traversal")
    # A separate fixture should be provisioned so that only one of these paired
    # reservations fits (including spool/temp). Never infer a quota race pass.
    quota_size = os.environ.get("MARB_TEST_QUOTA_RACE_BYTES")
    if quota_size:
        size = int(quota_size)
        require(0 < size <= 67108864, "Quota race fixture size outside bounds")
        def reserve(n):
            return a.call("POST", upload_root, {"folder":loc,"name":"quota-"+str(n)+".bin","sizeBytes":size,"sha256":"a"*64},
                          headers={"Idempotency-Key":str(uuid.uuid4())},expect=(200,409,413,429,507))
        with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
            replies = list(pool.map(reserve, (1,2)))
        accepted = [v for code, _, v in replies if code == 200]
        try:
            require(len(accepted)==1, "Quota race fixture did not enforce exactly one reservation")
            passed("quota-race")
        finally:
            for v in accepted:
                a.call("DELETE", upload_root+"/"+v["id"])
    else:
        results["quota-race"] = "BLOCKED: fixture limit not supplied"
    # Client integration still requires actual browser/device qualification.
    results["authenticated-web-mobile"] = "BLOCKED: requires integrated client runtime"
    print(json.dumps({"fixture":label,"results":results},indent=2))
    return 0 if all(v == "PASS" for v in results.values()) else 2

if __name__ == "__main__":
    try:
        sys.exit(run())
    except Exception as e:
        # Never log provider credentials, tokens, private response bodies or URLs.
        print("FAIL: " + str(e) if isinstance(e, RuntimeError) else "FAIL: "+type(e).__name__, file=sys.stderr)
        sys.exit(1)
