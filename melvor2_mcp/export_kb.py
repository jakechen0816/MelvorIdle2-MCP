"""Export the offline knowledge base as ONE self-contained HTML file.

The result (knowledge/knowledge_offline.html) needs no server and no running game: just
double-click it. It embeds the Markdown docs, the English->Chinese name map and a compact
search corpus (items / quests / shop / enemies / astrology / agility).

Run:  python -m melvor2_mcp.export_kb [--out PATH]
"""

from __future__ import annotations

import argparse
import json
from pathlib import Path

from .dashboard import HTML_PATH, KB_HTML_PATH, _kb_docs, _kb_icon_map, _kb_zh
from .kb_items import build_item_db
from .plan_validator import (
    DATA_DIR,
    KNOWLEDGE_DIR,
    _norm_id,
    load_agility_index,
    load_astrology_index,
    load_items_index,
    load_quests_index,
)


def _entry(row: dict, *hay_parts) -> dict:
    return {"h": " ".join(str(x) for x in hay_parts if x).lower(), "r": row}


def build_corpus() -> dict[str, list[dict]]:
    corpus: dict[str, list[dict]] = {}
    corpus["items"] = [_entry(it, it["id"], it["name"], it.get("name_zh")) for it in load_items_index()]
    corpus["quests"] = [
        _entry(
            {
                "id": q["id"], "name": q["name"], "name_zh": q.get("name_zh"), "category": q.get("category"),
                "prereq_quests": q.get("prereq_quests"), "rewards": q.get("rewards"), "step_count": len(q.get("steps") or []),
            },
            q["id"], q["name"], q.get("name_zh"), q.get("category"), q.get("rewards"),
        )
        for q in load_quests_index()
    ]
    raw_path = DATA_DIR / "MelvorBase.json"
    shop, enemies = [], []
    if raw_path.is_file():
        objs = json.loads(raw_path.read_text(encoding="utf-8")).get("Objects", {})
        for sp in objs.get("ShopPurchase", []):
            sid = _norm_id(sp["Id"])
            nm = sp.get("DisplayName") or ""
            shop.append(_entry({"id": sid, "name": nm, "subcategory": sp.get("Subcategory"), "costs": sp.get("Costs"),
                                "buy_limit": sp.get("DefaultBuyLimit")}, sid, nm))
        for en in objs.get("Enemy", []):
            eid = _norm_id(en["Id"])
            nm = en.get("DisplayName") or ""
            lv = {x["Key"].split(":")[-1]: x["Value"] for x in (en.get("Levels") or [])}
            enemies.append(_entry({"id": eid, "name": nm, "levels": lv}, eid, nm))
    corpus["shop"], corpus["enemies"] = shop, enemies
    corpus["astrology_nodes"] = [
        _entry(n, nid, n.get("name"), n.get("constellation_name"), n.get("bonuses"), n.get("description"), n.get("node_type"))
        for nid, n in load_astrology_index().get("nodes", {}).items()
    ]
    corpus["agility_courses"] = [
        _entry(
            {"id": cid, "name": c.get("name"), "level": c.get("level"), "max_damage": c.get("max_damage"),
             "paths": [{"id": pp["id"], "name": pp["name"], "max_damage": pp["max_damage"], "traps": pp["trap_count"]}
                       for pp in (c.get("paths") or [])]},
            cid, c.get("name"), c.get("location"),
        )
        for cid, c in load_agility_index().get("courses", {}).items()
    ]
    return corpus


def build_html() -> str:
    docs = _kb_docs()
    texts = {d["id"]: (KNOWLEDGE_DIR / (d["id"] + ".md")).read_text(encoding="utf-8") for d in docs}
    data = {"docs": docs, "texts": texts, "zh": _kb_zh(), "icons": _kb_icon_map(), "corpus": build_corpus(), "itemdb": build_item_db()}
    blob = json.dumps(data, ensure_ascii=False, separators=(",", ":")).replace("</", "<\\/")
    html = KB_HTML_PATH.read_text(encoding="utf-8")
    return html.replace("<script>\nconst $ =", "<script>window.KB_DATA = " + blob + ";</script>\n<script>\nconst $ =", 1)


def main() -> int:
    ap = argparse.ArgumentParser(description="Export the knowledge base as a single offline HTML file")
    ap.add_argument("--out", default=str(KNOWLEDGE_DIR / "knowledge_offline.html"))
    args = ap.parse_args()
    out = Path(args.out)
    out.write_text(build_html(), encoding="utf-8")
    print(f"written {out} ({out.stat().st_size / 1024:.0f} KB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
