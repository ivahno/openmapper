"""Mints a development HS256 JWT for Auth:Enabled=true (stdlib only; nothing in the server mints tokens).
Usage: python3 -B eng/odata-harness/mint-token.py [--tenant 1] [--key KEY] [--minutes 60] [--no-tenant] [--expired]
The key defaults to ODATA_DEV_SIGNING_KEY or the development key in README.md; the server must use the same
(Auth__SigningKey). Issuer and audience: oam-odata-sample."""
import argparse
import base64
import hashlib
import hmac
import json
import os
import time

DEV_KEY = "dev-only-signing-key-change-me-0123456789abcdef"


def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


def mint(key, claims):
    header = b64(json.dumps({"alg": "HS256", "typ": "JWT"}, separators=(",", ":")).encode())
    payload = b64(json.dumps(claims, separators=(",", ":")).encode())
    sig = hmac.new(key.encode(), f"{header}.{payload}".encode(), hashlib.sha256).digest()
    return f"{header}.{payload}.{b64(sig)}"


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--tenant", default="1")
    ap.add_argument("--key", default=os.environ.get("ODATA_DEV_SIGNING_KEY", DEV_KEY))
    ap.add_argument("--minutes", type=int, default=60)
    ap.add_argument("--no-tenant", action="store_true")
    ap.add_argument("--expired", action="store_true")
    a = ap.parse_args()
    now = int(time.time())
    exp = now - 600 if a.expired else now + a.minutes * 60
    claims = {"iss": "oam-odata-sample", "aud": "oam-odata-sample", "sub": "dev-user", "iat": now, "nbf": min(now, exp - 1), "exp": exp}
    if not a.no_tenant:
        claims["tenant"] = a.tenant
    print(mint(a.key, claims))
