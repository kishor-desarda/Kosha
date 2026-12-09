# SPDX-License-Identifier: AGPL-3.0-or-later
"""Neutral CAD derivatives and the CAD export job queue.

A CAD add-in exports **STEP** for a part or assembly and a **flat-pattern DXF** for a sheet-metal part while it
checks the file in; they are kept next to the version they came from (``version_derivs``) and shipped with the
release outputs. When a neutral file is missing (an old release, or a drawing with no PDF), an engineer enqueues a
**CAD job**. An unattended CAD computer claims the oldest queued job, opens the file, exports what was asked for and
uploads it; the server stores the files and, for an already released revision, makes the release outputs again.

A job is claimed atomically, so two CAD computers never take the same one. Every transition is recorded.
"""
from __future__ import annotations

import json
import logging
from pathlib import PurePath

from . import db, lifecycle, store
from .web import bad, conflict, not_found

log = logging.getLogger("kosha.cad_jobs")

KINDS = ("pdf", "step", "dxf", "preview")
STATUSES = ("queued", "running", "done", "failed")
EXTENSIONS = {"pdf": "pdf", "step": "step", "dxf": "dxf", "preview": "png"}


# ------------------------------------------------------- neutral derivatives --

def save_deriv(document_id: int, version: int, kind: str, filename: str, data: bytes) -> tuple[str, int]:
    """Store a neutral file for one version (again replaces it). Returns (sha256, size)."""
    if kind not in KINDS:
        raise bad("Neutral files are pdf, step, dxf or preview.")
    sha, size = store.put_bytes(data)
    with db.tx():
        db.execute("INSERT INTO version_derivs(document_id, version, kind, filename, blob_sha, size, created_at) "
                   "VALUES (?, ?, ?, ?, ?, ?, ?) ON CONFLICT(document_id, version, kind) DO UPDATE SET "
                   "filename = excluded.filename, blob_sha = excluded.blob_sha, size = excluded.size, "
                   "created_at = excluded.created_at",
                   (document_id, version, kind, filename, sha, size, db.now()))
    return sha, size


def find_deriv(document_id: int, version: int, kind: str) -> dict | None:
    return db.one("SELECT * FROM version_derivs WHERE document_id = ? AND version = ? AND kind = ?",
                  (document_id, version, kind))


# ------------------------------------------------------------- job queue --

def _out(row: dict | None) -> dict | None:
    if row is None:
        return None
    job = dict(row)
    try:
        job["kinds"] = json.loads(job.pop("kinds_json") or "[]")
    except (TypeError, ValueError):
        job["kinds"] = []
        job.pop("kinds_json", None)
    return job


def job_or_404(job_id: int) -> dict:
    j = db.one("SELECT * FROM cad_jobs WHERE id = ?", (job_id,))
    if not j:
        raise not_found("CAD job not found")
    return j


def enqueue(document_id: int, kinds, user_id: int | None) -> dict:
    """Ask for neutral files of the document's latest version. Returns the new job."""
    d = lifecycle.doc_or_404(document_id)
    if not isinstance(kinds, (list, tuple)) or not kinds or len(kinds) > len(KINDS):
        raise bad("Ask for one or more of pdf, step, dxf and preview.")
    wanted: list[str] = []
    for k in kinds:
        if not isinstance(k, str) or k not in KINDS:
            raise bad("Ask for one or more of pdf, step, dxf and preview.")
        if k not in wanted:
            wanted.append(k)
    with db.tx():
        jid = db.insert("cad_jobs", {
            "document_id": d["id"], "version": d["latest_version"], "revision": d["revision"],
            "kinds_json": json.dumps(wanted), "status": "queued", "created_by": user_id, "created_at": db.now(),
        })
        db.audit(user_id, "cad_job_enqueue", "document", d["id"],
                 f"{d['filename']} v{d['latest_version']}: {', '.join(wanted)}")
    return _out(job_or_404(jid))


def listing(status: str | None = None) -> list[dict]:
    if status:
        if status not in STATUSES:
            raise bad("Job status is queued, running, done or failed.")
        rows = db.rows("SELECT * FROM cad_jobs WHERE status = ? ORDER BY id", (status,))
    else:
        rows = db.rows("SELECT * FROM cad_jobs ORDER BY id")
    return [_out(r) for r in rows]


