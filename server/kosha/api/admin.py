# SPDX-License-Identifier: AGPL-3.0-or-later
"""Administration of document workflow profiles (Admin › Rules)."""
from __future__ import annotations

from .. import db, workflows
from ..web import Req, api


@api("GET", "/api/admin/workflows")
def get_workflows(req: Req):
    """The configured profiles, in the order they are tried, and the presets an admin can add."""
    return {"profiles": workflows.profiles(), "presets": workflows.PRESET_PROFILES}


@api("PUT", "/api/admin/workflows", role="admin")
def put_workflows(req: Req):
    """Replace the profiles: ``{"profiles": [...]}``."""
    body = req.body
    raw = body.get("profiles") if isinstance(body, dict) else body
    profiles = workflows.validate_profiles(raw)
    with db.tx():
        db.set_setting(workflows.PROFILES_SETTING, profiles)
        names = ", ".join(p["id"] for p in profiles)
        db.audit(req.uid, "workflow_profiles", "settings", None,
                 f"{len(profiles)} profile(s)" + (f": {names}" if names else ""))
    return {"profiles": profiles}
