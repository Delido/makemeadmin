"""Wer darf was? Start: python -m pytest addon/tests"""
import hashlib
import hmac
import importlib
import json
import os
import sys
import time

import pytest
from fastapi.testclient import TestClient

SERVER = os.path.join(os.path.dirname(__file__), "..", "runasadmin-server")
INGRESS = ("172.30.32.2", 1)
LAN = ("192.168.1.20", 1)


@pytest.fixture
def load(monkeypatch, tmp_path):
    def go(client=LAN, **env):
        monkeypatch.chdir(SERVER)
        monkeypatch.syspath_prepend(SERVER)
        env = {"RAA_PC_TOKEN": "kind", "RAA_PARENT_TOKEN": "eltern", "RAA_DASHBOARD_PIN": "4711", **env}
        for k, v in {**env, "RAA_DB": str(tmp_path / "t.db")}.items():
            monkeypatch.setenv(k, v)
        for m in [m for m in sys.modules if m == "app" or m.startswith("app.")]:
            del sys.modules[m]
        main = importlib.import_module("app.main")

        async def app(scope, receive, send):
            await main.app({**scope, "client": client}, receive, send)
        return main, TestClient(app, follow_redirects=False)
    return go


def ask(c):
    assert c.post("/api/request", json={"Token": "kind", "Computer": "PC", "User": "k", "RequestId": "r1"}).status_code == 200


def state(c):
    return c.post("/api/status", json={"Token": "kind", "RequestId": "r1"}).json()["status"]


def approve(c, token):
    return c.post("/api/parent/decide", json={"Token": token, "RequestId": "r1", "Action": "allow"}).status_code


def test_a_child_cannot_approve_itself(load):
    _, c = load()
    ask(c)
    assert approve(c, "kind") == 403
    assert c.get("/api/parent/overview", headers={"X-RAA-Token": "kind"}).status_code == 403
    assert state(c) == "pending"
    assert approve(c, "eltern") == 200
    assert state(c) == "allow"


@pytest.mark.parametrize("parent,token", [("", ""), ("", "kind"), ("kind", "kind")])
def test_without_a_token_of_their_own_parents_have_no_api(load, parent, token):
    _, c = load(RAA_PARENT_TOKEN=parent)
    ask(c)
    assert approve(c, token) == 403


def test_the_cookie_cannot_be_made_from_the_token_of_the_pc(load):
    main, c = load()
    secret = hashlib.sha256(b"cookie:kind").hexdigest()
    exp = str(int(time.time()) + 999)
    forged = exp + "." + hmac.new(secret.encode(), exp.encode(), hashlib.sha256).hexdigest()
    c.cookies.set("raa_auth", forged)
    assert c.post("/decide", data={"request_id": "r1", "action": "allow"}).status_code == 403


def test_without_a_pin_only_home_assistant_gets_in(load):
    _, c = load(RAA_DASHBOARD_PIN="")
    assert c.get("/").status_code == 303
    assert "dashboard_pin" in c.get("/login").text
    assert c.post("/decide", data={"request_id": "r1", "action": "allow"}).status_code == 403
    _, c = load(client=INGRESS, RAA_DASHBOARD_PIN="")
    assert c.get("/").status_code == 200


def test_the_pin_cannot_be_guessed(load):
    main, c = load()
    for _ in range(5):
        assert c.post("/login", data={"pin": "0000"}).headers["location"].endswith("fehler=1")
    assert c.post("/login", data={"pin": "4711"}).headers["location"].endswith("gesperrt")
    main._login_fails.clear()
    assert "raa_auth" in c.post("/login", data={"pin": "4711"}).headers["set-cookie"]
    assert c.get("/").status_code == 200


@pytest.mark.parametrize("killed,text", [(True, "beendet"), (False, "laeuft noch")])
def test_parents_learn_what_happened_to_a_foreign_program(load, monkeypatch, killed, text):
    main, c = load()
    sent = []

    async def notify(**kw):
        sent.append(kw["message"])
    monkeypatch.setattr(main, "ha_notify", notify)
    detail = json.dumps({"process": "cmd.exe", "killed": killed})
    c.post("/api/event", json={"Token": "kind", "Computer": "PC", "Type": "admin.suspicious_alert", "Detail": detail})
    assert len(sent) == 1 and "cmd.exe" in sent[0] and text in sent[0]


def test_a_program_is_approved_without_talk_of_admin_rights(load, monkeypatch):
    main, c = load()
    sent = []

    async def notify(title, message, actions=None, tag=None):
        sent.append((message, [a["title"] for a in actions]))
    monkeypatch.setattr(main, "ha_notify", notify)
    c.post("/api/request", json={"Token": "kind", "Computer": "PC", "User": "k", "RequestId": "r1", "Kind": "install",
                                 "AppName": "Programm installieren: Blender (BlenderFoundation.Blender)"})
    assert sent == [("k an PC: Programm installieren: Blender (BlenderFoundation.Blender)", ["Installieren", "Ablehnen"])]
    c.post("/login", data={"pin": "4711"})
    page = c.get("/").text
    assert "BlenderFoundation.Blender" in page and "15 Min erlauben" not in page and "Immer erlauben" not in page
    ask(c)
    assert "15 Min erlauben" in c.get("/").text


def test_an_older_database_goes_on(load, tmp_path):
    import sqlite3
    with sqlite3.connect(tmp_path / "t.db") as old:
        old.execute("CREATE TABLE requests (id TEXT PRIMARY KEY, computer TEXT, user TEXT, reason TEXT, state TEXT,"
                    " created INTEGER, decided INTEGER, decided_by TEXT)")
        old.execute("INSERT INTO requests VALUES('old','PC','k','',  'pending', 1, NULL, NULL)")
    main, c = load()
    main.db.init()
    c.post("/login", data={"pin": "4711"})
    assert c.get("/").text.count('value="allow">15 Min erlauben') == 1
