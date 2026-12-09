# SPDX-License-Identifier: AGPL-3.0-or-later
"""Projects: a light record that inputs and items belong to.

A project has a code (unique, case-insensitive), a name, a customer (free text), a status (open or
closed) and dates. It is not a project-management tool: it only groups reference material and parts.
Projects are never deleted; closing one keeps everything that belongs to it.

A sales order booked in the ERP creates its project (specification 6.2): code PRJ-26-041, the customer, the
delivery date, and the standard folder set under Projects/ (*GA and layout*, *Design*, *Customer documents*,
*Purchase*, *Manuals*; the admin can change the set). The same sales order never makes a second project.
"""
from __future__ import annotations

import re
from datetime import date

from . import access, db
from .web import bad, conflict, not_found

STATUSES = ("open", "closed")
STATUS_LABEL = {"open": "Open", "closed": "Closed"}
CODE_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9 ._/\-]{0,39}$")
FIELDS = ("code", "name", "customer", "status", "start_date", "due_date", "description")
FOLDER_SET = ["GA and layout", "Design", "Customer documents", "Purchase", "Manuals"]


def clean_date(value, label: str) -> str | None:
    """Accept YYYY-MM-DD (or empty). Returns the ISO date or None."""
    v = str(value or "").strip()
    if not v:
        return None
    try:
        return date.fromisoformat(v[:10]).isoformat()
    except ValueError:
        raise bad(f"{label} must be a date like 2026-10-13.")


def clean_code(code) -> str:
    c = re.sub(r"\s+", " ", str(code or "").strip())
    if not CODE_RE.match(c):
        raise bad("A project code needs 1 to 40 letters or digits; dots, dashes, slashes and spaces are allowed "
                  "inside it (e.g. PRJ-2026-014).")
    return c


def project_or_404(pid: int) -> dict:
    p = db.one("SELECT * FROM projects WHERE id = ?", (pid,))
    if not p or not access.scope().can_see_project(pid):
        raise not_found("Project not found")
    return p


def _values(data: dict, current: dict | None = None) -> dict:
    out: dict = {}
    if "code" in data or current is None:
        out["code"] = clean_code(data.get("code"))
        out["code_key"] = out["code"].upper()
    for k in ("name", "customer", "description"):
        if k in data:
            out[k] = str(data.get(k) or "").strip()[:2000 if k == "description" else 200]
    if "status" in data:
        s = str(data.get("status") or "").strip().lower()
        if s not in STATUSES:
            raise bad("Status must be open or closed.")
        out["status"] = s
        if current is None or current["status"] != s:
            out["closed_at"] = db.now() if s == "closed" else None
    if "start_date" in data:
        out["start_date"] = clean_date(data.get("start_date"), "Start date")
    if "due_date" in data:
        out["due_date"] = clean_date(data.get("due_date"), "Due date")
    start = out.get("start_date", current["start_date"] if current else None)
    due = out.get("due_date", current["due_date"] if current else None)
    if start and due and due < start:
        raise bad("The due date is before the start date.")
    return out


def create(user: dict, data: dict) -> dict:
    vals = _values(data)
    if not vals.get("name"):
        vals["name"] = ""
    create_folder = bool(data.get("create_folder", True))
    now = db.now()
    with db.tx():
        if db.scalar("SELECT id FROM projects WHERE code_key = ?", (vals["code_key"],)):
            raise conflict(f"There is already a project {vals['code']}.", "duplicate_code")
        folder_id = None
        if create_folder:
            from .lifecycle import ensure_folder_path
            safe = re.sub(r'[\\/:*?"<>|]', " ", vals.get("customer") or vals.get("name") or "")[:60].strip()
            folder_name = f"{vals['code']} {safe}" if safe else vals["code"]
            folder_id = ensure_folder_path(f"Projects/{folder_name}", user["id"])
            for sub in folder_set():
                ensure_folder_path(f"Projects/{folder_name}/{sub}", user["id"])
        pid = db.insert("projects", {**vals, "status": vals.get("status", "open"), "folder_id": folder_id,
                                     "created_by": user["id"], "created_at": now, "updated_at": now})
        db.audit(user["id"], "project_create", "project", pid, vals["code"])
    return project_or_404(pid)


