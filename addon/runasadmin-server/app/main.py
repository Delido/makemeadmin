"""RunAsAdmin Server – FastAPI-App: API fuer die Kinder-PCs + Web-Dashboard."""
import os
import hmac
import hashlib
import secrets
import time

import httpx
from fastapi import FastAPI, Request, HTTPException, Form
from fastapi.responses import HTMLResponse, JSONResponse, RedirectResponse, FileResponse
from jinja2 import Environment, FileSystemLoader

from . import db

PC_TOKEN = os.environ.get("RAA_PC_TOKEN", "")
# Nur fuer Eltern-Werkzeuge. pc_token liegt auf den Kinder-PCs und darf nichts freigeben.
PARENT_TOKEN = os.environ.get("RAA_PARENT_TOKEN", "")
NOTIFY_SERVICE = os.environ.get("RAA_NOTIFY_SERVICE", "")
SUPERVISOR_TOKEN = os.environ.get("RAA_SUPERVISOR_TOKEN", "")
# Eigener Dashboard-Zugangsschutz (unabhaengig vom HA-Login, da auch die Kinder
# ein HA-Login haben). Leer = Dashboard nur ueber HA-Ingress, nicht ueber den Port.
DASHBOARD_PIN = os.environ.get("RAA_DASHBOARD_PIN", "")
# Secret zum Signieren des Login-Cookies, bei jedem Start neu. Nie aus pc_token ableiten:
# wer einen Kinder-PC hat, koennte sich sonst selbst ein Cookie ausstellen.
_COOKIE_SECRET = secrets.token_hex(32)
# Von hier leitet der HA-Supervisor Ingress-Aufrufe weiter (nach dem HA-Login).
_INGRESS_HOST = "172.30.32.2"
_LOGIN_TRIES = 5
_LOGIN_LOCK = 5 * 60
_login_fails: dict[str, list[float]] = {}
_COOKIE_NAME = "raa_auth"
_COOKIE_TTL = 8 * 3600   # 8 Stunden


def _make_cookie() -> str:
    exp = int(time.time()) + _COOKIE_TTL
    sig = hmac.new(_COOKIE_SECRET.encode(), str(exp).encode(), hashlib.sha256).hexdigest()
    return f"{exp}.{sig}"


def _cookie_valid(value: str | None) -> bool:
    if not value or "." not in value:
        return False
    try:
        exp_s, sig = value.rsplit(".", 1)
        if int(exp_s) < time.time():
            return False
        good = hmac.new(_COOKIE_SECRET.encode(), exp_s.encode(), hashlib.sha256).hexdigest()
        return hmac.compare_digest(sig, good)
    except Exception:
        return False


def _host(req: Request) -> str:
    return req.client.host if req.client else ""


def _login_locked(host: str) -> bool:
    """true, wenn von dort in den letzten Minuten zu oft eine falsche PIN kam."""
    recent = [t for t in _login_fails.get(host, []) if time.time() - t < _LOGIN_LOCK]
    if recent:
        _login_fails[host] = recent
    else:
        _login_fails.pop(host, None)
    return len(recent) >= _LOGIN_TRIES


def _authed(req: Request) -> bool:
    """true bei gueltigem Login-Cookie. Ohne PIN nur, wer ueber HA-Ingress kommt."""
    if not DASHBOARD_PIN:
        return _host(req) == _INGRESS_HOST
    return _cookie_valid(req.cookies.get(_COOKIE_NAME))

app = FastAPI(title="RunAsAdmin Server")
# Eigenes Jinja2-Environment (umgeht den defekten Starlette/Jinja2-Cache unter Py3.13).
_jinja = Environment(loader=FileSystemLoader("app/templates"), autoescape=True, cache_size=0)
_jinja.policies["json.dumps_kwargs"] = {"sort_keys": False}
import json as _json
_jinja.filters.setdefault("tojson", lambda v, **_: _json.dumps(v))


def _fmt_ts(ts):
    import datetime
    try:
        return datetime.datetime.fromtimestamp(int(ts)).strftime("%d.%m. %H:%M")
    except Exception:
        return str(ts)


