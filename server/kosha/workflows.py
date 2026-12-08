# SPDX-License-Identifier: AGPL-3.0-or-later
"""Document workflow profiles (Admin › Rules): which review and release rules apply to which files.

A profile matches documents by document type, by folder path or by make/buy, and then turns individual
checks on or off: releasing straight from In work, an engineer releasing, the material, part-number and
four-eyes requirements, and a change order for every new revision. The first profile that matches wins;
a document that matches no profile keeps Kosha's normal rules, so an installation that never configures
a profile behaves exactly as before. The profiles live in the ``workflow_profiles`` setting.
"""
from __future__ import annotations

import re

from . import db
from .web import ApiError, bad

PROFILES_SETTING = "workflow_profiles"
SLUG = re.compile(r"^[a-z0-9][a-z0-9_-]{0,39}$")
MAKE_BUY = ("make", "buy")
BOOL_DEFAULT = {
    "allow_direct_release": False,
    "engineer_can_release": False,
    "require_material": True,
    "require_four_eyes": True,
    "require_part_number": True,
    # default Kosha lets an engineer revise directly; a strict profile sets this to True
    "require_eco_after_release": False,
}

# Templates an admin adds in one step. They are ordinary profiles: they can be edited after adding.
PRESET_PROFILES: list[dict] = [
    {
        "id": "fast_standard",
        "name": "Standard & commercial parts",
        "match_doc_types": ["part", "model", "drawing"],
        "match_folders": ["Library", "Standard Parts"],
        "match_make_buy": [],
        "allow_direct_release": True,
        "engineer_can_release": True,
        "require_material": False,
        "require_four_eyes": False,
        "require_part_number": True,
        "require_eco_after_release": False,
    },
    {
        "id": "project_docs",
        "name": "Project & customer documents",
        "match_doc_types": ["pdf", "document", "image"],
        "match_folders": ["Projects", "Customer documents"],
        "match_make_buy": [],
        "allow_direct_release": True,
        "engineer_can_release": True,
        "require_material": False,
        "require_four_eyes": False,
        "require_part_number": False,
        "require_eco_after_release": False,
    },
    {
        "id": "engineered_strict",
        "name": "Engineered parts (full review and change order)",
        "match_doc_types": ["part", "assembly", "drawing", "model"],
        "match_folders": [],
        "match_make_buy": ["make"],
        "allow_direct_release": False,
        "engineer_can_release": False,
        "require_material": True,
        "require_four_eyes": True,
        "require_part_number": True,
        "require_eco_after_release": True,
    },
]


def known_doc_types() -> set[str]:
    from .cad import process as cadproc
    return set(cadproc.DOC_TYPES.values()) | {"other"}


def _word_list(raw: dict, field: str, where: str) -> list[str]:
    value = raw.get(field, [])
    if value is None:
        value = []
    if not isinstance(value, list) or not all(isinstance(v, str) for v in value):
        raise bad(f"{where}: {field.replace('_', ' ')} must be a list of words.")
    return [v.strip() for v in value if v and v.strip()]


def validate_profiles(profiles) -> list[dict]:
    """The profiles exactly as they will be stored, or a 400 saying what is wrong with them."""
    if not isinstance(profiles, list):
        raise bad("Workflow profiles must be a list.")
    if len(profiles) > 100:
        raise bad("Keep at most 100 workflow profiles; merge the ones that do the same.")
    types = known_doc_types()
    out: list[dict] = []
    seen: set[str] = set()
    for number, raw in enumerate(profiles, 1):
        if not isinstance(raw, dict):
            raise bad(f"Profile {number} must be an object with an id, a name and its rules.")
        profile_id = raw.get("id")
        if not isinstance(profile_id, str) or not SLUG.match(profile_id):
            raise bad(f"Profile {number}: the id must be a short slug such as fast-standard "
                      "(lowercase letters, digits, - and _, at most 40 characters).")
        where = f"Profile {profile_id}"
        if profile_id in seen:
            raise bad(f"{where} is used twice; give each profile its own id.")
        seen.add(profile_id)
        name = raw.get("name")
        if not isinstance(name, str) or not name.strip():
            raise bad(f"{where} needs a name people will recognise.")
        match_types = [t.lower() for t in _word_list(raw, "match_doc_types", where)]
        unknown = sorted(set(match_types) - types)
        if unknown:
            raise bad(f"{where}: unknown document type{'s' if len(unknown) > 1 else ''} "
                      f"{', '.join(unknown)}. Choose from {', '.join(sorted(types))}.")
        match_folders = _word_list(raw, "match_folders", where)
        match_buy = [b.lower() for b in _word_list(raw, "match_make_buy", where)]
        unknown_buy = sorted(set(match_buy) - set(MAKE_BUY))
        if unknown_buy:
            raise bad(f"{where}: make or buy must be 'make' or 'buy', not {', '.join(unknown_buy)}.")
        # only the match rules that are filled in have to match; a profile with none is the catch-all at the end
        profile = {"id": profile_id, "name": name.strip(), "match_doc_types": match_types,
                   "match_folders": match_folders, "match_make_buy": match_buy}
        for field, default in BOOL_DEFAULT.items():
            value = raw.get(field, default)
            if not isinstance(value, bool):
                raise bad(f"{where}: {field.replace('_', ' ')} must be true or false.")
            profile[field] = value
        out.append(profile)
    return out


def profiles() -> list[dict]:
    """The configured profiles, in the order they are tried. A hand-edited broken profile is ignored."""
    raw = db.get_setting(PROFILES_SETTING)
    if not isinstance(raw, list):
        return []
    out: list[dict] = []
    for raw_profile in raw:
        try:
            out.extend(validate_profiles([raw_profile]))
        except ApiError:
            continue
    return out


def folder_key(folder_id) -> str:
    """The folder path below Kosha, e.g. ``Library/Fasteners`` (profiles ignore the leading ``Kosha/``)."""
    if not folder_id:
        return ""
    from . import lifecycle
    names = [f["name"] for f in lifecycle.folder_path(int(folder_id))]
    if names and names[0].lower() == "kosha":
        names = names[1:]
    return "/".join(names)


def _folder_matches(path: str, wanted: str) -> bool:
    prefix = (wanted or "").replace("\\", "/").strip()
    while prefix.startswith("/"):
        prefix = prefix[1:]
    if prefix.lower().startswith("kosha/"):
        prefix = prefix[6:]
    prefix = prefix.strip("/")
    if not prefix:
        return False
    path, prefix = path.lower(), prefix.lower()
    return path == prefix or path.startswith(prefix + "/")


def profile_for(d: dict, item: dict | None = None) -> dict | None:
    """The first configured profile that matches this document, or None for Kosha's default rules."""
    configured = profiles()
    if not configured:
        return None
    if item is None and d.get("item_id"):
        item = db.one("SELECT * FROM items WHERE id = ?", (d["item_id"],))
    folder = folder_key(d.get("folder_id"))
    doc_type = (d.get("doc_type") or "").lower()
    make_buy = ((item or {}).get("make_buy") or "").lower()
    for profile in configured:
        if profile["match_doc_types"] and doc_type not in profile["match_doc_types"]:
            continue
        if profile["match_folders"] and not any(_folder_matches(folder, f) for f in profile["match_folders"]):
            continue
        if profile["match_make_buy"] and make_buy not in profile["match_make_buy"]:
            continue
        return profile
    return None


def summary(profile: dict | None) -> dict | None:
    """The small name badge the document page shows, or None."""
    return {"id": profile["id"], "name": profile["name"]} if profile else None
