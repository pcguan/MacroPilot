"""Private, manually synchronized MacroPilot plans. Run behind nginx with Gunicorn."""
import base64
import hashlib
import json
import os
import re
import secrets
import sqlite3
import time
from contextlib import contextmanager
from pathlib import Path

from flask import Flask, g, jsonify, request
from werkzeug.exceptions import HTTPException
from werkzeug.security import check_password_hash, generate_password_hash

MAX_PAYLOAD = 8 * 1024 * 1024
PASSWORD_METHOD = "pbkdf2:sha256:600000"
IMAGE_KEYS = {"Image", "ClickImage", "RunConditionImage"}


class ApiError(Exception):
    def __init__(self, status, message):
        self.status, self.message = status, message


def validate_payload(payload):
    try:
        size = len(payload.encode("utf-8")) if isinstance(payload, str) else MAX_PAYLOAD + 1
    except UnicodeError:
        raise ApiError(400, "方案文本编码无效。")
    if size > MAX_PAYLOAD:
        raise ApiError(413, "单个方案不能超过 8 MiB（含图片）。")
    try:
        package = json.loads(payload, parse_constant=lambda _: (_ for _ in ()).throw(ValueError()))
    except (ValueError, RecursionError):
        raise ApiError(400, "方案不是有效的 JSON。")
    if not isinstance(package, dict) or package.get("formatVersion") != 1:
        raise ApiError(400, "不支持的方案格式，请升级客户端。")
    plan = package.get("plan")
    if not isinstance(plan, dict) or not isinstance(plan.get("Steps"), list):
        raise ApiError(400, "方案缺少动作列表。")
    name = plan.get("Name")
    if not isinstance(name, str) or not name.strip() or len(name) > 120:
        raise ApiError(400, "方案名称须为 1–120 个字符。")
    stack, nodes = [(package, 0)], 0
    while stack:
        value, depth = stack.pop()
        nodes += 1
        if depth > 240 or nodes > 200_000:
            raise ApiError(400, "方案结构过深或过大。")
        if isinstance(value, dict):
            for key, item in value.items():
                if key in IMAGE_KEYS:
                    if not isinstance(item, str):
                        raise ApiError(400, "图片字段无效。")
                    if item:
                        try:
                            image = base64.b64decode(item, validate=True)
                            if not image.startswith(b"\x89PNG\r\n\x1a\n"):
                                raise ValueError()
                        except ValueError:
                            raise ApiError(400, "方案图片必须是自包含的 PNG，不能引用本机文件。")
                stack.append((item, depth + 1))
        elif isinstance(value, list):
            stack.extend((item, depth + 1) for item in value)
    return name.strip(), hashlib.sha256(payload.encode("utf-8")).hexdigest()