_jinja.filters["fmt_ts"] = _fmt_ts


# Event-Typ -> (Icon, lesbarer Text). {name} wird aus dem Detail gefuellt.
_EVENT_LABELS = {
    "timeadmin.granted":        ("🔓", "Adminrechte gewährt"),
    "timeadmin.revoked":        ("🔒", "Adminrechte beendet"),
    "timeadmin.denied":         ("🚫", "Anfrage abgelehnt"),
    "timeadmin.local_pin_wrong":("⚠️", "Falsche PIN eingegeben"),
    "launch.success":           ("▶️", "{name} gestartet"),
    "game.launched":            ("🎮", "{name} gestartet"),
    "games.registered":         ("📋", "Freigegebene Apps aktualisiert"),
    "request.persisted":        ("➕", "{name} dauerhaft freigegeben"),
    "request.denied":           ("🚫", "{name} abgelehnt"),
    "app.removed":              ("🗑️", "{name} entfernt"),
    "admin.demoted":            ("⬇️", "Konto heruntergestuft"),
    "admin.permanent_warning":  ("⚠️", "Konto ist dauerhaft Admin"),
    "decision.received":        ("✉️", "Entscheidung erhalten"),
}


def _humanize(events):
    """Macht rohe Events (type+detail-JSON) zu lesbaren Zeilen fuer das Dashboard."""
    out = []
    for e in events:
        icon, text = _EVENT_LABELS.get(e.get("type", ""), ("•", e.get("type", "")))
        name = ""
        d = _parse_detail(e.get("detail"))
        if isinstance(d, dict):
            name = d.get("game") or d.get("Name") or d.get("name") or ""
        try:
            text = text.format(name=name or "Programm")
        except Exception:
            pass
        out.append({"ts": e.get("ts"), "computer": e.get("computer", "?"),
                    "icon": icon, "text": text})
    return out


def render(name: str, **ctx) -> HTMLResponse:
    return HTMLResponse(_jinja.get_template(name).render(**ctx))

db.init()


def check_token(token: str | None):
    """Konstantzeit-Vergleich des PC-Tokens."""
    if not PC_TOKEN or not token or not hmac.compare_digest(token, PC_TOKEN):
        raise HTTPException(status_code=403, detail="Ungueltiges Token")


def _check_parent(req: Request, data: dict | None = None):
    """
    Schutz der Eltern-API (Raycast). Token aus Body-Feld 'Token' (POST) ODER
    Header 'X-RAA-Token' (GET). Eigenes parent_token, NICHT das der Kinder-PCs.
    """
    if not PARENT_TOKEN:
        raise HTTPException(status_code=403, detail="In den Add-on-Optionen ist kein parent_token gesetzt")
    if hmac.compare_digest(PARENT_TOKEN.encode(), PC_TOKEN.encode()):
        raise HTTPException(status_code=403, detail="parent_token muss sich von pc_token unterscheiden")
    token = (data or {}).get("Token") or req.headers.get("X-RAA-Token") or ""
    if not hmac.compare_digest(str(token).encode(), PARENT_TOKEN.encode()):
        raise HTTPException(status_code=403, detail="Ungueltiges parent_token")