def update(user: dict, pid: int, data: dict) -> dict:
    with db.tx():
        p = project_or_404(pid)
        vals = _values({k: v for k, v in data.items() if k in FIELDS}, p)
        if "code_key" in vals and vals["code_key"] != p["code_key"] and \
                db.scalar("SELECT id FROM projects WHERE code_key = ? AND id != ?", (vals["code_key"], pid)):
            raise conflict(f"There is already a project {vals['code']}.", "duplicate_code")
        if not vals:
            return p
        vals["updated_at"] = db.now()
        db.update("projects", pid, vals)
        db.audit(user["id"], "project_update", "project", pid, ",".join(k for k in vals if k != "updated_at"))
    if "code" in vals or "name" in vals or "customer" in vals:
        from . import inputs          # inputs search their project codes and names
        inputs.library.reindex_where("SELECT input_id FROM input_projects WHERE project_id = ?", (pid,))
    return project_or_404(pid)


def link_item(user: dict, pid: int, item_id: int) -> bool:
    project_or_404(pid)
    if not db.scalar("SELECT id FROM items WHERE id = ?", (item_id,)):
        raise not_found("Part not found")
    with db.tx():
        if db.scalar("SELECT 1 FROM project_items WHERE project_id = ? AND item_id = ?", (pid, item_id)):
            return False
        db.execute("INSERT INTO project_items (project_id, item_id, created_by, created_at) VALUES (?, ?, ?, ?)",
                   (pid, item_id, user["id"], db.now()))
        db.audit(user["id"], "project_link_item", "project", pid, str(item_id))
    return True


def unlink_item(user: dict, pid: int, item_id: int) -> bool:
    project_or_404(pid)
    with db.tx():
        if not db.scalar("SELECT 1 FROM project_items WHERE project_id = ? AND item_id = ?", (pid, item_id)):
            return False
        db.execute("DELETE FROM project_items WHERE project_id = ? AND item_id = ?", (pid, item_id))
        db.audit(user["id"], "project_unlink_item", "project", pid, str(item_id))
    return True


def items_of(pid: int) -> list[dict]:
    return db.rows("SELECT i.id, i.part_number, i.description, i.item_type, i.state, i.revision FROM project_items pi "
                   "JOIN items i ON i.id = pi.item_id WHERE pi.project_id = ?" + access.scope().items() +
                   " ORDER BY i.part_number", (pid,))


def projects_of_item(item_id: int) -> list[dict]:
    return db.rows("SELECT p.id, p.code, p.name, p.status FROM project_items pi JOIN projects p ON p.id = pi.project_id "
                   "WHERE pi.item_id = ?" + access.scope().projects() + " ORDER BY p.code", (item_id,))


def _descendant_folders(root_id: int) -> list[int]:
    ids = [root_id]
    queue = [root_id]
    while queue:
        cur = queue.pop(0)
        for r in db.rows("SELECT id FROM folders WHERE parent_id = ?", (cur,)):
            ids.append(r["id"])
            queue.append(r["id"])
    return ids


def link_document(user: dict, pid: int, doc_id: int) -> bool:
    project_or_404(pid)
    from . import lifecycle
    lifecycle.doc_or_404(doc_id)
    with db.tx():
        if db.scalar("SELECT 1 FROM project_documents WHERE project_id = ? AND document_id = ?", (pid, doc_id)):
            return False
        db.execute("INSERT INTO project_documents (project_id, document_id, created_by, created_at) VALUES (?, ?, ?, ?)",
                   (pid, doc_id, user["id"], db.now()))
        db.audit(user["id"], "project_link_document", "project", pid, str(doc_id))
    return True


def unlink_document(user: dict, pid: int, doc_id: int) -> bool:
    project_or_404(pid)
    with db.tx():
        if not db.scalar("SELECT 1 FROM project_documents WHERE project_id = ? AND document_id = ?", (pid, doc_id)):
            return False
        db.execute("DELETE FROM project_documents WHERE project_id = ? AND document_id = ?", (pid, doc_id))
        db.audit(user["id"], "project_unlink_document", "project", pid, str(doc_id))
    return True


def documents_of(pid: int) -> list[dict]:
    p = project_or_404(pid)
    sc = access.scope().documents()
    linked = db.rows(
        "SELECT d.id, d.filename, d.part_number, d.description, d.revision, d.latest_version AS version, d.state, d.doc_type, "
        "d.folder_id, d.updated_at FROM project_documents pd JOIN documents d ON d.id = pd.document_id "
        "WHERE pd.project_id = ? AND d.deleted = 0" + sc + " ORDER BY d.filename COLLATE NOCASE", (pid,))
    by_id: dict[int, dict] = {}
    for d in linked:
        by_id[d["id"]] = {**d, "linked": True, "in_folder": False}
    if p.get("folder_id"):
        fids = _descendant_folders(p["folder_id"])
        ph = ",".join("?" * len(fids))
        in_dir = db.rows(
            f"SELECT d.id, d.filename, d.part_number, d.description, d.revision, d.latest_version AS version, d.state, d.doc_type, "
            f"d.folder_id, d.updated_at FROM documents d WHERE d.folder_id IN ({ph}) AND d.deleted = 0" + sc +
            " ORDER BY d.filename COLLATE NOCASE", fids)
        for d in in_dir:
            if d["id"] in by_id:
                by_id[d["id"]]["in_folder"] = True
            else:
                by_id[d["id"]] = {**d, "linked": False, "in_folder": True}
    return sorted(by_id.values(), key=lambda x: (x["filename"] or "").lower())


