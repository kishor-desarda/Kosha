# SPDX-License-Identifier: AGPL-3.0-or-later
"""End to end: document workflow profiles (Admin › Rules).

A profile decides which review and release checks apply to a file: the fast-release profile for
standard and commercial parts, the lighter one for project and customer documents, and the strict one
for engineered parts. Files that match no profile keep Kosha's normal rules, so an installation that
never configures a profile behaves exactly as before.
"""

FAST_STANDARD = {
    "id": "fast-standard",
    "name": "Standard & commercial parts",
    "match_doc_types": ["part", "model"],
    "match_folders": ["Library"],
    "match_make_buy": [],
    "allow_direct_release": True,
    "engineer_can_release": True,
    "require_material": False,
    "require_four_eyes": False,
    "require_part_number": True,
    "require_eco_after_release": False,
}

PROJECT_DOCS = {
    "id": "project-docs",
    "name": "Project & customer documents",
    "match_doc_types": ["pdf", "document"],
    "match_folders": ["Projects"],
    "match_make_buy": [],
    "allow_direct_release": True,
    "engineer_can_release": True,
    "require_material": False,
    "require_four_eyes": False,
    "require_part_number": False,
    "require_eco_after_release": False,
}


def _root(client):
    return next(f["id"] for f in client.call("GET", "/api/folders")["folders"] if f["parent_id"] is None)


def _folder(client, parent, name):
    for f in client.call("GET", "/api/folders")["folders"]:
        if f["parent_id"] == parent and f["name"].lower() == name.lower():
            return f["id"]
    return client.call("POST", "/api/folders", {"parent_id": parent, "name": name})["folder"]["id"]


def _upload(client, folder_id, name, data=b"file content"):
    r = client.call("POST", "/api/documents/upload", files={"file": (name, data)}, fields={"folder_id": folder_id})
    assert not r["errors"], r
    return r["documents"][0]


def _state(client, doc, to, expect=200, **extra):
    return client.call("POST", f"/api/documents/{doc['id']}/state", {"to": to, **extra}, expect=expect)


def _library_folder(admin, root):
    library = _folder(admin, root, "Library")
    return library, _folder(admin, library, "Fasteners")


def test_workflows_admin_crud_and_validation(kosha):
    admin = kosha.client()
    engineer = kosha.add_user("wanda", "engineer")
    viewer = kosha.add_user("vic", "viewer")

    # the presets are shipped, and nothing is configured on a fresh installation
    page = admin.call("GET", "/api/admin/workflows")
    assert page["profiles"] == []
    assert {p["id"] for p in page["presets"]} == {"fast_standard", "project_docs", "engineered_strict"}
    # every preset is valid: an admin can enable one in one step
    admin.call("PUT", "/api/admin/workflows", {"profiles": page["presets"]})
    assert [p["id"] for p in admin.call("GET", "/api/admin/workflows")["profiles"]] == \
        [p["id"] for p in page["presets"]]
    admin.call("PUT", "/api/admin/workflows", {"profiles": []})

    # everyone signed in may read the profiles; only an admin may change them
    assert viewer.call("GET", "/api/admin/workflows")["profiles"] == []
    engineer.call("PUT", "/api/admin/workflows", {"profiles": [FAST_STANDARD]}, expect=403)

    # a clean schema is enforced before anything is saved
    assert "list" in admin.call("PUT", "/api/admin/workflows", {"profiles": "fast"}, expect=400)["error"]
    assert "id" in admin.call("PUT", "/api/admin/workflows", {
        "profiles": [{"id": "Not A Slug!", "name": "Fast", "match_folders": ["Library"]}]}, expect=400)["error"]
    assert "document type" in admin.call("PUT", "/api/admin/workflows", {
        "profiles": [{"id": "bad-type", "name": "Bad", "match_doc_types": ["sprocket"], "match_folders": ["Library"]}]},
        expect=400)["error"]
    assert "make or buy" in admin.call("PUT", "/api/admin/workflows", {
        "profiles": [{"id": "bad-buy", "name": "Bad", "match_folders": ["Library"],
                      "match_make_buy": ["sometimes"]}]}, expect=400)["error"]
    assert "used twice" in admin.call("PUT", "/api/admin/workflows", {
        "profiles": [FAST_STANDARD, FAST_STANDARD]}, expect=400)["error"]
    # a profile with no match rules is the catch-all used last
    assert admin.call("PUT", "/api/admin/workflows", {"profiles": [{"id": "catch-all", "name": "Everything else"}]}
                      )["profiles"][0]["id"] == "catch-all"
    admin.call("PUT", "/api/admin/workflows", {"profiles": []})
    assert "true or false" in admin.call("PUT", "/api/admin/workflows", {
        "profiles": [{**FAST_STANDARD, "allow_direct_release": "yes"}]}, expect=400)["error"]

    # a valid profile round-trips, and the change is kept in the audit log
    saved = admin.call("PUT", "/api/admin/workflows", {"profiles": [FAST_STANDARD]})["profiles"]
    assert saved == [FAST_STANDARD]
    assert admin.call("GET", "/api/admin/workflows")["profiles"] == [FAST_STANDARD]
    entries = admin.call("GET", "/api/audit?entity=settings")["entries"]
    assert any(e["action"] == "workflow_profiles" and "fast-standard" in e["details"] for e in entries)
    admin.call("PUT", "/api/admin/workflows", {"profiles": []})


