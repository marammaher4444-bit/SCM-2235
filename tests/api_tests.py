#!/usr/bin/env python3
"""
SCM-2235 end-to-end tests (REST, business rules, SOAP, WebSocket, JWT, roles, gRPC failure).

Usage (Service A already running, Service B reachable from Service A):
  python tests/api_tests.py --base http://localhost:8081
  python tests/api_tests.py --base http://localhost:8081 --phase grpc-down    # after stopping Service B

The JWT secret is taken from --secret, or env Jwt__Secret / JWT_SECRET, or the local .env file.
Requires: Python 3.9+ and `pip install websockets`.
"""
import argparse, asyncio, base64, hashlib, hmac, json, os, re, sys, time
import urllib.request, urllib.error

ISS, AUD = "SCM-2235", "SCM-2235-Clients"
R1, R2 = "2235-R1", "2235-R2"
TOTAL = {"2235-R1": 2255, "2235-R2": 2260, "2235-R3": 2265}

results = []


def check(name, cond, detail=""):
    results.append(bool(cond))
    print(("PASS  " if cond else "FAIL  ") + name + (f"   [{detail}]" if detail and not cond else ""))


# ---------------------------------------------------------------- JWT helper
def b64(b):
    return base64.urlsafe_b64encode(b).rstrip(b"=").decode()


def make_token(secret, role="User", iss=ISS, aud=AUD, ttl=3600, sub="SCM_User"):
    now = int(time.time())
    header = b64(json.dumps({"alg": "HS256", "typ": "JWT"}).encode())
    payload = b64(json.dumps({"sub": sub, "name": sub, "role": role, "iss": iss,
                              "aud": aud, "nbf": now - 10, "exp": now + ttl}).encode())
    sig = hmac.new(secret.encode(), f"{header}.{payload}".encode(), hashlib.sha256).digest()
    return f"{header}.{payload}.{b64(sig)}"


def load_secret(arg):
    if arg:
        return arg
    for k in ("Jwt__Secret", "JWT_SECRET"):
        if os.environ.get(k):
            return os.environ[k]
    env = os.path.join(os.path.dirname(__file__), "..", ".env")
    if os.path.exists(env):
        for line in open(env, encoding="utf-8"):
            if line.startswith("JWT_SECRET="):
                return line.strip().split("=", 1)[1]
    sys.exit("JWT secret not found (use --secret or set JWT_SECRET)")


