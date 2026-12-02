import base64
import concurrent.futures
import json
import sqlite3
import tempfile
import time
import unittest
from pathlib import Path

from app import MAX_PAYLOAD, ApiError, create_app, validate_payload


class CloudTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = Path(self.temp.name) / "test.sqlite3"
        self.app = create_app(self.path, testing=True)
        self.app.config["DISABLE_RATE_LIMIT"] = True
        self.client = self.app.test_client()
        self.password = "integration-password-123"
        response = self.client.post("/auth/register", json={"username": "alice", "password": self.password})
        self.assertEqual(201, response.status_code)
        self.session = response.json
        self.headers = {"Authorization": "Bearer " + self.session["token"]}
        self.id = "a" * 32
        self.payload = json.dumps({"formatVersion": 1, "plan": {"Name": "测试方案", "Steps": []}}, ensure_ascii=False)

    def tearDown(self):
        self.temp.cleanup()

    def put(self, revision=0, payload=None, headers=None):
        return self.client.put("/plans/" + self.id, json={"payload": payload or self.payload},
                               headers={**(headers or self.headers), "If-Match": f'"{revision}"'})

    def test_register_login_case_insensitive_and_no_password_storage(self):
        duplicate = self.client.post("/auth/register", json={"username": "ALICE", "password": self.password})
        self.assertEqual(409, duplicate.status_code)
        response = self.client.post("/auth/login", json={"username": "ALICE", "password": self.password})
        self.assertEqual(200, response.status_code)
        self.assertEqual(self.session["userId"], response.json["userId"])
        with sqlite3.connect(self.path) as db:
            password = db.execute("SELECT password FROM users").fetchone()[0]
            tokens = [r[0] for r in db.execute("SELECT hash FROM sessions")]
        self.assertNotIn(self.password, password)
        self.assertNotIn(self.session["token"], tokens)

    def test_wrong_password_and_expired_session(self):
        response = self.client.post("/auth/login", json={"username": "alice", "password": "wrong-password"})
        self.assertEqual(401, response.status_code)
        with sqlite3.connect(self.path) as db:
            db.execute("UPDATE sessions SET expires=?", (int(time.time()) - 1,))
        self.assertEqual(401, self.client.get("/plans", headers=self.headers).status_code)

    def test_logout_revokes_token(self):
        self.assertEqual(200, self.client.post("/auth/logout", headers=self.headers).status_code)
        self.assertEqual(401, self.client.get("/plans", headers=self.headers).status_code)

    def test_password_change_revokes_other_devices(self):
        other = self.client.post("/auth/login", json={"username": "alice", "password": self.password}).json
        response = self.client.post("/auth/password", headers=self.headers,
                                    json={"password": self.password, "newPassword": "new-password-456"})
        self.assertEqual(200, response.status_code)
        for token in [self.session["token"], other["token"]]:
            self.assertEqual(401, self.client.get("/plans", headers={"Authorization": "Bearer " + token}).status_code)
        self.assertEqual(200, self.client.get("/plans", headers={"Authorization": "Bearer " + response.json["token"]}).status_code)

    def test_account_isolation_including_guessed_ids(self):
        self.assertEqual(200, self.put().status_code)
        bob = self.client.post("/auth/register", json={"username": "bob", "password": self.password}).json
        h = {"Authorization": "Bearer " + bob["token"]}
        self.assertEqual([], self.client.get("/plans", headers=h).json["plans"])
        self.assertEqual(404, self.client.get("/plans/" + self.id, headers=h).status_code)
        self.assertEqual(409, self.client.delete("/plans/" + self.id, headers={**h, "If-Match": '"1"'}).status_code)
        self.assertEqual(200, self.put(headers=h).status_code)
        self.assertEqual(self.payload, self.client.get("/plans/" + self.id, headers=self.headers).json["payload"])

    def test_roundtrip_conflict_and_idempotent_retry(self):
        self.assertEqual(1, self.put().json["revision"])
        self.assertEqual(1, self.put().json["revision"])
        changed = self.payload.replace("测试方案", "新版")
        self.assertEqual(409, self.put(payload=changed).status_code)
        self.assertEqual(2, self.put(1, changed).json["revision"])
        self.assertEqual(409, self.client.delete("/plans/" + self.id, headers={**self.headers, "If-Match": '"1"'}).status_code)
        self.assertEqual(changed, self.client.get("/plans/" + self.id, headers=self.headers).json["payload"])
        self.assertEqual(200, self.client.delete("/plans/" + self.id, headers={**self.headers, "If-Match": '"2"'}).status_code)

    def test_concurrent_update_has_exactly_one_winner(self):
        self.put()
        def upload(name):
            with self.app.test_client() as client:
                return client.put("/plans/" + self.id, headers={**self.headers, "If-Match": '"1"'},
                                  json={"payload": self.payload.replace("测试方案", name)}).status_code
        with concurrent.futures.ThreadPoolExecutor(2) as pool:
            self.assertEqual([200, 409], sorted(pool.map(upload, ["设备一", "设备二"])))

    def test_missing_revision_and_malformed_payload_leave_storage_unchanged(self):
        self.assertEqual(428, self.client.put("/plans/" + self.id, headers=self.headers, json={"payload": self.payload}).status_code)
        for payload in ["null", "[]", '{"formatVersion":2}', '{"formatVersion":1,"plan":{"Name":"x","Steps":null}}']:
            self.assertEqual(400, self.put(payload=payload).status_code)
        self.assertEqual([], self.client.get("/plans", headers=self.headers).json["plans"])

    def test_images_are_embedded_and_bad_references_rejected(self):
        for image in ["file:" + "b" * 64, "not-base64", base64.b64encode(b"not png").decode()]:
            package = {"formatVersion": 1, "plan": {"Name": "图片", "Steps": [{"ClickImage": image}]}}
            self.assertEqual(400, self.put(payload=json.dumps(package)).status_code)
        image = base64.b64encode(b"\x89PNG\r\n\x1a\n" + b"test").decode()
        package["plan"]["Steps"][0]["ClickImage"] = image
        self.assertEqual(200, self.put(payload=json.dumps(package)).status_code)

    def test_payload_size_and_structure_limits(self):
        with self.assertRaises(ApiError): validate_payload("x" * (MAX_PAYLOAD + 1))
        with self.assertRaises(ApiError): validate_payload("\ud800")
        with self.assertRaises(ApiError): validate_payload('{"formatVersion":1,"plan":{"Name":"x","Steps":[],"x":NaN}}')

    def test_rate_limit_and_no_cache(self):
        self.app.config["DISABLE_RATE_LIMIT"] = False
        for _ in range(60):
            self.assertEqual(200, self.client.get("/auth/me", headers=self.headers).status_code)
        response = self.client.get("/auth/me", headers=self.headers)
        self.assertEqual(429, response.status_code)
        self.assertEqual("no-store", response.headers["Cache-Control"])

    def test_session_survives_service_restart(self):
        self.put()
        restarted = create_app(self.path, testing=True).test_client()
        response = restarted.get("/plans/" + self.id, headers=self.headers)
        self.assertEqual(200, response.status_code)
        self.assertEqual(self.payload, response.json["payload"])


if __name__ == "__main__":
    unittest.main()
