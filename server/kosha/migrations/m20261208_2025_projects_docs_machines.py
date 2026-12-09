# SPDX-License-Identifier: AGPL-3.0-or-later
"""Link documents and machine builds directly to projects."""

SQL = """
CREATE TABLE IF NOT EXISTS project_documents (
  project_id INTEGER NOT NULL REFERENCES projects(id),
  document_id INTEGER NOT NULL REFERENCES documents(id),
  created_by INTEGER,
  created_at TEXT NOT NULL,
  PRIMARY KEY (project_id, document_id)
);
CREATE INDEX IF NOT EXISTS ix_project_documents_doc ON project_documents(document_id);
"""


def up(conn):
    cols = {r[1] for r in conn.execute("PRAGMA table_info(machine_builds)").fetchall()}
    if "project_id" not in cols:
        conn.execute("ALTER TABLE machine_builds ADD COLUMN project_id INTEGER REFERENCES projects(id)")
    conn.execute("CREATE INDEX IF NOT EXISTS ix_machine_builds_project ON machine_builds(project_id)")