def create_app(database=None, testing=False):
    app = Flask(__name__)
    app.config.update(MAX_CONTENT_LENGTH=MAX_PAYLOAD * 2 + 65536, TESTING=testing)
    path = Path(database or os.environ.get("MACROPILOT_DB", "/data/macropilot.sqlite3"))
    path.parent.mkdir(parents=True, exist_ok=True)

    @contextmanager
    def db(write=False):
        conn = sqlite3.connect(path, timeout=15)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        try:
            if write:
                conn.execute("BEGIN IMMEDIATE")
            yield conn
            conn.commit()
        except BaseException:
            conn.rollback()
            raise
        finally:
            conn.close()

    with db() as conn:
        conn.execute("PRAGMA journal_mode=WAL")
        conn.executescript("""
        CREATE TABLE IF NOT EXISTS users (
            id TEXT PRIMARY KEY, username TEXT NOT NULL UNIQUE COLLATE NOCASE,
            password TEXT NOT NULL, created INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS sessions (
            hash TEXT PRIMARY KEY, user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            expires INTEGER NOT NULL, created INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS sessions_user ON sessions(user_id);
        CREATE TABLE IF NOT EXISTS plans (
            user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            id TEXT NOT NULL, name TEXT NOT NULL, revision INTEGER NOT NULL,
            payload TEXT NOT NULL, sha256 TEXT NOT NULL, bytes INTEGER NOT NULL,
            updated INTEGER NOT NULL, PRIMARY KEY(user_id,id));
        CREATE TABLE IF NOT EXISTS rates (key TEXT PRIMARY KEY, count INTEGER NOT NULL, until INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS rates_expiry ON rates(until);
        """)
    dummy = generate_password_hash(secrets.token_urlsafe(24), method=PASSWORD_METHOD)

    def throttle(key, limit, seconds):
        if app.config.get("DISABLE_RATE_LIMIT", False):
            return
        now = int(time.time())
        with db(True) as conn:
            conn.execute("DELETE FROM rates WHERE until <= ?", (now,))
            row = conn.execute("SELECT count FROM rates WHERE key=?", (key,)).fetchone()
            if row and row[0] >= limit:
                raise ApiError(429, "请求过于频繁，请稍后重试。")
            conn.execute("INSERT INTO rates VALUES (?,1,?) ON CONFLICT(key) DO UPDATE SET count=count+1",
                         (key, now + seconds))

    def body():
        value = request.get_json()
        if not isinstance(value, dict):
            raise ApiError(400, "请求必须为 JSON 对象。")
        return value

    def credentials(data):
        username, password = data.get("username"), data.get("password")
        if not isinstance(username, str) or not re.fullmatch(r"[A-Za-z0-9_]{3,32}", username):
            raise ApiError(400, "用户名须为 3–32 位字母、数字或下划线。")
        if not isinstance(password, str) or not 10 <= len(password) <= 128:
            raise ApiError(400, "密码长度须为 10–128 个字符。")
        return username, password

    def issue(conn, user):
        now = int(time.time())
        token = secrets.token_urlsafe(32)
        conn.execute("DELETE FROM sessions WHERE expires<=?", (now,))
        conn.execute("DELETE FROM sessions WHERE user_id=? AND hash NOT IN "
                     "(SELECT hash FROM sessions WHERE user_id=? ORDER BY created DESC LIMIT 9)", (user["id"], user["id"]))
        conn.execute("INSERT INTO sessions VALUES (?,?,?,?)",
                     (hashlib.sha256(token.encode()).hexdigest(), user["id"], now + 30 * 86400, now))
        return dict(token=token, userId=user["id"], username=user["username"], expires=now + 30 * 86400)

    @app.before_request
    def authenticate():
        # nginx overwrites this header; the container only accepts connections through loopback.
        ip = request.headers.get("X-Real-IP", request.remote_addr or "unknown")
        if request.path.startswith("/auth/"):
            throttle("ip:" + ip, 60, 900)
            if request.path == "/auth/register":
                throttle("signup:" + ip, 5, 3600)
        if request.path in {"/health", "/auth/login", "/auth/register"}:
            return
        auth = request.headers.get("Authorization", "")
        if not auth.startswith("Bearer ") or len(auth) > 128:
            raise ApiError(401, "请先登录。")
        g.token_hash = hashlib.sha256(auth[7:].encode()).hexdigest()
        with db() as conn:
            user = conn.execute("SELECT users.* FROM users JOIN sessions ON users.id=sessions.user_id "
                                "WHERE sessions.hash=? AND sessions.expires>?", (g.token_hash, int(time.time()))).fetchone()
        if user is None:
            raise ApiError(401, "登录已过期，请重新登录。")
        g.user = dict(user)
        throttle("user:" + user["id"], 180, 60)

    @app.after_request
    def headers(response):
        response.headers["Cache-Control"] = "no-store"
        response.headers["X-Content-Type-Options"] = "nosniff"
        return response

    @app.errorhandler(ApiError)
    def api_error(error):
        return jsonify(error=error.message), error.status

    @app.errorhandler(HTTPException)
    def http_error(error):
        return jsonify(error="请求无效或超过大小限制。"), error.code

    @app.errorhandler(sqlite3.Error)
    def database_error(error):
        app.logger.error("Database request failed: %s", type(error).__name__)
        return jsonify(error="服务暂时不可用，请稍后重试。"), 503

    @app.get("/health")
    def health():
        return jsonify(status="ok", apiVersion=1)

    @app.post("/auth/register")
    def register():
        username, password = credentials(body())
        hashed = generate_password_hash(password, method=PASSWORD_METHOD)
        with db(True) as conn:
            if conn.execute("SELECT 1 FROM users WHERE username=?", (username,)).fetchone():
                raise ApiError(409, "用户名已被使用。")
            if conn.execute("SELECT count(*) FROM users").fetchone()[0] >= int(os.environ.get("MAX_USERS", "1000")):
                raise ApiError(503, "注册名额已满，请联系管理员。")
            user = dict(id=secrets.token_hex(16), username=username)
            conn.execute("INSERT INTO users VALUES (?,?,?,?)", (user["id"], username, hashed, int(time.time())))
            result = issue(conn, user)
        return jsonify(result), 201

    @app.post("/auth/login")
    def login():
        username, password = credentials(body())
        throttle("login:" + username.lower(), 20, 900)
        with db() as conn:
            user = conn.execute("SELECT * FROM users WHERE username=?", (username,)).fetchone()
        valid = check_password_hash(user["password"] if user else dummy, password)
        if not valid or not user:
            raise ApiError(401, "用户名或密码错误。")
        with db(True) as conn:
            # A password change concurrent with this login must invalidate the old password.
            current = conn.execute("SELECT * FROM users WHERE id=?", (user["id"],)).fetchone()
            if not current or current["password"] != user["password"]:
                raise ApiError(401, "密码已变更，请重试。")
            result = issue(conn, user)
        return jsonify(result)

    @app.get("/auth/me")
    def me():
        return jsonify(userId=g.user["id"], username=g.user["username"])

    @app.post("/auth/logout")
    def logout():
        with db(True) as conn:
            conn.execute("DELETE FROM sessions WHERE hash=?", (g.token_hash,))
        return jsonify(ok=True)

    @app.post("/auth/password")
    def password():
        data = body()
        _, new = credentials(dict(username=g.user["username"], password=data.get("newPassword")))
        old = data.get("password")
        if not isinstance(old, str) or len(old) > 128 or not check_password_hash(g.user["password"], old):
            raise ApiError(401, "原密码错误。")
        hashed = generate_password_hash(new, method=PASSWORD_METHOD)
        with db(True) as conn:
            changed = conn.execute("UPDATE users SET password=? WHERE id=? AND password=?",
                                   (hashed, g.user["id"], g.user["password"])).rowcount
            if changed != 1:
                raise ApiError(409, "密码已被修改，请重新登录。")
            conn.execute("DELETE FROM sessions WHERE user_id=?", (g.user["id"],))
            result = issue(conn, g.user)
        return jsonify(result)

    def metadata(row):
        return dict(id=row["id"], name=row["name"], revision=row["revision"], sha256=row["sha256"],
                    bytes=row["bytes"], updatedAt=row["updated"])

    @app.get("/plans")
    def plans():
        with db() as conn:
            rows = conn.execute("SELECT id,name,revision,sha256,bytes,updated FROM plans WHERE user_id=? ORDER BY updated DESC,id",
                                (g.user["id"],)).fetchall()
        return jsonify(plans=[metadata(row) for row in rows])

    @app.route("/plans/<plan_id>", methods=["GET", "PUT", "DELETE"])
    def plan(plan_id):
        if not re.fullmatch(r"[a-f0-9]{32}", plan_id):
            raise ApiError(400, "方案标识无效。")
        revision = None
        if request.method != "GET":
            match = re.fullmatch(r'"(0|[1-9][0-9]{0,9})"', request.headers.get("If-Match", ""))
            if not match:
                raise ApiError(428, "缺少方案版本，请刷新后重试。")
            revision = int(match[1])
        if request.method == "PUT":
            payload = body().get("payload")
            name, digest = validate_payload(payload)
            size = len(payload.encode("utf-8"))
        with db(request.method != "GET") as conn:
            row = conn.execute("SELECT * FROM plans WHERE user_id=? AND id=?", (g.user["id"], plan_id)).fetchone()
            if request.method == "GET":
                if row is None:
                    raise ApiError(404, "方案不存在。")
                return jsonify(metadata=metadata(row), payload=row["payload"])
            if request.method == "PUT" and row and row["revision"] == revision + 1 and row["sha256"] == digest:
                return jsonify(metadata(row))  # Retry of an upload whose response was lost.
            if (row["revision"] if row else 0) != revision:
                raise ApiError(409, "云端方案已变化，请刷新后比较；未覆盖任何内容。")
            if request.method == "DELETE":
                if not row:
                    raise ApiError(404, "方案不存在。")
                conn.execute("DELETE FROM plans WHERE user_id=? AND id=?", (g.user["id"], plan_id))
                return jsonify(ok=True)
            count, used = conn.execute("SELECT count(*),coalesce(sum(bytes),0) FROM plans WHERE user_id=?", (g.user["id"],)).fetchone()
            if (not row and count >= 100) or used - (row["bytes"] if row else 0) + size > 128 * 1024 * 1024:
                raise ApiError(413, "账户最多保存 100 个方案、总计 128 MiB。")
            conn.execute("INSERT INTO plans VALUES (?,?,?,?,?,?,?,?) ON CONFLICT(user_id,id) DO UPDATE SET "
                         "name=excluded.name,revision=excluded.revision,payload=excluded.payload,sha256=excluded.sha256,"
                         "bytes=excluded.bytes,updated=excluded.updated",
                         (g.user["id"], plan_id, name, revision + 1, payload, digest, size, int(time.time())))
            saved = conn.execute("SELECT * FROM plans WHERE user_id=? AND id=?", (g.user["id"], plan_id)).fetchone()
            return jsonify(metadata(saved))

    return app