def test_fast_standard_profile_allows_engineer_direct_release_without_material_or_four_eyes(kosha):
    admin = kosha.client()
    engineer = kosha.add_user("frida", "engineer")
    approver = kosha.add_user("amos", "approver")
    root = _root(admin)
    _, fasteners = _library_folder(admin, root)
    products = _folder(admin, root, "Products")
    admin.call("PUT", "/api/admin/workflows", {"profiles": [FAST_STANDARD]})

    # a standard part in Library/Fasteners: the engineer releases it straight from In work, without material
    bolt = _upload(engineer, fasteners, "FAST-100-001 Bolt.SLDPRT", b"solidworks part bytes")
    page = engineer.call("GET", f"/api/documents/{bolt['id']}")
    assert page["workflow_profile"] == {"id": "fast-standard", "name": "Standard & commercial parts"}
    assert page["part_number"] == "FAST-100-001" and page["item"]["material"] == ""
    assert page["actions"]["release"]["ok"] is True
    released = _state(engineer, bolt, "released")
    assert released["state"] == "released"
    events = engineer.call("GET", f"/api/documents/{bolt['id']}")["events"]
    assert any(e["from_state"] == "in_work" and e["to_state"] == "released" for e in events)

    # a part in Products matches no profile: an engineer may not release it, and an approver still needs its material
    shaft = _upload(engineer, products, "PRD-200-001 Shaft.SLDPRT", b"solidworks part bytes")
    assert "workflow_profile" not in engineer.call("GET", f"/api/documents/{shaft['id']}")
    assert "approver" in _state(engineer, shaft, "released", expect=403)["error"]
    err = _state(approver, shaft, "released", expect=409)
    assert err["code"] == "checks_failed" and any("material" in p for p in err["problems"])

    # the four-eyes rule still applies outside the profile: the approver who made the last change may not approve it
    plate = _upload(approver, products, "PRD-200-002 Plate.SLDPRT", b"solidworks part bytes")
    plate_item = approver.call("GET", "/api/items?q=PRD-200-002")["items"][0]
    approver.call("PATCH", f"/api/items/{plate_item['id']}", {"material": "S355"})
    acts = approver.call("GET", f"/api/documents/{plate['id']}")["actions"]
    assert acts["release"]["ok"] is False and "four-eyes" in acts["release"]["why"]
    assert "four-eyes" in _state(approver, plate, "released", expect=409)["error"]


