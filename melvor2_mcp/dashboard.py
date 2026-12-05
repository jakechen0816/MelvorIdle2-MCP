"""Standalone visual web dashboard for Melvor Idle 2 Plan Scheduler & State.

Serves dashboard/index.html on http://127.0.0.1:17818 (configurable):
  - When the game bridge (127.0.0.1:17817) is reachable, proxies live API calls
    (/ping, /state, /plan/*, /health, /quests, ...) transparently.
  - When the game is closed (or bridge doesn't have /health yet), falls back
    gracefully to reading the latest .sav file, melvor2_plan.json, and
    logs/melvor2_compat_report.json on disk.

Run:
    python -m melvor2_mcp.dashboard [--port 17818] [--open]
"""

from __future__ import annotations

import argparse
import json
from functools import lru_cache
import os
import socket
import urllib.error
import urllib.request
import webbrowser
from urllib.parse import parse_qs, urlparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from .paths import data_dir
from .plan_validator import KNOWLEDGE_DIR, compute_offline_mastery, search_knowledge_data
from .save_io import active_save, load_save

HERE = Path(__file__).resolve().parent
HTML_PATH = HERE.parent / "dashboard" / "index.html"
KB_HTML_PATH = HERE.parent / "dashboard" / "knowledge.html"
BRIDGE_PORT = int(os.environ.get("MELVOR2_BRIDGE_PORT", "17817"))


def _data_dir() -> Path:
    return data_dir()


def _bridge_up() -> bool:
    try:
        with socket.socket() as s:
            s.settimeout(0.25)
            return s.connect_ex(("127.0.0.1", BRIDGE_PORT)) == 0
    except Exception:
        return False


def _proxy(method: str, path: str, body: bytes | None) -> tuple[int, bytes, str] | None:
    if not _bridge_up():
        return None
    url = f"http://127.0.0.1:{BRIDGE_PORT}{path}"
    req = urllib.request.Request(
        url,
        data=body if method == "POST" else None,
        method=method,
        headers={"Content-Type": "application/json; charset=utf-8"} if body else {},
    )
    try:
        with urllib.request.urlopen(req, timeout=5) as resp:
            raw = resp.read()
            ctype = resp.headers.get("Content-Type", "application/json; charset=utf-8")
            return resp.status, raw, ctype
    except urllib.error.HTTPError as e:
        return e.code, e.read(), "application/json; charset=utf-8"
    except Exception:
        return None


def _offline_state() -> dict:
    p = active_save()
    if p is None:
        return {"error": "未找到本地存档文件"}
    s = load_save(p)
    h = s.header
    q = s.quests()
    mg = compute_offline_mastery(s).get("skills", {})
    q_map = q.get("quests", {})
    active_ids = [qid for qid, qv in q_map.items() if qv.get("state") == "InProgress"]
    claim_ids = [qid for qid, qv in q_map.items() if qv.get("state") == "Completed"]
    q_summary = dict(q.get("summary", {}))
    q_summary["active_ids"] = active_ids
    q_summary["claimable_ids"] = claim_ids
    skills_dict = {}
    for sk in s.skills():
        sname = sk["id"].split(":")[-1]
        m = mg.get(sname) or {}
        skills_dict[sname] = {
            "level": sk["level"],
            "xp": int(sk["xp"]),
            "mastery_rank": m.get("rank_number", 1),
            "mastery_rank_name": m.get("rank_name"),
            "mastery_points": m.get("points", 0),
            "mastery_total": m.get("total_points", 0),
            "mastery_pct": m.get("percent", 0.0),
            "to_next_rank": m.get("points_to_next_rank", 0),
            "next_rank_bonus": m.get("next_rank_bonus"),
        }
    return {
        "character": h.character_name,
        "total_level": h.total_level,
        "gold_pieces": h.gp,
        "currencies": s.currencies(),
        "active": {"entity": h.active_entity_name, "action": h.active_action_name},
        "skills": skills_dict,
        "quests_summary": q_summary,
        "offline_fallback": True,
    }


def _offline_plan() -> dict:
    p = _data_dir() / "melvor2_plan.json"
    if p.is_file():
        try:
            return json.loads(p.read_text(encoding="utf-8"))
        except Exception as e:
            return {"status": "error", "status_reason": str(e)}
    return {"status": "idle"}


