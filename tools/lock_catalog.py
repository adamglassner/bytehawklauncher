"""Admin apps: hides catalog entries behind the admin password (Windows launcher 1.9.28 and later).

The entries are encrypted into catalog.json's "locked" list, so neither catalog.json nor the launcher contains them
(or the password) in readable form. The launcher shows them only after Settings → Admin apps (or Ctrl+Shift+A) and the
right password. Older launchers ignore "locked", so admin apps stay hidden there too.

Needs: pip install cryptography

    python tools/lock_catalog.py show  [> admin-apps.json]   # print the admin entries (asks for the password)
    python tools/lock_catalog.py lock admin-apps.json        # encrypt these entries as the admin apps (asks twice)

To add or change an admin app: `show` into a file, edit it, `lock` it, delete the file, commit catalog.json.
To change the password: `show` with the old one, then `lock` with the new one. Never commit the plain-text file.

Format: PBKDF2-SHA256(password, 16-byte salt, iterations) -> 64 bytes; AES-256-CBC (PKCS7) with the first 32,
HMAC-SHA256 over iv + ciphertext with the last 32. Everything base64. Matches Services/AdminApps.cs.
"""
import base64
import getpass
import hashlib
import hmac
import json
import os
import sys

from cryptography.hazmat.primitives import padding
from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes

ITERATIONS = 600_000
CATALOG = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), "catalog.json")


def derive(password, salt, iterations):
    key = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, iterations, dklen=64)
    return key[:32], key[32:]


def encrypt(entries, password):
    salt, iv = os.urandom(16), os.urandom(16)
    enc_key, mac_key = derive(password, salt, ITERATIONS)
    plain = json.dumps(entries, ensure_ascii=False).encode("utf-8")
    padder = padding.PKCS7(128).padder()
    padded = padder.update(plain) + padder.finalize()
    enc = Cipher(algorithms.AES(enc_key), modes.CBC(iv)).encryptor()
    data = enc.update(padded) + enc.finalize()
    mac = hmac.new(mac_key, iv + data, hashlib.sha256).digest()
    b64 = lambda b: base64.b64encode(b).decode("ascii")
    return {"salt": b64(salt), "iterations": ITERATIONS, "iv": b64(iv), "data": b64(data), "mac": b64(mac)}


def decrypt(block, password):
    d = lambda k: base64.b64decode(block[k])
    enc_key, mac_key = derive(password, d("salt"), int(block["iterations"]))
    if not hmac.compare_digest(hmac.new(mac_key, d("iv") + d("data"), hashlib.sha256).digest(), d("mac")):
        return None
    dec = Cipher(algorithms.AES(enc_key), modes.CBC(d("iv"))).decryptor()
    padded = dec.update(d("data")) + dec.finalize()
    unpadder = padding.PKCS7(128).unpadder()
    return json.loads(unpadder.update(padded) + unpadder.finalize())


def load_catalog():
    with open(CATALOG, encoding="utf-8") as f:
        return json.load(f)


def save_catalog(cat):
    with open(CATALOG, "w", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(cat, indent=2, ensure_ascii=False) + "\n")


def password(confirm):
    pw = os.environ.get("BYTEHAWK_ADMIN_PASSWORD") or getpass.getpass("Admin password: ")
    if confirm and "BYTEHAWK_ADMIN_PASSWORD" not in os.environ and getpass.getpass("Again: ") != pw:
        sys.exit("The passwords don't match.")
    if len(pw) < 10:
        sys.exit("Use at least 10 characters.")
    return pw


def main():
    if len(sys.argv) < 2 or sys.argv[1] not in ("show", "lock"):
        sys.exit(__doc__)
    cat = load_catalog()
    if sys.argv[1] == "show":
        pw = password(False)
        entries = []
        for block in cat.get("locked") or []:
            opened = decrypt(block, pw)
            if opened is None:
                sys.exit("That password doesn't open the admin apps.")
            entries += opened
        print(json.dumps(entries, indent=2, ensure_ascii=False))
        return
    if len(sys.argv) < 3:
        sys.exit("Usage: python tools/lock_catalog.py lock admin-apps.json")
    with open(sys.argv[2], encoding="utf-8") as f:
        entries = json.load(f)
    if not isinstance(entries, list) or not all(isinstance(e, dict) and e.get("id") and e.get("repo") for e in entries):
        sys.exit("The file must be a JSON list of catalog entries, each with an id and a repo.")
    public = {a.get("id", "").lower() for a in cat.get("apps", [])}
    clash = [e["id"] for e in entries if e["id"].lower() in public]
    if clash:
        sys.exit(f"These ids are also in the public apps list, so they wouldn't be hidden: {', '.join(clash)}")
    pw = password(True)
    block = encrypt(entries, pw)
    assert decrypt(block, pw) == entries
    cat["locked"] = [block]
    save_catalog(cat)
    print(f"Locked {len(entries)} admin app(s) into catalog.json: {', '.join(e['name'] for e in entries)}")


if __name__ == "__main__":
    main()