async def ha_notify(title: str, message: str, actions: list[dict] | None = None,
                    tag: str | None = None) -> tuple[bool, str]:
    """
    Push ueber den HA-Supervisor an den konfigurierten Notify-Dienst.
    actions = Liste von {"action": "...", "title": "..."} fuer Buttons in der Push.
    tag = Gruppierung, damit eine Folge-Push dieselbe ersetzen/schliessen kann.
    Gibt (ok, detail) zurueck und schreibt bei Problemen eine sichtbare Logzeile.
    """
    if not NOTIFY_SERVICE:
        print("[notify] uebersprungen: Option 'notify_service' ist leer.", flush=True)
        return False, "notify_service ist leer (Add-on-Option setzen)."
    if not SUPERVISOR_TOKEN:
        print("[notify] FEHLER: SUPERVISOR_TOKEN fehlt (homeassistant_api?).", flush=True)
        return False, "SUPERVISOR_TOKEN fehlt."
    # Der Wert soll OHNE 'notify.'-Praefix sein; falls doch gesetzt, tolerant abschneiden.
    svc = NOTIFY_SERVICE
    if svc.startswith("notify."):
        svc = svc[len("notify."):]
    url = f"http://supervisor/core/api/services/notify/{svc}"
    headers = {"Authorization": f"Bearer {SUPERVISOR_TOKEN}"}
    payload: dict = {"title": title, "message": message}
    data_block: dict = {}
    if actions:
        data_block["actions"] = actions
    if tag:
        data_block["tag"] = tag
    if data_block:
        payload["data"] = data_block
    try:
        async with httpx.AsyncClient(timeout=10) as client:
            r = await client.post(url, headers=headers, json=payload)
        if r.status_code < 300:
            print(f"[notify] gesendet an '{svc}' ({r.status_code}).", flush=True)
            return True, f"gesendet ({r.status_code})"
        body = (r.text or "")[:200]
        print(f"[notify] FEHLER {r.status_code} an '{svc}': {body}", flush=True)
        return False, f"HA antwortete {r.status_code}: {body}"
    except Exception as ex:
        print(f"[notify] AUSNAHME an '{svc}': {ex}", flush=True)
        return False, str(ex)


async def _handle_action(action: str):
    """Verarbeitet einen Button-Klick aus der Handy-Push (RAA_<ENTSCHEIDUNG>|<rid>)."""
    if not action or "|" not in action or not action.startswith("RAA_"):
        return
    kind, rid = action.split("|", 1)
    state = {"RAA_ALLOW": "allow", "RAA_ALWAYS": "allow_always",
             "RAA_DENY": "deny"}.get(kind)
    if not state:
        return
    db.decide(rid, state, "handy")
    print(f"[action] {kind} fuer {rid} -> {state}", flush=True)


async def _action_listener():
    """
    Abonniert das HA-Event 'mobile_app_notification_action' ueber die WebSocket-API
    und verarbeitet die Button-Klicks aus den Push-Benachrichtigungen. Laeuft als
    Hintergrund-Task mit automatischem Reconnect. Nutzt den SUPERVISOR_TOKEN.
    """
    import asyncio
    import websockets  # erst hier importieren, damit die App auch ohne Paket startet

    if not SUPERVISOR_TOKEN:
        print("[action] Listener aus: kein SUPERVISOR_TOKEN.", flush=True)
        return

    ws_url = "ws://supervisor/core/api/websocket"
    while True:
        try:
            async with websockets.connect(ws_url, ping_interval=30) as ws:
                # 1) auth_required -> auth senden
                await ws.recv()
                await ws.send(_json.dumps({"type": "auth", "access_token": SUPERVISOR_TOKEN}))
                auth = _json.loads(await ws.recv())
                if auth.get("type") != "auth_ok":
                    print(f"[action] Auth fehlgeschlagen: {auth}", flush=True)
                    await asyncio.sleep(10)
                    continue
                # 2) Event abonnieren
                await ws.send(_json.dumps({"id": 1, "type": "subscribe_events",
                                           "event_type": "mobile_app_notification_action"}))
                print("[action] Listener verbunden, abonniert.", flush=True)
                async for raw in ws:
                    try:
                        m = _json.loads(raw)
                        if m.get("type") == "event":
                            ev_data = m.get("event", {}).get("data", {})
                            await _handle_action(ev_data.get("action", ""))
                    except Exception as ex:
                        print(f"[action] Event-Fehler: {ex}", flush=True)
        except Exception as ex:
            print(f"[action] WS-Verbindung weg ({ex}); neuer Versuch in 10s.", flush=True)
            await asyncio.sleep(10)


@app.on_event("startup")
async def _start_listener():
    import asyncio
    asyncio.create_task(_action_listener())


