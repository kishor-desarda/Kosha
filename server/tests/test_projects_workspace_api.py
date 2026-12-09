# SPDX-License-Identifier: AGPL-3.0-or-later
"""Project workspace: configurable folder template (Admin), project subfolders, document upload with
automatic part creation/linking, direct document links, and project-linked machines (including
opt-in recording before BOM release + BOM sync)."""


def _create_bom_and_release(eng, app, item_id, child_pn, child_folder):
    r = eng.call(
        "POST", "/api/documents/upload",
        files={"file": (f"{child_pn}.dxf", b"0\nSECTION\n0\nEOF\n")},
        fields={"folder_id": child_folder, "part_number": child_pn, "description": "Child part", "material": "SS316"},
    )
    child_doc = r["documents"][0]
    eng.call("POST", f"/api/documents/{child_doc['id']}/state", {"to": "in_review"})
    app.call("POST", f"/api/documents/{child_doc['id']}/state", {"to": "released"})
    bid = eng.call("POST", "/api/boms", {"item_id": item_id})["bom_id"]
    eng.call("PUT", f"/api/boms/{bid}/lines", {
        "lines": [{"item_id": child_doc["item_id"], "qty": 2, "uom": "Nos"}],
    })
    return bid


def test_admin_folder_template_and_project_upload(kosha):
    admin = kosha.client()
    eng = kosha.add_user("prj-eng", "engineer")

    # Only admins can edit the standard project folder template
    eng.call("PUT", "/api/projects/folder-template", {"folders": ["ELEC", "CALC"]}, expect=403)

    # Create a project with default folders first
    p1 = eng.call("POST", "/api/projects", {
        "code": "PRJ-26-101", "name": "Mixer Line A", "customer": "Acme Works",
    })["project"]
    assert p1["folder_id"]

    # Admin updates the standard template and applies it to open projects
    tpl = admin.call("PUT", "/api/projects/folder-template", {
        "folders": ["GA", "MEC", "ELEC", "ELEC/Schematics", "CALC"],
        "apply_to_open": True,
    })
    assert tpl["folders"] == ["GA", "MEC", "ELEC", "ELEC/Schematics", "CALC"]

    detail = eng.call("GET", f"/api/projects/{p1['id']}")["project"]
    paths = [f["path"] for f in detail["folders"] if not f["is_root"]]
    assert "ELEC" in paths and "ELEC/Schematics" in paths and "CALC" in paths

    # Engineer creates a subfolder inside CALC
    calc_folder = next(f for f in detail["folders"] if f["path"] == "CALC")
    sub = eng.call("POST", f"/api/projects/{p1['id']}/folders", {
        "parent_id": calc_folder["id"], "name": "Structural",
    })["folder"]
    assert sub["name"] == "Structural"

    # Upload document into CALC/Structural with auto_code -> creates part & links both doc and part
    up = eng.call(
        "POST", f"/api/projects/{p1['id']}/upload",
        files={"file": ("frame_load.pdf", b"%PDF-1.4\n%%EOF\n")},
        fields={"folder_id": sub["id"], "auto_code": "1", "description": "Frame load calculation"},
    )
    assert not up["errors"]
    doc = up["documents"][0]
    assert doc["part_number"].startswith("PRJ-26-101-CALC-")
    assert doc["item_id"]

    detail2 = eng.call("GET", f"/api/projects/{p1['id']}")["project"]
    assert any(d["id"] == doc["id"] and d["linked"] and d["in_folder"] for d in detail2["documents"])
    assert any(i["id"] == doc["item_id"] for i in detail2["items"])

    # Document detail shows its linked project
    doc_detail = eng.call("GET", f"/api/documents/{doc['id']}")
    assert any(p["id"] == p1["id"] and p["linked"] for p in doc_detail["projects"])

    # Link and unlink an external document living outside the project folder
    root_folder = next(f["id"] for f in admin.call("GET", "/api/folders")["folders"] if not f["parent_id"])
    ext = eng.call(
        "POST", "/api/documents/upload",
        files={"file": ("STD-100-001.dxf", b"0\nSECTION\n0\nEOF\n")},
        fields={"folder_id": root_folder, "part_number": "STD-100-001", "description": "Standard flange"},
    )["documents"][0]
    linked = eng.call("POST", f"/api/projects/{p1['id']}/documents", {"document_id": ext["id"]})["documents"]
    assert any(d["id"] == ext["id"] and d["linked"] and not d["in_folder"] for d in linked)
    after_unlink = eng.call("DELETE", f"/api/projects/{p1['id']}/documents/{ext['id']}")["documents"]
    assert not any(d["id"] == ext["id"] for d in after_unlink)