def claim(worker_name: str) -> dict | None:
    """Take the oldest queued job, atomically. None when the queue is empty."""
    worker_name = (worker_name or "").strip()[:80]
    if not worker_name:
        raise bad("Say which CAD computer is claiming the job.")
    with db.tx():
        r = db.one("SELECT * FROM cad_jobs WHERE status = 'queued' ORDER BY id LIMIT 1")
        if not r:
            return None
        db.execute("UPDATE cad_jobs SET status = 'running', worker_name = ?, claimed_at = ? "
                   "WHERE id = ? AND status = 'queued'", (worker_name, db.now(), r["id"]))
        r = job_or_404(r["id"])
    d = db.one("SELECT id, filename, ext, folder_id FROM documents WHERE id = ? AND deleted = 0",
               (r["document_id"],))
    sha = db.scalar("SELECT blob_sha FROM versions WHERE document_id = ? AND version = ?",
                    (r["document_id"], r["version"]))
    job = _out(r)
    job.update({
        "filename": d["filename"] if d else "", "ext": d["ext"] if d else "",
        "folder_path": "/".join(f["name"] for f in lifecycle.folder_path(d["folder_id"])) if d else "",
        "latest_sha": sha or "",
    })
    return job


def complete(job_id: int, user: dict, files: dict) -> dict:
    """The CAD computer uploads the exported files; they are kept with the job's version.

    A PDF also becomes the version's viewer, and a released file gets its release outputs made again, so the
    stamped PDF (and STEP/DXF) are available at once."""
    j = job_or_404(job_id)
    if j["status"] == "done":
        return _out(j)
    if j["status"] != "running":
        raise conflict("This CAD job is not running. Claim it again.", "not_running")
    d = db.one("SELECT * FROM documents WHERE id = ? AND deleted = 0", (j["document_id"],))
    if not d:
        raise not_found("The file of this CAD job no longer exists.")
    stem = PurePath(d["filename"]).stem
    saved = {}
    for kind in KINDS:
        part = (files.get(kind) or [])
        if not part:
            continue
        data = part[0].file.read()
        if not data:
            continue
        sha, _size = save_deriv(j["document_id"], j["version"], kind, f"{stem}.{EXTENSIONS[kind]}", data)
        saved[kind] = sha
    if "pdf" in saved:
        with db.tx():
            db.execute("UPDATE versions SET viewer_kind = 'pdf', viewer_sha = ? WHERE document_id = ? AND version = ?",
                       (saved["pdf"], j["document_id"], j["version"]))
    if "preview" in saved:
        with db.tx():
            db.execute("UPDATE versions SET preview_kind = 'png', preview_sha = ? WHERE document_id = ? AND version = ?",
                       (saved["preview"], j["document_id"], j["version"]))
    with db.tx():
        db.execute("UPDATE cad_jobs SET status = 'done', finished_at = ? WHERE id = ?", (db.now(), job_id))
        db.audit(user["id"], "cad_job_complete", "document", j["document_id"],
                 f"{d['filename']} v{j['version']}: {', '.join(sorted(saved)) or 'no files'}")
    if d["state"] in lifecycle.LIVE_STATES:
        from . import outputs
        try:
            outputs.make(d["id"], user)
        except Exception:
            log.exception("Could not make the release outputs of file %s after its CAD job", d["id"])
    return _out(job_or_404(job_id))


def fail(job_id: int, error: str, user: dict) -> dict:
    j = job_or_404(job_id)
    if j["status"] == "done":
        raise conflict("This CAD job has already finished.", "already_done")
    message = " ".join(str(error or "").split())[:1000] or "The CAD computer reported a failure without a message."
    with db.tx():
        db.execute("UPDATE cad_jobs SET status = 'failed', error = ?, finished_at = ? WHERE id = ?",
                   (message, db.now(), job_id))
        db.audit(user["id"], "cad_job_fail", "document", j["document_id"],
                 f"{j['document_id']} v{j['version']}: {message}")
    return _out(job_or_404(job_id))