# ---------------- API fuer die Kinder-PCs ----------------

@app.post("/api/request")
async def api_request(req: Request):
    data = await req.json()
    check_token(data.get("Token"))
    computer = data.get("Computer", "?")
    user = data.get("User", "?")
    rid = data.get("RequestId") or os.urandom(8).hex()
    reason = data.get("Reason") or ""
    app_name = data.get("AppName") or ""
    db.seen(computer)
    install = data.get("Kind") == "install"
    db.add_request(rid, computer, user, reason, "install" if install else "", app_name)
    # Actionable Notification: Buttons direkt in der Handy-Push. Die action-IDs
    # kodieren die Entscheidung + RequestId; der WebSocket-Listener wertet sie aus.
    msg = f"{user} an {computer} möchte 15 Minuten Admin."
    if app_name:
        msg = f"{user} an {computer} möchte '{app_name}' starten (15 Min Admin)."
    if install:
        await ha_notify("Programm angefragt", f"{user} an {computer}: {app_name}",
                        actions=[
                            {"action": f"RAA_ALLOW|{rid}", "title": "Installieren"},
                            {"action": f"RAA_DENY|{rid}",  "title": "Ablehnen"},
                        ],
                        tag=f"raa_{rid}")
        return {"RequestId": rid, "State": "pending"}
    await ha_notify("Adminrechte angefragt", msg,
                    actions=[
                        {"action": f"RAA_ALLOW|{rid}",  "title": "15 Min erlauben"},
                        {"action": f"RAA_ALWAYS|{rid}", "title": "Immer erlauben"},
                        {"action": f"RAA_DENY|{rid}",   "title": "Ablehnen"},
                    ],
                    tag=f"raa_{rid}")
    return {"RequestId": rid, "State": "pending"}


@app.post("/api/status")
async def api_status(req: Request):
    data = await req.json()
    check_token(data.get("Token"))
    r = db.get_request(data.get("RequestId", ""))
    if not r:
        return {"status": "unknown"}
    return {"status": r["state"]}  # pending | allow | deny


@app.post("/api/cancel-status")
async def api_cancel_status(req: Request):
    """Der PC-Dienst pollt, ob ein Not-Aus fuer ihn ansteht (einmalig abgeholt)."""
    data = await req.json()
    check_token(data.get("Token"))
    computer = data.get("Computer", "?")
    # Der Poll traegt die Client-Version mit -> Geraete-Uebersicht aktuell halten.
    db.seen(computer, data.get("Version"))
    return {"cancel": db.take_cancel(computer)}


@app.post("/api/remove-status")
async def api_remove_status(req: Request):
    """Der PC-Dienst pollt, welche App-Freigaben entfernt werden sollen (Namen)."""
    data = await req.json()
    check_token(data.get("Token"))
    computer = data.get("Computer", "?")
    db.seen(computer)
    return {"remove": db.take_removals(computer)}


@app.post("/api/event")
async def api_event(req: Request):
    data = await req.json()
    check_token(data.get("Token"))
    computer = data.get("Computer", "?")
    etype = data.get("Type", "")
    detail = data.get("Detail", "")
    db.seen(computer)
    db.add_event(computer, etype, detail)
    if etype == "timeadmin.granted":
        db.start_session(computer, data.get("User", "?"))
    elif etype == "timeadmin.revoked":
        db.end_session(computer, data.get("Apps", ""))
    elif etype == "game.launched":
        d = _parse_detail(detail)
        db.add_game_launch(computer, d.get("user") or data.get("User", "?"),
                           d.get("game") or "?")
    elif etype == "games.registered":
        d = _parse_detail(detail)
        db.set_registered_games(computer, d.get("games") or [])
    elif etype == "admin.suspicious_alert":
        # Missbrauch waehrend der kurzen Adminrechte: sofort Push an Papa.
        d = _parse_detail(detail)
        proc = d.get("process") or "?"
        await ha_notify(
            title=f"RunAsAdmin: verdaechtige Aktion auf {computer}",
            message=f"Waehrend der kurzen Adminrechte wurde '{proc}' erhoeht gestartet. "
                    "Die Rechte sind entzogen"
                    + (", das Programm ist beendet." if d.get("killed") else ". Das Programm laeuft noch."),
            tag=f"raa_suspicious_{computer}",
        )
    return {"ok": True}