def _offline_health() -> dict:
    p = _data_dir() / "logs" / "melvor2_compat_report.json"
    if p.is_file():
        try:
            return json.loads(p.read_text(encoding="utf-8"))
        except Exception:
            pass
    return {
        "status": "healthy" if _bridge_up() else "offline",
        "compatible": True,
        "report_file": str(p),
        "note": "部署 v2.1 桥接后将提供完整实时 EA 反射自检报告",
    }


_KB_TOP = ["README", "quests", "mastery", "mechanics", "planning", "interlinks"]


def _kb_docs() -> list[dict]:
    docs: list[dict] = []

    def add(doc_id: str, path: Path, group: str) -> None:
        if not path.is_file():
            return
        title = doc_id
        try:
            with path.open(encoding="utf-8") as f:
                for line in f:
                    if line.startswith("# "):
                        title = line[2:].strip()
                        break
        except OSError:
            pass
        docs.append({"id": doc_id, "title": title, "group": group})

    for name in _KB_TOP:
        add(name, KNOWLEDGE_DIR / (name + ".md"), "总览")
    skills = KNOWLEDGE_DIR / "skills"
    if skills.is_dir():
        for p in sorted(skills.glob("*.md")):
            add("skills/" + p.stem, p, "技能")
    return docs


_ZH_EXTRA = {
    "Triangle": "三角克制", "Element": "元素克制", "CombatAreas": "普通战斗区域", "Dungeons": "地下城",
    "Slayer": "屠戮", "Melee": "近战", "Ranged": "远程", "Magic": "魔法",
}


def _po_zh() -> dict:
    """English -> Chinese from the game's own zh_CN.po (short, single-line msgids only)."""
    p = KNOWLEDGE_DIR / "data" / "zh_CN.po"
    out: dict[str, str] = {}
    if not p.is_file():
        return out
    try:
        mid = mstr = None
        cur = None

        def flush() -> None:
            if mid and mstr and mid != mstr and len(mid) <= 48 and "%" not in mid and "{" not in mid \
                    and "\n" not in mid and ". " not in mid and "[" not in mid:
                out.setdefault(mid, mstr)

        for line in p.read_text(encoding="utf-8").splitlines():
            if line.startswith("msgid "):
                flush()
                mid, mstr, cur = json.loads(line[6:]), None, "id"
            elif line.startswith("msgstr "):
                mstr, cur = json.loads(line[7:]), "str"
            elif line.startswith('"'):
                v = json.loads(line)
                if cur == "id" and mid is not None:
                    mid += v
                elif cur == "str" and mstr is not None:
                    mstr += v
            elif not line.strip():
                flush()
                mid = mstr = cur = None
        flush()
    except Exception:  # noqa: BLE001
        pass
    return out


@lru_cache(maxsize=1)
def _kb_zh_cached() -> dict:
    zh = _po_zh()
    for k in list(zh):
        nk = k.replace(" ", "")
        if nk != k:
            zh.setdefault(nk, zh[k])
    try:
        for line in HTML_PATH.read_text(encoding="utf-8").splitlines():
            if line.startswith("const ZH = "):
                zh.update(json.loads(line[len("const ZH = "):].rstrip().rstrip(";")))
                break
    except Exception:  # noqa: BLE001
        pass
    zh.update(_ZH_EXTRA)
    return zh


def _kb_zh() -> dict:
    """English -> Chinese name map: game .po (base) < dashboard ZH < manual extras."""
    return _kb_zh_cached()


def _kb_icon_map() -> dict:
    p = KNOWLEDGE_DIR / "data" / "icon_map.json"
    try:
        return json.loads(p.read_text(encoding="utf-8")) if p.is_file() else {}
    except Exception:  # noqa: BLE001
        return {}


def _kb_read(doc_id: str) -> str | None:
    ok = {d["id"] for d in _kb_docs()}
    if doc_id not in ok:
        return None
    return (KNOWLEDGE_DIR / (doc_id + ".md")).read_text(encoding="utf-8")