# ---------------------------------------------------------------- HTTP helpers
def http(base, method, path, body=None, token=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(base + path, data=data, method=method)
    req.add_header("Content-Type", "application/json")
    if token:
        req.add_header("Authorization", "Bearer " + token)
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            raw = r.read().decode()
            return r.status, (json.loads(raw) if raw.strip().startswith(("{", "[")) else raw)
    except urllib.error.HTTPError as e:
        raw = e.read().decode()
        try:
            return e.code, json.loads(raw)
        except Exception:
            return e.code, raw
    except Exception as e:  # connection problems
        return 0, str(e)


SOAP_NS = "http://tempuri.org/"
SOAP_ACTION = '"http://tempuri.org/IAvailabilitySoap/GetAvailability"'


def soap_availability(base, resource_id):
    xml = ('<?xml version="1.0" encoding="utf-8"?>'
           '<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body>'
           f'<GetAvailability xmlns="{SOAP_NS}"><resourceId>{resource_id}</resourceId></GetAvailability>'
           '</s:Body></s:Envelope>')
    req = urllib.request.Request(base + "/Soap/Availability", data=xml.encode(), method="POST")
    req.add_header("Content-Type", "text/xml; charset=utf-8")
    req.add_header("SOAPAction", SOAP_ACTION)
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()
    except Exception as e:
        return 0, str(e)


def available(base, rid):
    st, txt = soap_availability(base, rid)
    m = re.search(r"<(?:[A-Za-z_][\w.-]*:)?AvailableCredits>(-?\d+)</(?:[A-Za-z_][\w.-]*:)?AvailableCredits>", txt)
    return int(m.group(1)) if m else None


# ---------------------------------------------------------------- WebSocket tests
async def ws_tests(base, tokens):
    try:
        import websockets
    except ImportError:
        check("WebSocket tests (pip install websockets)", False, "websockets not installed")
        return
    wsbase = base.replace("http://", "ws://").replace("https://", "wss://")
    loop = asyncio.get_running_loop()
    call = lambda *a: loop.run_in_executor(None, lambda: http(base, *a))

    # missing / invalid token -> handshake rejected
    for label, tok in (("missing", None), ("invalid", tokens["bad_sig"])):
        url = wsbase + "/ws" + (f"?access_token={tok}" if tok else "")
        try:
            async with websockets.connect(url):
                check(f"WS handshake rejected with {label} token", False, "connection accepted")
        except Exception:
            check(f"WS handshake rejected with {label} token", True)

    # invalid resource -> JSON validation error
    async with websockets.connect(f"{wsbase}/ws?access_token={tokens['user']}") as ws:
        await ws.send(json.dumps({"resourceId": "NOPE"}))
        msg = json.loads(await asyncio.wait_for(ws.recv(), 10))
        check("WS invalid resource returns JSON error", msg.get("type") == "error", msg)

    async with websockets.connect(f"{wsbase}/ws?access_token={tokens['user']}") as ws:
        await ws.send("not json")
        msg = json.loads(await asyncio.wait_for(ws.recv(), 10))
        check("WS malformed JSON returns JSON error", msg.get("type") == "error", msg)

    # subscribe + notifications on the SAME open connection
    async with websockets.connect(f"{wsbase}/ws?access_token={tokens['user']}") as ws:
        await ws.send(json.dumps({"resourceId": R2}))
        ack = json.loads(await asyncio.wait_for(ws.recv(), 10))
        check("WS subscribe acknowledged", ack.get("type") == "subscribed" and ack.get("resourceId") == R2, ack)

        before = available(base, R2)
        st, created = await call("POST", "/api/allocations",
                                 {"customerName": "ws-test", "resourceId": R2, "instanceCount": 2, "instanceType": "Premium"},
                                 tokens["user"])
        ev = json.loads(await asyncio.wait_for(ws.recv(), 10))
        check("WS event after REST create",
              ev.get("type") == "allocation_created" and ev.get("transactionId") == created.get("id")
              and ev.get("resourceId") == R2 and ev.get("remainingCapacity") == before - 4, ev)

        st, _ = await call("PUT", f"/api/allocations/{created['id']}",
                           {"customerName": "ws-test", "resourceId": R2, "instanceCount": 1, "instanceType": "Standard"},
                           tokens["admin"])
        ev = json.loads(await asyncio.wait_for(ws.recv(), 10))
        check("WS event after REST update",
              ev.get("type") == "allocation_updated" and ev.get("remainingCapacity") == before - 1
              and ev.get("transactionId") == created["id"], ev)

        st, _ = await call("DELETE", f"/api/allocations/{created['id']}", None, tokens["admin"])
        ev = json.loads(await asyncio.wait_for(ws.recv(), 10))
        check("WS event after REST delete",
              ev.get("type") == "allocation_deleted" and ev.get("remainingCapacity") == before
              and ev.get("transactionId") == created["id"], ev)


# ---------------------------------------------------------------- main test phases
def phase_all(base, secret):
    tokens = {
        "user": make_token(secret, "User", sub="SCM_User"),
        "admin": make_token(secret, "Admin", sub="SCM_Admin"),
        "expired": make_token(secret, "Admin", ttl=-60),
        "bad_sig": make_token("x" * 40, "Admin"),
        "bad_iss": make_token(secret, "Admin", iss="evil"),
        "bad_aud": make_token(secret, "Admin", aud="other"),
    }
    U, A = tokens["user"], tokens["admin"]

    print("\n== Reset to seed data")
    st, _ = http(base, "POST", "/api/allocations/reset", None, A)
    check("Admin can reset data", st == 200, st)
    for rid, total in TOTAL.items():
        check(f"Seed capacity {rid} = {total}", available(base, rid) == total, available(base, rid))

    print("\n== JWT")
    check("Missing token -> 401", http(base, "GET", "/api/allocations")[0] == 401)
    check("Invalid signature -> 401", http(base, "GET", "/api/allocations", None, tokens["bad_sig"])[0] == 401)
    check("Expired token -> 401", http(base, "GET", "/api/allocations", None, tokens["expired"])[0] == 401)
    check("Wrong issuer -> 401", http(base, "GET", "/api/allocations", None, tokens["bad_iss"])[0] == 401)
    check("Wrong audience -> 401", http(base, "GET", "/api/allocations", None, tokens["bad_aud"])[0] == 401)
    check("Valid user token -> 200", http(base, "GET", "/api/allocations", None, U)[0] == 200)

    print("\n== REST CRUD + business rule (max 2 instances; Standard=1, Premium=2 credits)")
    body = {"customerName": "alice", "resourceId": R1, "instanceCount": 2, "instanceType": "Premium"}
    st, a = http(base, "POST", "/api/allocations", body, U)
    check("POST valid -> 201", st == 201, (st, a))
    aid = a.get("id") if isinstance(a, dict) else None
    check("Premium x2 = 4 credits", isinstance(a, dict) and a.get("computeCredits") == 4, a)
    check("Capacity decreased by 4 (SOAP read)", available(base, R1) == TOTAL[R1] - 4, available(base, R1))
    st, g = http(base, "GET", f"/api/allocations/{aid}", None, U)
    check("GET by id -> 200", st == 200 and g.get("id") == aid, (st, g))
    check("GET unknown id -> 404", http(base, "GET", "/api/allocations/99999", None, U)[0] == 404)

    st, s = http(base, "POST", "/api/allocations", dict(body, instanceType="Standard", instanceCount=1), U)
    check("Standard x1 = 1 credit", st == 201 and s.get("computeCredits") == 1, (st, s))
    http(base, "DELETE", f"/api/allocations/{s.get('id')}", None, A)

    before = available(base, R1)
    for label, bad, want in (
        ("instanceCount = 0 -> 400", dict(body, instanceCount=0), 400),
        ("instanceCount = 3 (limit is 2) -> 400", dict(body, instanceCount=3), 400),
        ("invalid instanceType -> 400", dict(body, instanceType="Gold"), 400),
        ("missing customerName -> 400", dict(body, customerName=""), 400),
        ("unknown resource -> 404", dict(body, resourceId="NOPE"), 404),
    ):
        check(label, http(base, "POST", "/api/allocations", bad, U)[0] == want)
    check("Rejected creates left capacity unchanged", available(base, R1) == before)

    print("\n== Roles (PUT/DELETE admin only)")
    upd = dict(body, instanceCount=1, instanceType="Standard")
    check("PUT with non-admin token -> 403", http(base, "PUT", f"/api/allocations/{aid}", upd, U)[0] == 403)
    check("DELETE with non-admin token -> 403", http(base, "DELETE", f"/api/allocations/{aid}", None, U)[0] == 403)
    check("PUT with missing token -> 401", http(base, "PUT", f"/api/allocations/{aid}", upd)[0] == 401)
    check("403 left capacity unchanged", available(base, R1) == before)
    st, p = http(base, "PUT", f"/api/allocations/{aid}", upd, A)
    check("PUT as admin -> 200", st == 200 and p.get("computeCredits") == 1, (st, p))
    check("Update adjusted capacity (4 -> 1 credit)", available(base, R1) == TOTAL[R1] - 1, available(base, R1))
    st, _ = http(base, "PUT", f"/api/allocations/{aid}", dict(upd, instanceCount=3), A)
    check("PUT violating rule -> 400", st == 400)
    check("Rejected PUT left capacity unchanged", available(base, R1) == TOTAL[R1] - 1)
    st, mv = http(base, "PUT", f"/api/allocations/{aid}", dict(upd, resourceId=R2), A)
    check("PUT moving to another resource -> 200", st == 200, (st, mv))
    check("Credits moved R1 -> R2", available(base, R1) == TOTAL[R1] and available(base, R2) == TOTAL[R2] - 1)
    check("PUT unknown id -> 404", http(base, "PUT", "/api/allocations/99999", upd, A)[0] == 404)
    check("DELETE as admin -> 204", http(base, "DELETE", f"/api/allocations/{aid}", None, A)[0] == 204)
    check("Second DELETE (duplicate release) -> 404", http(base, "DELETE", f"/api/allocations/{aid}", None, A)[0] == 404)
    check("Capacity fully restored", available(base, R2) == TOTAL[R2] and available(base, R1) == TOTAL[R1])

    print("\n== Insufficient capacity (fill R3 with Premium x2 = 4 credits each)")
    R3 = "2235-R3"
    n = TOTAL[R3] // 4
    ok = True
    for _ in range(n):
        if http(base, "POST", "/api/allocations", dict(body, resourceId=R3), U)[0] != 201:
            ok = False
            break
    left = available(base, R3)
    check(f"Filled R3 with {n} allocations (left={TOTAL[R3] - 4 * n})", ok and left == TOTAL[R3] - 4 * n, left)
    st, r = http(base, "POST", "/api/allocations", dict(body, resourceId=R3), U)
    check("Not enough credits -> 409", st == 409, (st, r))
    check("Rejected request left capacity unchanged", available(base, R3) == left)
    st, r = http(base, "POST", "/api/allocations", dict(body, resourceId=R3, instanceType="Standard", instanceCount=1), U)
    check("Remaining credit can still be used -> 201", st == 201, (st, r))

    print("\n== SOAP 1.1")
    st, wsdl = http(base, "GET", "/Soap/Availability?wsdl", None, None)
    check("WSDL is served", st == 200 and "definitions" in str(wsdl), st)
    if st == 200:
        os.makedirs("docs", exist_ok=True)
        open("docs/availability.wsdl", "w", encoding="utf-8").write(wsdl if isinstance(wsdl, str) else json.dumps(wsdl))
    http(base, "POST", "/api/allocations/reset", None, A)
    st, a = http(base, "POST", "/api/allocations", dict(body, resourceId=R2), U)
    st, xml = soap_availability(base, R2)
    soap_match = re.search(
        r"<(?:[A-Za-z_][\w.-]*:)?AvailableCredits>(-?\d+)</(?:[A-Za-z_][\w.-]*:)?AvailableCredits>",
        xml
    )
    check("SOAP response reflects REST transaction",
          st == 200 and soap_match is not None and int(soap_match.group(1)) == TOTAL[R2] - 4,
          xml[:300])
    st, xml = soap_availability(base, "INVALID-ID")
    check("SOAP Fault for invalid resource ID", "Fault" in xml and st in (500, 400), (st, xml[:300]))
    print("   SOAP fault sample:", re.sub(r"\s+", " ", xml)[:300])

    print("\n== WebSocket")
    asyncio.run(ws_tests(base, tokens))

    http(base, "POST", "/api/allocations/reset", None, A)
    check("Final reset restored seed data", available(base, R1) == TOTAL[R1])


def phase_grpc_down(base, secret):
    """Run AFTER stopping Service B. Service A must not report success."""
    U = make_token(secret, "User")
    st0, before = http(base, "GET", "/api/allocations", None, U)
    body = {"customerName": "down", "resourceId": R1, "instanceCount": 1, "instanceType": "Standard"}
    st, r = http(base, "POST", "/api/allocations", body, U)
    check("Service B down: POST returns 503 (not 201)", st == 503, (st, r))
    st1, after = http(base, "GET", "/api/allocations", None, U)
    check("Service B down: no transaction was stored", st0 == 200 and before == after, (before, after))
    st, xml = soap_availability(base, R1)
    check("Service B down: SOAP returns a Fault", "Fault" in xml, (st, xml[:200]))


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--base", default="http://localhost:8081")
    ap.add_argument("--secret")
    ap.add_argument("--phase", choices=["all", "grpc-down"], default="all")
    args = ap.parse_args()
    secret = load_secret(args.secret)
    print(f"Target: {args.base}   phase: {args.phase}   {time.strftime('%Y-%m-%d %H:%M:%S')}")
    (phase_all if args.phase == "all" else phase_grpc_down)(args.base.rstrip("/"), secret)
    print(f"\nRESULT: {sum(results)}/{len(results)} checks passed")
    sys.exit(0 if all(results) else 1)