def _parse_detail(detail):
    """Detail ist ein JSON-String (vom PC-Dienst). Robust zu dict parsen."""
    if isinstance(detail, dict):
        return detail
    try:
        v = _json.loads(detail) if detail else {}
        return v if isinstance(v, dict) else {}
    except Exception:
        return {}


# ---------------- Web-Dashboard (HA-Ingress) ----------------

@app.get("/login", response_class=HTMLResponse)
async def login_page(request: Request, fehler: str = ""):
    return render("login.html", fehler=fehler, pin_fehlt=not DASHBOARD_PIN)


@app.post("/login")
async def login(request: Request, pin: str = Form("")):
    host = _host(request)
    if _login_locked(host):
        return RedirectResponse("login?fehler=gesperrt", status_code=303)
    if DASHBOARD_PIN and hmac.compare_digest(pin.encode(), DASHBOARD_PIN.encode()):
        _login_fails.pop(host, None)
        resp = RedirectResponse("./", status_code=303)
        resp.set_cookie(_COOKIE_NAME, _make_cookie(), max_age=_COOKIE_TTL,
                        httponly=True, samesite="lax")
        return resp
    _login_fails.setdefault(host, []).append(time.time())
    return RedirectResponse("login?fehler=1", status_code=303)


@app.get("/", response_class=HTMLResponse)
async def dashboard(request: Request):
    # Eigener Zugangsschutz: Kinder haben zwar ein HA-Login, aber ohne PIN kein
    # Zugriff auf dieses Dashboard.
    if not _authed(request):
        return RedirectResponse("login", status_code=303)
    return render("dashboard.html",
        devices=_devices(),
        pending=db.pending_requests(),
        active=db.active_sessions(),
        events=_humanize(db.recent_events(40)),
        per_day=db.sessions_per_day(),
        top_apps=db.top_apps(),
        top_games=db.top_games(),
        reg_games=db.registered_games(),
        notify_status=request.query_params.get("notify"),
        notify_detail=request.query_params.get("detail", ""),
        notify_configured=bool(NOTIFY_SERVICE),
    )


# PC gilt als online, wenn er sich in den letzten 60 s gemeldet hat (Poll-Intervall
# ist deutlich kleiner). Danach "zuletzt gesehen vor ...".
_ONLINE_WINDOW = 60


def _devices():
    """Geraete-Uebersicht: pro PC Version, online/zuletzt gesehen, Apps, aktive Admin-Zeit."""
    now = int(time.time())
    reg = db.registered_games()
    active = {s["computer"] for s in db.active_sessions()}
    out = []
    for c in db.computers_list():
        last = c.get("last_seen") or 0
        secs = now - last
        out.append({
            "name": c["name"],
            "version": c.get("version") or "?",
            "online": secs <= _ONLINE_WINDOW,
            "last_seen_text": _ago(secs) if last else "nie",
            "apps": reg.get(c["name"], []),
            "admin_active": c["name"] in active,
        })
    return out


def _ago(secs: int) -> str:
    if secs < 60:
        return "gerade eben"
    if secs < 3600:
        return f"vor {secs // 60} Min"
    if secs < 86400:
        return f"vor {secs // 3600} Std"
    return f"vor {secs // 86400} Tg"


@app.post("/decide")
async def decide(request: Request, request_id: str = Form(...), action: str = Form(...)):
    if not _authed(request):
        raise HTTPException(status_code=403, detail="Nicht angemeldet")
    # allow_always = dauerhaft erlauben (Client traegt das Programm dann fest ein).
    if action == "allow_always":
        state = "allow_always"
    elif action == "allow":
        state = "allow"
    else:
        state = "deny"
    db.decide(request_id, state, "dashboard")
    return RedirectResponse("./", status_code=303)


