# SPDX-License-Identifier: AGPL-3.0-or-later
"""Projects API: a light record (code, name, customer, status, dates) that inputs and parts belong to."""
from __future__ import annotations

from .. import apisafety, db, projects
from ..inputs import library
from ..web import Req, api, as_bool, bad, not_found


def _body(req: Req) -> dict:
    return dict(req.body) if isinstance(req.body, dict) else {}


def _out(user: dict, p: dict, counts: dict | None = None) -> dict:
    out = projects.summary(p)
    out["input_count"] = (counts if counts is not None else library.count_by(user, "project", [p["id"]])).get(p["id"], 0)
    return out


@api("GET", "/api/projects/folder-template")
def get_folder_template(req: Req):
    return {"folders": projects.folder_set()}


@api("PUT", "/api/projects/folder-template", role="admin")
def put_folder_template(req: Req):
    raw = req.b("folders")
    if not isinstance(raw, list):
        raise bad("folders must be a list of folder names.")
    saved = projects.set_folder_set(req.user, raw)
    if as_bool(req.b("apply_to_open")):
        for r in db.rows("SELECT id FROM projects WHERE status = 'open'"):
            projects.ensure_project_folders(req.uid, r["id"], apply_template=True)
    return {"folders": saved}


@api("GET", "/api/projects")
def list_projects(req: Req):
    """Projects, open ones first. ``q`` searches code, name and customer; ``status`` is open or closed."""
    try:
        limit = int(req.q("limit") or 200)
    except ValueError:
        raise bad("limit must be a number.")
    rows = projects.search(req.q("q") or "", req.q("status") or "", limit)
    counts = library.count_by(req.user, "project", [r["id"] for r in rows])     # only inputs you may see
    return {"projects": [_out(req.user, r, counts) for r in rows]}


@api("POST", "/api/projects", role="engineer")
def create_project(req: Req):
    return {"project": _out(req.user, projects.create(req.user, _body(req)))}


@api("GET", "/api/projects/{id:int}")
def get_project(req: Req):
    p = projects.project_or_404(req.int_param("id"))
    out = _out(req.user, p)
    out["items"] = projects.items_of(p["id"])
    out["documents"] = projects.documents_of(p["id"])
    out["folders"] = projects.folder_tree(p["id"])
    out["machines"] = projects.machines_of(p["id"])
    out["transmittals"] = projects.transmittals_of(p["id"])
    out["created_by_name"] = db.scalar("SELECT full_name FROM users WHERE id = ?", (p["created_by"],)) or ""
    return {"project": out}


@api("POST", "/api/projects/{id:int}/folders", role="engineer")
def project_folders(req: Req):
    """Initialize standard template folders (if no name is given) or create a subfolder inside the project."""
    pid = req.int_param("id")
    name = (req.b("name") or "").strip()
    if not name:
        fid = projects.ensure_project_folders(req.uid, pid, apply_template=True)
        return {"folder_id": fid, "folders": projects.folder_tree(pid)}
    parent_id = req.b("parent_id")
    created = projects.create_subfolder(req.user, pid, int(parent_id) if parent_id else None, name)
    return {"folder": created, "folders": projects.folder_tree(pid)}


@api("POST", "/api/projects/{id:int}/upload", role="engineer")
def upload_project_docs(req: Req):
    """Upload document(s) into a project folder, auto-creating items and linking everything to the project."""
    pid = req.int_param("id")
    files = req.files.get("file") or req.files.get("files") or []
    if not files:
        raise bad("Choose at least one file to upload.")
    fid_raw = req.b("folder_id")
    fid = int(fid_raw) if fid_raw and str(fid_raw).isdigit() else None
    auto_code = as_bool(req.b("auto_code", True))
    return projects.upload_documents(
        req.user, pid, fid, files,
        part_number=req.b("part_number") or "",
        description=req.b("description") or "",
        material=req.b("material") or "",
        auto_code=auto_code,
        comment=req.b("comment") or "",
    )


@api("PATCH", "/api/projects/{id:int}", role="engineer")
def update_project(req: Req):
    apisafety.guard(req, "projects", req.int_param("id"), "this project")
    p = projects.update(req.user, req.int_param("id"), _body(req))
    with db.tx():
        apisafety.bump("projects", req.int_param("id"), req.uid)
        p = projects.project_or_404(req.int_param("id"))
    return {"project": _out(req.user, p)}


@api("POST", "/api/projects/{id:int}/items", role="engineer")
def link_item(req: Req):
    """Link a part to the project, by ``item_id`` or ``part_number``."""
    pid = req.int_param("id")
    item_id = req.b("item_id")
    if not item_id and req.b("part_number"):
        item_id = db.scalar("SELECT id FROM items WHERE part_number = ? COLLATE NOCASE",
                            (str(req.b("part_number")).strip(),))
        if not item_id:
            raise not_found(f"There is no part {req.b('part_number')}.")
    try:
        item_id = int(item_id)
    except (TypeError, ValueError):
        raise bad("Choose a part to link.")
    projects.link_item(req.user, pid, item_id)
    return {"items": projects.items_of(pid)}


@api("DELETE", "/api/projects/{id:int}/items/{item_id:int}", role="engineer")
def unlink_item(req: Req):
    pid = req.int_param("id")
    projects.unlink_item(req.user, pid, req.int_param("item_id"))
    return {"items": projects.items_of(pid)}


@api("POST", "/api/projects/{id:int}/documents", role="engineer")
def link_document(req: Req):
    """Link a document to the project, by ``document_id``."""
    pid = req.int_param("id")
    try:
        doc_id = int(req.b("document_id"))
    except (TypeError, ValueError):
        raise bad("Choose a document to link.")
    projects.link_document(req.user, pid, doc_id)
    return {"documents": projects.documents_of(pid)}


@api("DELETE", "/api/projects/{id:int}/documents/{doc_id:int}", role="engineer")
def unlink_document(req: Req):
    pid = req.int_param("id")
    projects.unlink_document(req.user, pid, req.int_param("doc_id"))
    return {"documents": projects.documents_of(pid)}


@api("POST", "/api/projects/{id:int}/machines", role="engineer")
def link_machine(req: Req):
    """Link an existing recorded machine to the project, by ``machine_id``."""
    pid = req.int_param("id")
    try:
        mid = int(req.b("machine_id"))
    except (TypeError, ValueError):
        raise bad("Choose a machine to link.")
    projects.link_machine(req.user, pid, mid)
    return {"machines": projects.machines_of(pid)}


@api("DELETE", "/api/projects/{id:int}/machines/{machine_id:int}", role="engineer")
def unlink_machine(req: Req):
    pid = req.int_param("id")
    projects.unlink_machine(req.user, pid, req.int_param("machine_id"))
    return {"machines": projects.machines_of(pid)}