def projects_of_document(doc_id: int) -> list[dict]:
    rows = db.rows(
        "SELECT p.id, p.code, p.name, p.status FROM project_documents pd JOIN projects p ON p.id = pd.project_id "
        "WHERE pd.document_id = ?" + access.scope().projects() + " ORDER BY p.code", (doc_id,))
    by_id = {r["id"]: {**r, "linked": True} for r in rows}
    doc = db.one("SELECT folder_id FROM documents WHERE id = ?", (doc_id,))
    if doc and doc.get("folder_id"):
        from .lifecycle import folder_path
        fids = [f["id"] for f in folder_path(doc["folder_id"])]
        if fids:
            ph = ",".join("?" * len(fids))
            for r in db.rows(f"SELECT p.id, p.code, p.name, p.status FROM projects p WHERE p.folder_id IN ({ph})"
                             + access.scope().projects() + " ORDER BY p.code", fids):
                by_id.setdefault(r["id"], {**r, "linked": False})
    return sorted(by_id.values(), key=lambda x: x["code"])


def machines_of(pid: int) -> list[dict]:
    project_or_404(pid)
    from . import machines
    return machines.listing(project_id=pid)


def link_machine(user: dict, pid: int, build_id: int) -> bool:
    project_or_404(pid)
    from . import machines
    b = machines.build_or_404(build_id)
    if b.get("project_id") == pid:
        return False
    with db.tx():
        db.update("machine_builds", build_id, {"project_id": pid, "updated_at": db.now()})
        db.audit(user["id"], "project_link_machine", "project", pid, f"{b['serial']} (#{build_id})")
    return True


def unlink_machine(user: dict, pid: int, build_id: int) -> bool:
    project_or_404(pid)
    from . import machines
    b = machines.build_or_404(build_id)
    if b.get("project_id") != pid:
        return False
    with db.tx():
        db.update("machine_builds", build_id, {"project_id": None, "updated_at": db.now()})
        db.audit(user["id"], "project_unlink_machine", "project", pid, f"{b['serial']} (#{build_id})")
    return True


def transmittals_of(pid: int) -> list[dict]:
    project_or_404(pid)
    return db.rows(
        "SELECT id, number, kind, recipient, purpose, order_ref, status, created_at FROM transmittals "
        "WHERE project_id = ? ORDER BY id DESC", (pid,))


def search(q: str = "", status: str = "", limit: int = 200) -> list[dict]:
    where, params = [], []
    if status in STATUSES:
        where.append("p.status = ?")
        params.append(status)
    for t in (q or "").split():
        where.append("(p.code LIKE ? OR p.name LIKE ? OR p.customer LIKE ?)")
        params += [f"%{t}%"] * 3
    sql = ("SELECT p.*, "
           "(SELECT COUNT(*) FROM project_items pi WHERE pi.project_id = p.id) AS item_count, "
           "(SELECT COUNT(*) FROM project_documents pd JOIN documents d ON d.id = pd.document_id "
           " WHERE pd.project_id = p.id AND d.deleted = 0) AS doc_count, "
           "(SELECT COUNT(*) FROM machine_builds mb WHERE mb.project_id = p.id AND mb.deleted_at IS NULL) AS machine_count "
           "FROM projects p WHERE 1 = 1" + "".join(" AND " + w for w in where) + access.scope().projects() +
           " ORDER BY CASE p.status WHEN 'open' THEN 0 ELSE 1 END, p.code_key LIMIT ?")
    return db.rows(sql, [*params, max(1, min(int(limit), 1000))])


def folder_set() -> list[str]:
    return db.get_setting("project_folder_set") or FOLDER_SET