@app.post("/cancel")
async def cancel(request: Request, computer: str = Form(...)):
    """Not-Aus vom Dashboard: der betroffene PC beendet die Admin-Zeit beim naechsten Poll."""
    if not _authed(request):
        raise HTTPException(status_code=403, detail="Nicht angemeldet")
    db.request_cancel(computer)
    return RedirectResponse("./", status_code=303)


@app.post("/remove-game")
async def remove_game(request: Request, computer: str = Form(...), game: str = Form(...)):
    """App-Freigabe vom Dashboard entfernen: der PC holt das beim naechsten Poll ab."""
    if not _authed(request):
        raise HTTPException(status_code=403, detail="Nicht angemeldet")
    db.request_remove(computer, game)
    return RedirectResponse("./", status_code=303)


@app.post("/test-notify")
async def test_notify(request: Request):
    """Schickt eine Test-Push, um die notify_service-Einstellung zu pruefen."""
    if not _authed(request):
        raise HTTPException(status_code=403, detail="Nicht angemeldet")
    ok, detail = await ha_notify("RunAsAdmin – Test",
                                 "Test-Benachrichtigung vom RunAsAdmin-Add-on. Wenn du das liest, funktioniert es! ✅")
    return RedirectResponse(f"./?notify={'ok' if ok else 'err'}&detail={detail[:160]}", status_code=303)


@app.get("/api/health")
async def health():
    return JSONResponse({"ok": True, "token_set": bool(PC_TOKEN)})


# Chart.js lokal ausliefern (same-origin) – ueber HA-Ingress/Zoraxy blockiert die
# CSP externe CDN-Skripte, dann blieben die Diagramme leer. Datei liegt im Add-on.
_CHARTJS = os.path.join(os.path.dirname(__file__), "static", "chart.umd.min.js")


@app.get("/static/chart.js")
async def chartjs():
    return FileResponse(_CHARTJS, media_type="application/javascript")


# ---------------- Eltern-API (Raycast-Plugin) ----------------
# JSON rein/raus, mit parent_token geschuetzt (Body 'Token' oder Header 'X-RAA-Token').
# Spiegelt die Dashboard-Aktionen, aber ohne Cookie/Formular/Redirect.

@app.get("/api/parent/overview")
async def parent_overview(req: Request):
    _check_parent(req)
    return {
        "devices": _devices(),
        "pending": db.pending_requests(),
        "active": db.active_sessions(),
    }


@app.post("/api/parent/decide")
async def parent_decide(req: Request):
    data = await req.json()
    _check_parent(req, data)
    rid = data.get("RequestId", "")
    action = data.get("Action", "")
    if action not in ("allow", "allow_always", "deny"):
        raise HTTPException(status_code=400, detail="Action muss allow|allow_always|deny sein")
    if not rid:
        raise HTTPException(status_code=400, detail="RequestId fehlt")
    db.decide(rid, action, "raycast")
    return {"ok": True, "request_id": rid, "state": action}


@app.post("/api/parent/cancel")
async def parent_cancel(req: Request):
    data = await req.json()
    _check_parent(req, data)
    computer = data.get("Computer", "")
    if not computer:
        raise HTTPException(status_code=400, detail="Computer fehlt")
    db.request_cancel(computer)
    return {"ok": True, "computer": computer}


@app.post("/api/parent/remove")
async def parent_remove(req: Request):
    data = await req.json()
    _check_parent(req, data)
    computer = data.get("Computer", "")
    game = data.get("Game", "")
    if not computer or not game:
        raise HTTPException(status_code=400, detail="Computer und Game noetig")
    db.request_remove(computer, game)
    return {"ok": True, "computer": computer, "game": game}


@app.post("/api/parent/cleanup")
async def parent_cleanup(req: Request):
    """Einmalige Bereinigung alter Statistik-Daten (System.String[] / '?'-Spiele)."""
    data = await req.json()
    _check_parent(req, data)
    return {"ok": True, **db.cleanup_stats()}
