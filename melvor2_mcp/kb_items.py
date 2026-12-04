"""Item cross-reference database for the knowledge-base viewer.

Scans every object in knowledge/data/MelvorBase.json and records, per item, where it
comes from (recipes / drops / shop) and what it is used for (recipe ingredients / costs).
Used by /kb/itemdb and by export_kb (embedded in the offline file).
"""

from __future__ import annotations

import json
from functools import lru_cache

from .plan_validator import DATA_DIR, load_items_index

TYPE_ZH = {
    "ArtisanRecipe": "制作", "CookingRecipe": "烹饪", "FiremakingRecipe": "生火", "HerbloreRecipe": "草药学",
    "WoodcuttingRecipe": "伐木", "MiningRecipe": "采矿", "FishingRecipe": "钓鱼", "ThievingRecipe": "扒窃",
    "FarmingRecipe": "农耕", "GrainMillRecipe": "磨坊", "HuntingAnimal": "狩猎", "RanchingAnimal": "畜牧",
    "Enemy": "敌人掉落", "ShopPurchase": "商店", "ItemUpgrade": "升级", "Dungeon": "地下城", "Quest": "任务",
    "AstrologyConstellation": "占星", "AgilityObstacle": "灵巧障碍", "Pet": "宠物", "MagicSpell": "魔法", "RanchingEnclosure": "牧场围栏", "AgilityCoursePath": "灵巧路径", "AgilityCourse": "灵巧赛道", "HuntingAnimalSpecies": "狩猎物种", "SacrificialAnvilRewardMode": "献祭砧", "FiremakingBonfire": "篝火", "RanchingEnclosureUpgrade": "围栏升级", "FiremakingEvent": "生火事件", "AstralOfferingsRewardMode": "星界供奉", "CombatArea": "战斗区域", "Prayer": "祈祷", "Imbuement": "灌注", "SlayerMaster": "屠戮大师",
}
INGR_FIELDS = {"Ingredients", "Costs", "AutomationCosts", "ItemCosts", "RequiredItems"}
SKIP_FIELDS = {"Requirements", "DisplayRequirements", "AutomationRequirements", "FreeAutoWateringRequirements",
               "AccessRequirements", "Icon", "Media"}
SKIP_TYPES = {"Item", "MasteryGuildTask", "MasteryGuildBonus", "EquipmentSetBonus"}


def _short(ref) -> str:
    return str(ref).split(":")[-1]


def _name(o: dict) -> str:
    n = o.get("DisplayName") or o.get("Name") or o.get("Id")
    if isinstance(n, dict):
        n = n.get("Singular") or next(iter(n.values()), "")
    return str(n)


def _skill_level(o: dict):
    for r in o.get("Requirements") or []:
        if isinstance(r, dict) and str(r.get("Type", "")).endswith(":Level"):
            d = r.get("Data") or {}
            ent = ((d.get("Component") or {}).get("Entity")) or ""
            return _short(ent), d.get("Level")
    return None, None


def _qty(d: dict):
    if "Quantity" in d:
        return d["Quantity"]
    lo, hi = d.get("MinQuantity"), d.get("MaxQuantity")
    if lo is not None:
        return lo if lo == hi else f"{lo}-{hi}"
    return None


def _ingredient_list(o: dict) -> list:
    out = []
    for fld in ("Ingredients", "Costs"):
        v = o.get(fld)
        if isinstance(v, dict):
            for it in v.get("Items") or []:
                out.append([_short(it["Item"]), it.get("Quantity", 1)])
            for cu in v.get("Currencies") or []:
                out.append([_short(cu["Currency"]), cu.get("Quantity", 0)])
    return out


def _walk(node, fld, hits):
    if isinstance(node, dict):
        it = node.get("Item")
        if isinstance(it, str) and ":" in it:
            hits.append((fld, it, node))
        for k, v in node.items():
            if k == "Item":
                continue
            _walk(v, fld, hits)
    elif isinstance(node, list):
        for v in node:
            _walk(v, fld, hits)


@lru_cache(maxsize=1)
def build_item_db() -> dict:
    items = {}
    for it in load_items_index():
        short = _short(it["id"])
        items[short] = {"id": it["id"], "name": it["name"], "zh": it.get("name_zh"), "sell": it.get("sells_for"),
                        "caps": it.get("capabilities") or [], "eq": it.get("equip_type"), "req": it.get("equip_reqs") or [],
                        "src": [], "use": []}
    raw = DATA_DIR / "MelvorBase.json"
    if raw.is_file():
        objs = json.loads(raw.read_text(encoding="utf-8")).get("Objects", {})
        for t, lst in objs.items():
            if t in SKIP_TYPES:
                continue
            for o in lst:
                if not isinstance(o, dict):
                    continue
                seen = set()
                skill, lvl = _skill_level(o)
                base = {"t": t, "tz": TYPE_ZH.get(t, t), "oid": _short(o.get("Id", "")), "n": _name(o)}
                if skill:
                    base["sk"], base["lv"] = skill, lvl
                for fld, val in o.items():
                    if fld in SKIP_FIELDS or not isinstance(val, (dict, list)):
                        continue
                    hits = []
                    _walk(val, fld, hits)
                    for f, ref, node in hits:
                        short = _short(ref)
                        if short not in items:
                            continue
                        key = (short, f, base["oid"], str(node.get("Quantity", "")))
                        if key in seen:
                            continue
                        seen.add(key)
                        rec = dict(base)
                        q = _qty(node)
                        if q is not None:
                            rec["q"] = q
                        if "Chance" in node:
                            rec["p"] = node["Chance"]
                        if "Weight" in node:
                            rec["w"] = node["Weight"]
                        if f in INGR_FIELDS or "Cost" in f or "Ingredient" in f:
                            outs = []
                            for pf in ("Products", "Product"):
                                pv = o.get(pf)
                                h2 = []
                                _walk(pv, pf, h2)
                                outs += [_short(r) for _, r, _ in h2]
                            if t == "ShopPurchase":
                                prov = []
                                _walk(o.get("Provides"), "Provides", prov)
                                outs = [_short(r) for _, r, _ in prov]
                            if outs:
                                rec["to"] = outs[:4]
                            items[short]["use"].append(rec)
                        else:
                            need = _ingredient_list(o)
                            if need:
                                rec["need"] = need
                            if t == "ShopPurchase":
                                rec["need"] = _ingredient_list(o)
                            items[short]["src"].append(rec)
    names = {}
    for short, d in items.items():
        names[d["name"].lower()] = short
    return {"items": items, "names": names}
