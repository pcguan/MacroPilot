"""Offline NAS administrator: consistent backups and password recovery. Never prints secrets."""
import argparse
import getpass
import os
import sqlite3
from werkzeug.security import generate_password_hash

parser = argparse.ArgumentParser()
parser.add_argument("command", choices=["backup", "reset-password"])
parser.add_argument("target", help="Backup destination or username")
args = parser.parse_args()
with sqlite3.connect(os.environ.get("MACROPILOT_DB", "/data/macropilot.sqlite3")) as db:
    if args.command == "backup":
        if os.path.exists(args.target):
            raise SystemExit("Destination already exists; refusing to overwrite.")
        with sqlite3.connect(args.target) as output:
            db.backup(output)
        os.chmod(args.target, 0o600)
        print("Backup complete.")
    else:
        password = getpass.getpass("New password: ")
        if not 10 <= len(password) <= 128 or password != getpass.getpass("Confirm password: "):
            raise SystemExit("Password mismatch or invalid length.")
        hashed = generate_password_hash(password, method="pbkdf2:sha256:600000")
        db.execute("BEGIN IMMEDIATE")
        row = db.execute("SELECT id FROM users WHERE username=?", (args.target,)).fetchone()
        if row is None:
            raise SystemExit("User not found.")
        db.execute("UPDATE users SET password=? WHERE id=?", (hashed, row[0]))
        db.execute("DELETE FROM sessions WHERE user_id=?", (row[0],))
        print("Password updated; all sessions revoked.")