def test_project_docs_profile_allows_release_without_part_number(kosha):
    admin = kosha.client()
    engineer = kosha.add_user("paula", "engineer")
    root = _root(admin)
    projects = _folder(admin, root, "Projects")
    prj = _folder(admin, projects, "PRJ-1")
    customer_docs = _folder(admin, prj, "Customer documents")
    admin.call("PUT", "/api/admin/workflows", {"profiles": [PROJECT_DOCS]})

    doc = _upload(engineer, customer_docs, "Customer requirements.pdf", b"%PDF-1.4 requirements")
    page = engineer.call("GET", f"/api/documents/{doc['id']}")
    assert page["workflow_profile"] == {"id": "project-docs", "name": "Project & customer documents"}
    assert page["part_number"] == "" and page["item"] is None
    assert page["actions"]["release"]["ok"] is True
    assert _state(engineer, doc, "released")["state"] == "released"


def test_profile_allows_engineer_release_after_review_and_requires_eco_for_revisions(kosha):
    admin = kosha.client()
    engineer = kosha.add_user("elin", "engineer")
    root = _root(admin)
    controlled = _folder(admin, root, "Controlled")
    profile = {
        "id": "strict-engineer",
        "name": "Engineered parts, engineer may release after review",
        "match_doc_types": ["part"],
        "match_folders": ["Controlled"],
        "match_make_buy": [],
        "allow_direct_release": False,
        "engineer_can_release": True,
        "require_material": False,
        "require_four_eyes": False,
        "require_part_number": True,
        "require_eco_after_release": True,
    }
    admin.call("PUT", "/api/admin/workflows", {"profiles": [profile]})

    doc = _upload(engineer, controlled, "CTL-400-001 Housing.SLDPRT", b"solidworks part bytes")
    # the profile lets an engineer release, but only after a review
    acts = engineer.call("GET", f"/api/documents/{doc['id']}")["actions"]
    assert acts["release"]["ok"] is False and "review" in acts["release"]["why"]
    assert "approver" in _state(engineer, doc, "released", expect=403)["error"]
    _state(engineer, doc, "in_review")
    assert engineer.call("GET", f"/api/documents/{doc['id']}")["actions"]["release"]["ok"] is True
    _state(engineer, doc, "released")

    # every further revision goes through a change order
    acts = engineer.call("GET", f"/api/documents/{doc['id']}")["actions"]
    assert acts["revise"]["ok"] is False and "change order" in acts["revise"]["why"]
    err = engineer.call("POST", f"/api/documents/{doc['id']}/revise", {}, expect=409)
    assert err["code"] == "eco_required"


def test_actions_for_reflects_workflow_profile(kosha):
    admin = kosha.client()
    engineer = kosha.add_user("ena", "engineer")
    root = _root(admin)
    _, fasteners = _library_folder(admin, root)
    products = _folder(admin, root, "Products")

    admin.call("PUT", "/api/admin/workflows", {"profiles": [FAST_STANDARD]})
    standard = _upload(engineer, fasteners, "STD-300-001 Washer.SLDPRT", b"solidworks part bytes")
    page = engineer.call("GET", f"/api/documents/{standard['id']}")
    assert page["workflow_profile"]["id"] == "fast-standard"
    assert page["actions"]["release"]["ok"] is True

    other = _upload(engineer, products, "PRD-300-001 Bracket.SLDPRT", b"solidworks part bytes")
    other_page = engineer.call("GET", f"/api/documents/{other['id']}")
    assert "workflow_profile" not in other_page
    assert other_page["actions"]["release"]["ok"] is False
    assert "approver" in other_page["actions"]["release"]["why"]

    # removing the profile brings the default rules back at once
    admin.call("PUT", "/api/admin/workflows", {"profiles": []})
    page = engineer.call("GET", f"/api/documents/{standard['id']}")
    assert "workflow_profile" not in page
    assert page["actions"]["release"]["ok"] is False
