"""Extract game icons (items, enemies, skills, animals ...) from the Godot PCK inside Melvor2.exe.

Godot stores 2D textures as .ctex files whose payload is an embedded lossless WebP, so no image
library is needed: we just cut the RIFF/WEBP block out. Output:
  knowledge/icons/<Name>.webp
  knowledge/data/icon_map.json   {"<ShortId>": "<Name>.webp", ...}  (Id of every game object that has an icon)

Run:  python extract_icons.py [path/to/Melvor2.exe]
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path

import extract_offline as eo

HERE = Path(__file__).resolve().parent
DEFAULT_EXE = Path(r"H:/Games/Steam/steamapps/common/Melvor Idle 2/Melvor2.exe")


def webp_from_ctex(blob: bytes) -> bytes | None:
    if blob[:4] != b"GST2":
        return None
    i = blob.find(b"RIFF", 32)
    if i < 0 or blob[i + 8:i + 12] != b"WEBP":
        return None
    size = int.from_bytes(blob[i + 4:i + 8], "little") + 8
    return blob[i:i + size]


def main() -> int:
    exe = Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_EXE
    data = json.loads((HERE / "data" / "MelvorBase.json").read_text(encoding="utf-8"))
    # Id -> asset path, for every object that carries an Assets/ icon
    wanted: dict[str, str] = {}
    bg_ids: set[str] = set()
    prio = ["Item"]
    types = prio + [t for t in data["Objects"] if t not in prio]
    for t in types:
        for obj in data["Objects"][t]:
            if not isinstance(obj, dict) or "Id" not in obj:
                continue
            for key in ("Icon", "Media", "Image", "Sprite", "CoverBackground"):
                v = obj.get(key)
                if isinstance(v, str) and v.startswith("res://Assets/") and v.lower().endswith(".png") and "missing_artwork" not in v:
                    wanted.setdefault(obj["Id"], v)
                    if key == "CoverBackground":
                        bg_ids.add(obj["Id"])
                    break
    print(f"{len(wanted)} objects with icons")

    out_dir = HERE / "icons"
    out_dir.mkdir(exist_ok=True)
    mapping: dict[str, str] = {}
    saved: dict[str, str] = {}
    with exe.open("rb") as f:
        off, _ = eo.find_pck_section(f)
        _, entries = eo.read_pck_index(f, off)
        idx = {p: (o, sz) for p, o, sz, _ in entries}

        def read(p: str) -> bytes | None:
            if p not in idx:
                return None
            o, sz = idx[p]
            f.seek(o)
            return f.read(sz)

        for oid, res in wanted.items():
            asset = res[len("res://"):]
            if asset in saved:
                mapping[oid] = saved[asset]
                continue
            imp = read(asset + ".import")
            if not imp:
                continue
            m = re.search(r'path="res://([^"]+\.ctex)"', imp.decode("utf-8", "replace"))
            if not m:
                continue
            ctex = read(m.group(1))
            webp = webp_from_ctex(ctex) if ctex else None
            if not webp:
                continue
            name = Path(asset).stem + ".webp"
            # keep names unique if two different folders share a stem
            if name in saved.values() and not any(saved.get(a) == name and a == asset for a in saved):
                name = asset.replace("Assets/", "").replace("/", "_").rsplit(".", 1)[0] + ".webp"
            (out_dir / name).write_bytes(webp)
            saved[asset] = name
            mapping[oid] = name

    # Item English names -> icon (the docs list ingredients / products by name, not by id). Items only.
    ip = HERE / "data" / "items_index.json"
    if ip.is_file():
        for it in json.loads(ip.read_text(encoding="utf-8")):
            short = it["id"].split(":")[-1]
            if short in mapping and it.get("name"):
                mapping.setdefault("~" + it["name"], mapping[short])
    # Stand-ins for objects whose own artwork is a placeholder in the game: dungeons -> boss sprite,
    # areas -> first enemy sprite, spells / imbuements -> their element rune.
    fb: set[str] = set()
    for t in ("CombatArea", "Dungeon"):
        for obj in data["Objects"].get(t, []):
            oid = obj.get("Id")
            if oid in mapping:
                continue
            refs = [r.split(":")[-1] for r in re.findall(r"MelvorBase:\w+", json.dumps(obj.get("Enemies") or []))]
            refs = [r for r in refs if r in mapping]
            if refs:
                mapping[oid] = mapping[refs[-1] if t == "Dungeon" else refs[0]]
                fb.add(oid)
    for t in ("MagicSpell", "Imbuement"):
        for obj in data["Objects"].get(t, []):
            oid = obj.get("Id")
            el = str(obj.get("Element") or "").split(":")[-1]
            if oid not in mapping and (el + "Rune") in mapping:
                mapping[oid] = mapping[el + "Rune"]
                fb.add(oid)
    # More stand-ins for objects the game ships without artwork: borrow the icon of the thing they are about.
    def refs(node) -> list[str]:
        """Short ids of every MelvorBase:<Id> mentioned in `node`, in document order."""
        return [r.split(":")[-1] for r in re.findall(r"MelvorBase:\w+", json.dumps(node, ensure_ascii=False))]

    def first_icon(node) -> str | None:
        for r in refs(node):
            if r in mapping and r != "__bg":
                return mapping[r]
        return None

    def comp_entity(node) -> str | None:
        """The skill a modifier / goal belongs to (LocalContext.Component.Entity or Goal.Data.Component.Entity)."""
        for r in re.findall(r'"Entity":\s*"MelvorBase:(\w+)"', json.dumps(node, ensure_ascii=False)):
            if r in mapping:
                return mapping[r]
        return None

    def borrow(otype: str, pick) -> None:
        for obj in data["Objects"].get(otype, []):
            oid = obj.get("Id")
            if not oid or oid in mapping:
                continue
            ic = pick(obj)
            if ic:
                mapping[oid] = ic
                fb.add(oid)

    # fishing spots -> the first fish they give
    borrow("FishingRecipe", lambda o: first_icon(o.get("RandomProducts")))
    # shop purchases -> the item they give, else the skill they affect
    borrow("ShopPurchase", lambda o: first_icon((o.get("Provides") or {}).get("Items")) or comp_entity(o.get("Provides")))
    # equipment set bonuses -> first piece of the set
    borrow("EquipmentSetBonus", lambda o: first_icon(o.get("Items")))
    # mastery guild tasks -> the recipe they ask for, else the skill
    borrow("MasteryGuildTask", lambda o: first_icon(((o.get("Goal") or {}).get("Data") or {}).get("Recipe")) or comp_entity(o.get("Goal")))
    # tasks whose goal names no recipe/skill: the skill is the id prefix (WoodcuttingTask12 -> Woodcutting)
    skill_alias = {"Defence": "Defence_64.webp", "Attack": "Attack.webp", "Hitpoints": "Hitpoints.webp"}
    def task_skill_icon(o) -> str | None:
        pre = re.sub(r"(Pet)?Task\d*$", "", o.get("Id", ""))
        return mapping.get(pre) or (skill_alias[pre] if pre in skill_alias and (out_dir / skill_alias[pre]).is_file() else None)
    borrow("MasteryGuildTask", task_skill_icon)
    # hunting locations ship no artwork (their Icon path is not in the game files) -> the first animal that lives there
    by_loc: dict[str, str] = {}
    for a in data["Objects"].get("HuntingAnimal", []):
        loc = str(a.get("Location") or "").split(":")[-1]
        if loc and loc not in by_loc and a.get("Id") in mapping:
            by_loc[loc] = mapping[a["Id"]]
    borrow("HuntingLocation", lambda o: by_loc.get(o.get("Id", "")))
    # agility obstacles and astrology nodes -> their skill
    borrow("AgilityObstacle", lambda o: mapping.get("Agility"))
    borrow("AstrologyNode", lambda o: comp_entity(o.get("Bonuses")) or mapping.get("Astrology"))
    borrow("AstrologyStarNode", lambda o: comp_entity(o.get("Bonuses")) or mapping.get("Astrology"))
    print(f"{len(fb)} stand-in icons")
    # wide cover backgrounds (combat areas / dungeons): the viewer renders these as thumbnails
    mapping["__bg"] = sorted({mapping[i] for i in bg_ids if i in mapping})
    (HERE / "data" / "icon_map.json").write_text(json.dumps(mapping, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    total = sum(p.stat().st_size for p in out_dir.glob("*.webp"))
    print(f"{len(saved)} icon files, {total / 1e6:.1f} MB, {len(mapping)} ids mapped")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