class DashboardHandler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args) -> None:
        pass

    def _send(self, code: int, body: bytes, ctype: str = "application/json; charset=utf-8", cors: bool = False) -> None:
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        if cors:  # read-only public data; lets the in-game page (127.0.0.1:17817) read the icon map
            self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _send_json(self, obj: dict, code: int = 200) -> None:
        self._send(code, json.dumps(obj, ensure_ascii=False).encode("utf-8"))

    def do_GET(self) -> None:
        path = self.path.split("?", 1)[0].rstrip("/") or "/"
        if path == "/kb":
            self._send(200, KB_HTML_PATH.read_bytes(), "text/html; charset=utf-8")
            return
        if path.startswith("/kb/"):
            qs = parse_qs(urlparse(self.path).query)
            if path == "/kb/list":
                self._send_json({"docs": _kb_docs()})
            elif path == "/kb/iconmap":
                self._send(200, json.dumps(_kb_icon_map(), ensure_ascii=False).encode("utf-8"), cors=True)
            elif path.startswith("/kb/icons/"):
                name = path[len("/kb/icons/"):]
                f = KNOWLEDGE_DIR / "icons" / name
                if "/" in name or "\\" in name or ".." in name or not f.is_file():
                    self._send_json({"error": "no such icon"}, code=404)
                else:
                    data = f.read_bytes()
                    self.send_response(200)
                    self.send_header("Content-Type", "image/webp")
                    self.send_header("Content-Length", str(len(data)))
                    self.send_header("Cache-Control", "public, max-age=86400")
                    self.end_headers()
                    self.wfile.write(data)
            elif path == "/kb/itemdb":
                from .kb_items import build_item_db
                self._send_json(build_item_db())
            elif path == "/kb/zh":
                self._send_json(_kb_zh())
            elif path == "/kb/doc":
                text = _kb_read((qs.get("name") or [""])[0])
                if text is None:
                    self._send_json({"error": "unknown doc"}, code=404)
                else:
                    self._send(200, text.encode("utf-8"), "text/markdown; charset=utf-8")
            elif path == "/kb/search":
                q = (qs.get("q") or [""])[0]
                kind = (qs.get("kind") or [""])[0] or None
                try:
                    self._send_json(search_knowledge_data(q, kind=kind, limit=40))
                except Exception as e:  # noqa: BLE001
                    self._send_json({"error": str(e)}, code=500)
            else:
                self._send_json({"error": "unknown kb path"}, code=404)
            return
        if path in ("/", "/dashboard", "/index.html"):
            self._send(200, HTML_PATH.read_bytes(), "text/html; charset=utf-8")
            return

        proxied = _proxy("GET", self.path, None)
        if proxied is not None:
            code, raw, ctype = proxied
            # If running bridge is v2.0.0 without /health yet, serve graceful fallback
            if path == "/health" and b"unknown path" in raw:
                self._send_json(_offline_health())
                return
            self._send(code, raw, ctype)
            return

        # Offline disk fallbacks
        if path == "/ping":
            self._send_json({"ok": True, "offline_fallback": True, "game_found": False})
        elif path == "/state":
            self._send_json(_offline_state())
        elif path == "/plan/status":
            self._send_json(_offline_plan())
        elif path == "/health":
            self._send_json(_offline_health())
        else:
            self._send_json({"ok": False, "error": "bridge offline"}, code=503)

    def do_POST(self) -> None:
        length = int(self.headers.get("Content-Length", "0") or 0)
        body = self.rfile.read(length) if length > 0 else b"{}"
        proxied = _proxy("POST", self.path, body)
        if proxied is not None:
            code, raw, ctype = proxied
            self._send(code, raw, ctype)
            return
        self._send_json({"ok": False, "error": "游戏桥接未运行，无法执行实时控制"}, code=503)


def main() -> int:
    ap = argparse.ArgumentParser(description="Melvor Idle 2 Plan & Status Web Dashboard")
    ap.add_argument("--port", type=int, default=17818, help="HTTP port (default: 17818)")
    ap.add_argument("--open", action="store_true", help="Open browser automatically")
    args = ap.parse_args()

    url = f"http://127.0.0.1:{args.port}/"
    srv = ThreadingHTTPServer(("127.0.0.1", args.port), DashboardHandler)
    print(f"Melvor Idle 2 Dashboard running at {url} (Ctrl+C to stop)")
    if args.open:
        webbrowser.open(url)
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