def test_project_machines_unreleased_opt_in_and_sync(kosha):
    admin = kosha.client()
    eng = kosha.add_user("mach-eng", "engineer")
    app = kosha.add_user("mach-app", "approver")
    root_folder = next(f["id"] for f in admin.call("GET", "/api/folders")["folders"] if not f["parent_id"])

    p = eng.call("POST", "/api/projects", {
        "code": "PRJ-26-202", "name": "Pump Skid", "customer": "Delta Plant",
    })["project"]

    top_doc = eng.call(
        "POST", "/api/documents/upload",
        files={"file": ("PU-200-001.dxf", b"0\nSECTION\n0\nEOF\n")},
        fields={"folder_id": root_folder, "part_number": "PU-200-001", "description": "Pump Skid Assembly", "material": "SS316"},
    )["documents"][0]
    item_id = top_doc["item_id"]

    # Default strict behaviour still refuses machines without a released BOM
    err = eng.call("POST", "/api/machines", {
        "item_id": item_id, "serial": "PU26-0001", "project_id": p["id"],
    }, expect=409)
    assert err["code"] == "no_released_bom"

    # Opt-in allow_unreleased records the machine even before a BOM exists and inherits project customer
    m = eng.call("POST", "/api/machines", {
        "item_id": item_id, "serial": "PU26-0001", "project_id": p["id"], "allow_unreleased": True,
    })["machine"]
    assert m["bom_state"] == "none"
    assert m["rows"] == 0
    assert m["project_id"] == p["id"]
    assert m["customer"] == "Delta Plant"

    # Appears on project detail and in /api/machines?project_id=...
    p_detail = eng.call("GET", f"/api/projects/{p['id']}")["project"]
    assert [x["serial"] for x in p_detail["machines"]] == ["PU26-0001"]
    filtered = eng.call("GET", f"/api/machines?project_id={p['id']}")["machines"]
    assert [x["serial"] for x in filtered] == ["PU26-0001"]

    # Create a draft BOM and sync the machine to it
    bid = _create_bom_and_release(eng, app, item_id, "PU-200-010", root_folder)
    synced = eng.call("POST", f"/api/machines/{m['id']}/sync-bom", {})["machine"]
    assert synced["bom_state"] == "draft"
    assert synced["rows"] == 1

    # Release the BOM and sync again -> now released
    eng.call("POST", f"/api/documents/{top_doc['id']}/state", {"to": "in_review"})
    app.call("POST", f"/api/documents/{top_doc['id']}/state", {"to": "released"})
    app.call("POST", f"/api/boms/{bid}/release", {})
    synced2 = eng.call("POST", f"/api/machines/{m['id']}/sync-bom", {})["machine"]
    assert synced2["bom_state"] == "released"
    assert synced2["rows"] == 1

    # Admin global setting allow_unreleased_machines allows recording without per-request flag
    admin.call("PUT", "/api/settings", {"allow_unreleased_machines": True})
    doc2 = eng.call(
        "POST", "/api/documents/upload",
        files={"file": ("PU-200-002.dxf", b"0\nSECTION\n0\nEOF\n")},
        fields={"folder_id": root_folder, "part_number": "PU-200-002", "description": "Skid B"},
    )["documents"][0]
    m2 = eng.call("POST", "/api/machines", {"item_id": doc2["item_id"], "serial": "PU26-0002"})["machine"]
    assert m2["bom_state"] == "none"

    # Link and unlink an existing machine to the project
    eng.call("POST", f"/api/projects/{p['id']}/machines", {"machine_id": m2["id"]})
    assert len(eng.call("GET", f"/api/projects/{p['id']}")["project"]["machines"]) == 2
    eng.call("DELETE", f"/api/projects/{p['id']}/machines/{m2['id']}")
    assert len(eng.call("GET", f"/api/projects/{p['id']}")["project"]["machines"]) == 1
