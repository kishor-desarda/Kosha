# SPDX-License-Identifier: AGPL-3.0-or-later
"""CAD property mapping: which CAD custom properties fill which part fields, and what a CAD add-in should
write back into a file.

The admin decides the mapping once (Admin › CAD add-ins); it is kept in the ``cad_property_map`` setting.
When a CAD add-in checks a file in, every property that has no standard field is kept on the part as well,
so nothing the designer typed is lost.
"""
from __future__ import annotations

from . import db, projects
from .web import bad, not_found

DEFAULT_MAP = {
    "standard_map": {
        "partno": "part_number",
        "part number": "part_number",
        "part_number": "part_number",
        "part no": "part_number",
        "number": "part_number",
        "drawing no": "part_number",
        "description": "description",
        "title": "description",
        "name": "description",
        "material": "material",
        "weight": "weight_kg",
        "mass": "weight_kg",
        "unitofmeasure": "uom",
        "uom": "uom",
        "unit": "uom",
        "parttype": "make_buy",
        "make_buy": "make_buy",
        "makebuy": "make_buy",
        "finish": "finish",
        "vendor": "vendor",
        "supplier": "vendor",
        "project": "project",
        "revision": "revision",
    },
    "make_buy_values": {
        "manufactured": "make",
        "make": "make",
        "assembly": "make",
        "subassembly": "make",
        "weldment": "make",
        "inhouse": "make",
        "in-house": "make",
        "fabricated": "make",
        "purchased": "buy",
        "buy": "buy",
        "bought": "buy",
        "commercial": "buy",
        "cots": "buy",
    },
    "writeback_map": {
        "part_number": "Number",
        "revision": "Revision",
        "description": "Description",
        "project": "Project",
        "checked_by": "CheckedBy",
        "approved_by": "ApprovedBy",
    },
}

STANDARD_FIELDS = frozenset({
    "part_number", "description", "material", "weight_kg", "uom", "make_buy", "finish", "vendor", "project",
    "revision",
})
MAKE_BUY_TARGETS = frozenset({"make", "buy"})
WRITEBACK_FIELDS = frozenset({"part_number", "revision", "description", "project", "checked_by", "approved_by"})
# kept as a custom property too, so they are visible in the part's property list
ALSO_CUSTOM = frozenset({"finish", "vendor"})
MAX_KEY = 80
MAX_VALUE = 500


def get_config() -> dict:
    """The mapping in use: the defaults, with the saved settings on top. Always all three dictionaries."""
    stored = db.get_setting("cad_property_map") or {}
    cfg = {name: dict(values) for name, values in DEFAULT_MAP.items()}
    if not isinstance(stored, dict):
        return cfg
    for name, defaults in DEFAULT_MAP.items():
        values = stored.get(name)
        if isinstance(values, dict):
            cfg[name] = {**defaults,
                         **{str(k).strip().lower(): v for k, v in values.items() if str(k).strip()}}
    return cfg


def _clean_standard(raw: dict) -> dict:
    out = {}
    for k, v in raw.items():
        key = str(k).strip().lower()
        target = str(v or "").strip().lower()
        if not key or not target:
            continue
        if target not in STANDARD_FIELDS:
            raise bad(f"'{target}' is not a part field a CAD property can fill. Choose one of: "
                      + ", ".join(sorted(STANDARD_FIELDS)) + ".")
        out[key] = target
    return out


def _clean_make_buy(raw: dict) -> dict:
    out = {}
    for k, v in raw.items():
        key = str(k).strip().lower()
        target = str(v or "").strip().lower()
        if not key or not target:
            continue
        if target not in MAKE_BUY_TARGETS:
            raise bad(f"'{target}' is not make or buy. Part-type values must point to make or buy.")
        out[key] = target
    return out


def _clean_writeback(raw: dict) -> dict:
    out = {}
    for k, v in raw.items():
        key = str(k).strip().lower()
        name = str(v or "").strip()[:MAX_KEY]
        if not key or not name:
            continue
        if key not in WRITEBACK_FIELDS:
            raise bad(f"'{key}' is not a part field that can be written back to a CAD file. Choose one of: "
                      + ", ".join(sorted(WRITEBACK_FIELDS)) + ".")
        out[key] = name
    return out