def set_folder_set(user: dict, folders: list[str]) -> list[str]:
    clean: list[str] = []
    seen: set[str] = set()
    for raw in folders:
        name = " ".join(str(raw or "").split()).strip()
        if not name:
            continue
        if any(c in name for c in '\\:*?"<>|'):
            raise bad(f"Folder name '{name}' cannot contain \\ : * ? \" < > |")
        parts = [p.strip() for p in name.split("/") if p.strip()]
        if not parts:
            continue
        joined = "/".join(parts)
        if joined.lower() not in seen:
            seen.add(joined.lower())
            clean.append(joined)
    if not clean:
        raise bad("Give at least one folder name for the project template.")
    db.set_setting("project_folder_set", clean)
    db.audit(user["id"], "project_folder_template", "settings", 0, ", ".join(clean))
    return clean


def ensure_project_folders(user_id: int | None, pid: int, apply_template: bool = True) -> int:
    """Ensure the project has a root folder in Explorer and (optionally) all standard template subfolders."""
    p = project_or_404(pid)
    from .lifecycle import ensure_folder_path, ensure_subfolder
    fid = p.get("folder_id")
    if fid and not db.scalar("SELECT id FROM folders WHERE id = ?", (fid,)):
        fid = None
    if not fid:
        safe = re.sub(r'[\\/:*?"<>|]', " ", p.get("customer") or p.get("name") or "")[:60].strip()
        folder_name = f"{p['code']} {safe}" if safe else p["code"]
        fid = ensure_folder_path(f"Projects/{folder_name}", user_id)
        with db.tx():
            db.update("projects", pid, {"folder_id": fid, "updated_at": db.now()})
    if apply_template:
        for sub in folder_set():
            ensure_subfolder(fid, sub, user_id)
    return fid


def folder_tree(pid: int) -> list[dict]:
    """All folders under a project's root folder, ordered as a tree with direct & total doc counts."""
    p = project_or_404(pid)
    root_id = p.get("folder_id")
    if not root_id or not db.scalar("SELECT id FROM folders WHERE id = ?", (root_id,)):
        return []
    fids = _descendant_folders(root_id)
    ph = ",".join("?" * len(fids))
    rows = db.rows(f"SELECT id, parent_id, name FROM folders WHERE id IN ({ph}) ORDER BY name COLLATE NOCASE", fids)
    by_parent: dict[int | None, list[dict]] = {}
    for r in rows:
        by_parent.setdefault(r["parent_id"], []).append(r)
    sc = access.scope().documents()
    direct_counts = {
        r["folder_id"]: r["n"]
        for r in db.rows(
            f"SELECT d.folder_id, COUNT(*) AS n FROM documents d WHERE d.folder_id IN ({ph}) AND d.deleted = 0"
            + sc + " GROUP BY d.folder_id", fids)
    }
    root_row = next((r for r in rows if r["id"] == root_id), None)
    if not root_row:
        return []

    out: list[dict] = []

    def walk(node: dict, depth: int, rel_parts: list[str]) -> int:
        children = by_parent.get(node["id"], [])
        idx = len(out)
        direct = direct_counts.get(node["id"], 0)
        entry = {
            "id": node["id"],
            "parent_id": node["parent_id"],
            "name": node["name"],
            "depth": depth,
            "path": "/".join(rel_parts),
            "is_root": node["id"] == root_id,
            "direct_count": direct,
            "doc_count": direct,
        }
        out.append(entry)
        total = direct
        for ch in children:
            total += walk(ch, depth + 1, [*rel_parts, ch["name"]])
        out[idx]["doc_count"] = total
        return total

    walk(root_row, 0, [])
    return out


def create_subfolder(user: dict, pid: int, parent_id: int | None, name: str) -> dict:
    root_id = ensure_project_folders(user["id"], pid, apply_template=False)
    allowed = set(_descendant_folders(root_id))
    target_parent = int(parent_id) if parent_id else root_id
    if target_parent not in allowed:
        raise bad("Choose a folder inside this project.")
    clean = " ".join(str(name or "").split()).strip()
    if not clean:
        raise bad("Give the subfolder a name.")
    if any(c in clean for c in '\\:*?"<>|'):
        raise bad("Folder names cannot use \\ : * ? \" < > |")
    from .lifecycle import ensure_subfolder
    new_id = ensure_subfolder(target_parent, clean, user["id"])
    db.audit(user["id"], "project_subfolder", "project", pid, clean)
    return db.one("SELECT id, parent_id, name FROM folders WHERE id = ?", (new_id,))


def _folder_tag(root_id: int, folder_id: int) -> str:
    """Short uppercase code derived from the top-level project subfolder (e.g. ELEC, CALC, MEC)."""
    if folder_id == root_id:
        return "DOC"
    from .lifecycle import folder_path
    path = folder_path(folder_id)
    ids = [f["id"] for f in path]
    if root_id in ids:
        pos = ids.index(root_id)
        if pos + 1 < len(path):
            first = path[pos + 1]["name"]
            m = re.match(r"^[A-Za-z0-9]+", first.strip())
            if m:
                return m.group(0).upper()[:8]
    return "DOC"


