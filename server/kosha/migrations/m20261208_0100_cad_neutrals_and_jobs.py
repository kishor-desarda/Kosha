# SPDX-License-Identifier: AGPL-3.0-or-later
"""Neutral CAD derivatives (STEP model, flat-pattern DXF, PDF) kept per file version, and the queue of CAD export
jobs an unattended CAD computer works through (PDF, STEP and DXF on release or on demand).

Written to run safely twice (the PostgreSQL copy tool re-applies changes on emptied tables)."""

SQL = """
CREATE TABLE IF NOT EXISTS version_derivs (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  document_id INTEGER NOT NULL REFERENCES documents(id) ON DELETE CASCADE,
  version INTEGER NOT NULL,
  kind TEXT NOT NULL,
  filename TEXT NOT NULL,
  blob_sha TEXT NOT NULL,
  size INTEGER NOT NULL DEFAULT 0,
  created_at TEXT NOT NULL,
  UNIQUE(document_id, version, kind)
);
CREATE INDEX IF NOT EXISTS ix_version_derivs_doc ON version_derivs(document_id);

CREATE TABLE IF NOT EXISTS cad_jobs (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  document_id INTEGER NOT NULL REFERENCES documents(id) ON DELETE CASCADE,
  version INTEGER NOT NULL,
  revision TEXT NOT NULL DEFAULT '',
  kinds_json TEXT NOT NULL,
  status TEXT NOT NULL DEFAULT 'queued',
  worker_name TEXT NOT NULL DEFAULT '',
  error TEXT NOT NULL DEFAULT '',
  created_by INTEGER,
  created_at TEXT NOT NULL,
  claimed_at TEXT,
  finished_at TEXT
);
CREATE INDEX IF NOT EXISTS ix_cad_jobs_status ON cad_jobs(status);
"""