def _input_section(data: dict, name: str, current: dict) -> dict:
    raw = data.get(name, current)
    if not isinstance(raw, dict):
        raise bad(f"{name} must be an object of names and values.")
    return raw


def save_config(user_id: int, data: dict) -> dict:
    """Validate and save the mapping; returns what was saved."""
    data = data if isinstance(data, dict) else {}
    current = get_config()
    cleaned = {
        "standard_map": _clean_standard(_input_section(data, "standard_map", current["standard_map"])),
        "make_buy_values": _clean_make_buy(_input_section(data, "make_buy_values", current["make_buy_values"])),
        "writeback_map": _clean_writeback(_input_section(data, "writeback_map", current["writeback_map"])),
    }
    db.set_setting("cad_property_map", cleaned)
    db.audit(user_id, "cad_property_map", "settings", None, "")
    return cleaned


def _is_unresolved_cad_token(val: str) -> bool:
    s = val.strip()
    u = s.upper().strip('"')
    return (s.startswith('"') and s.endswith('"') and u.startswith("SW-")) or u.startswith("$PRP:") or u.startswith("$PRPSHEET:")


def map_cad_properties(raw: dict) -> dict:
    """Split CAD custom properties into the part's standard fields and the properties Kosha keeps as they are.

    ``standard`` holds the fields of the part (part number, description, material, weight, unit, make or buy,
    finish, vendor); ``custom`` keeps every other non-empty property with its original CAD name and casing;
    ``project_code`` is the project named by the file, when it names one.
    """
    cfg = get_config()
    standard_map = cfg["standard_map"]
    make_buy_values = cfg["make_buy_values"]
    standard: dict = {}
    custom: dict = {}
    project_code = ""
    for name, value in (raw if isinstance(raw, dict) else {}).items():
        key = str(name).strip()
        if not key or value is None:
            continue
        text = value.strip() if isinstance(value, str) else str(value).strip()
        if not text or _is_unresolved_cad_token(text):
            continue
        target = standard_map.get(key.lower())
        if not target:
            custom[key[:MAX_KEY]] = text[:MAX_VALUE]
            continue
        if target == "make_buy":
            mapped = make_buy_values.get(text.lower())
            if mapped:
                standard["make_buy"] = mapped
        elif target == "weight_kg":
            try:
                weight = float(text)
            except (TypeError, ValueError):
                weight = 0.0
            if weight > 0:
                standard["weight_kg"] = weight
        elif target == "project":
            project_code = text
        else:
            standard[target] = text
        if target in ALSO_CUSTOM:
            custom[key[:MAX_KEY]] = text[:MAX_VALUE]
    return {"standard": standard, "custom": custom, "project_code": project_code}


def _last_actor(document_id: int, to_state: str) -> str:
    """Full name of the person who last moved the file to ``to_state`` (empty when it never was there)."""
    return db.scalar("SELECT u.full_name FROM lifecycle_events e JOIN users u ON u.id = e.user_id "
                     "WHERE e.document_id = ? AND e.to_state = ? ORDER BY e.id DESC LIMIT 1",
                     (document_id, to_state)) or ""


def writeback_for_document(doc_id: int) -> dict:
    """The values a CAD add-in should write into the file's custom properties, named as the map says."""
    doc = db.one("SELECT * FROM documents WHERE id = ? AND deleted = 0", (doc_id,))
    if not doc:
        raise not_found("File not found")
    item = db.one("SELECT * FROM items WHERE id = ?", (doc["item_id"],)) if doc["item_id"] else None
    linked = projects.projects_of_document(doc_id)
    if not linked and item:
        linked = projects.projects_of_item(item["id"])
    values = {
        "part_number": (item or {}).get("part_number") or doc["part_number"] or "",
        "revision": doc["revision"] or (item or {}).get("revision") or "",
        "description": (item or {}).get("description") or doc["description"] or "",
        "project": linked[0]["code"] if linked else "",
        "checked_by": _last_actor(doc_id, "in_review"),
        "approved_by": _last_actor(doc_id, "released"),
    }
    out = {}
    for field, cad_name in get_config()["writeback_map"].items():
        value = str(values.get(field) or "").strip()
        if field in values and value:
            out[str(cad_name)] = value
    return out