def upload_documents(user: dict, pid: int, folder_id: int | None, files: list,
                     part_number: str = "", description: str = "", material: str = "",
                     auto_code: bool = True, comment: str = "") -> dict:
    """Upload files into a project folder, auto-creating parts/codes and linking docs & items to the project."""
    from . import lifecycle
    from .numbering import NumberingService
    p = project_or_404(pid)
    root_id = ensure_project_folders(user["id"], pid, apply_template=False)
    allowed = set(_descendant_folders(root_id))
    target_fid = int(folder_id) if folder_id else root_id
    if target_fid not in allowed:
        raise bad("Choose a folder inside this project.")
    tag = _folder_tag(root_id, target_fid)
    proj_prefix = re.sub(r"[^A-Za-z0-9\-]", "", p["code"].upper())[:24] or f"PRJ{pid}"
    names = lifecycle.user_names()
    results, errors = [], []
    for f in files:
        try:
            props: dict = {}
            pn = part_number.strip().upper() if (len(files) == 1 and part_number.strip()) else ""
            if not pn:
                pn_from_name, _ = lifecycle.parse_name(f.filename)
                pn = pn_from_name
            if not pn and auto_code:
                pn = NumberingService().next_in_series(f"{proj_prefix}-{tag}-", 3, user["id"])
            if pn:
                props["part_number"] = pn
            if description.strip() and len(files) == 1:
                props["description"] = description.strip()
            if material.strip():
                props["material"] = material.strip()
            d = lifecycle.checkin(user, target_fid, f.filename, f.file, comment or f"Added to {p['code']}", False, props)
            link_document(user, pid, d["id"])
            if d.get("item_id"):
                link_item(user, pid, d["item_id"])
            s = lifecycle.doc_summary(d, names)
            s["unchanged"] = d.get("unchanged", False)
            results.append(s)
        except Exception as e:
            errors.append({"filename": f.filename, "error": getattr(e, "message", str(e)),
                           "code": getattr(e, "code", "error")})
    return {"documents": results, "errors": errors}


def from_sales_order(user_id: int | None, number: str, customer: str = "", due_date: str | None = None,
                     name: str = "") -> tuple[dict, bool]:
    """The project of an ERP sales order, made with its folders when it does not exist yet. (project, created)"""
    from .numbering import NumberingService
    number = " ".join(str(number or "").split())[:60]
    if not number:
        raise bad("Give the sales order number.")
    with db.tx():        # one at a time: the same sales order never makes two projects
        existing = db.one("SELECT * FROM projects WHERE sales_order = ? COLLATE NOCASE", (number,))
        if existing:
            return existing, False
        due = clean_date(due_date, "Delivery date") if due_date else None
        customer = " ".join(str(customer or "").split())[:200]
        code = NumberingService().next_in_series(f"PRJ-{date.today():%y}-", 3, user_id)
        from .lifecycle import ensure_folder_path
        safe = re.sub(r'[\\/:*?"<>|]', " ", customer)[:60].strip()
        folder_name = f"{code} {safe}" if safe else code
        top = ensure_folder_path(f"Projects/{folder_name}", user_id)
        for sub in folder_set():
            ensure_folder_path(f"Projects/{folder_name}/{sub}", user_id)
        now = db.now()
        pid = db.insert("projects", {"code": code, "code_key": code.upper(), "name": name or f"Sales order {number}",
                                     "customer": customer, "status": "open", "start_date": date.today().isoformat(),
                                     "due_date": due, "sales_order": number, "folder_id": top,
                                     "created_by": user_id, "created_at": now, "updated_at": now})
        db.audit(user_id, "project_from_sales_order", "project", pid, f"{code} for sales order {number}")
    return db.one("SELECT * FROM projects WHERE id = ?", (pid,)), True


def summary(p: dict) -> dict:
    out = {k: p[k] for k in ("id", "code", "name", "customer", "status", "start_date", "due_date", "closed_at",
                             "description", "created_by", "created_at", "updated_at")}
    out["sales_order"] = p.get("sales_order") or ""
    out["folder_id"] = p.get("folder_id")
    out["status_label"] = STATUS_LABEL.get(p["status"], p["status"])
    for k in ("item_count", "doc_count", "machine_count"):
        if k in p:
            out[k] = p[k]
    return out
