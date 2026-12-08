# SPDX-License-Identifier: AGPL-3.0-or-later
"""Renaming and moving a checked-in CAD file through the add-in API: Kosha keeps its part, the CAD add-in
learns which parent assemblies still point at the file so their references stay intact."""
import json

import pytest


@pytest.fixture(scope="module")
def ctx(kosha):
    admin = kosha.client()
    eng = kosha.add_user("cad-relocate-eng", "engineer", full_name="Relocate Engineer")
    other = kosha.add_user("cad-relocate-other", "engineer", full_name="Other Engineer")
    return {"admin": admin, "eng": eng, "other": other}


def checkin(client, folder, filename, props=None, structure=None, content=b"cad-bytes"):
    fields = {"folder": folder, "props": json.dumps(props or {})}
    if structure is not None:
        fields["structure"] = json.dumps(structure)
    return client.call("POST", "/api/addin/checkin", files={"file": (filename, content)}, fields=fields)


def test_rename_file_in_the_same_folder(ctx):
    eng = ctx["eng"]
    doc = checkin(eng, "Kosha/Products/Mixers", "MX-110-001 Shaft.SLDPRT",
                  {"Number": "MX-110-001", "Description": "SHAFT", "Material": "42CrMo4"})

    out = eng.call("POST", "/api/addin/relocate", {
        "document_id": doc["id"],
        "new_filename": "MX-110-001 Shaft Rev A.SLDPRT",
        "reason": "clearer name",
    })

    assert out["id"] == doc["id"]
    assert out["filename"] == "MX-110-001 Shaft Rev A.SLDPRT"
    assert out["folder_id"] == doc["folder_id"]
    assert out["folder"] == "Kosha/Products/Mixers"
    assert out["ext"] == "sldprt" and out["doc_type"] == "part"
    assert out["part_number"] == "MX-110-001"
    assert out["state"] == "in_work"
    assert out["where_used"] == []

    status = eng.call("GET", "/api/addin/status?folder=Kosha/Products/Mixers"
                             "&filename=MX-110-001%20Shaft%20Rev%20A.SLDPRT")
    assert status["exists"] and status["id"] == doc["id"]

    entries = ctx["admin"].call("GET", f"/api/audit?entity=document&entity_id={doc['id']}")["entries"]
    relocated = next(e for e in entries if e["action"] == "relocate")
    assert ("Kosha/Products/Mixers/MX-110-001 Shaft.SLDPRT -> "
            "Kosha/Products/Mixers/MX-110-001 Shaft Rev A.SLDPRT") in relocated["details"]
    assert "clearer name" in relocated["details"]


def test_move_file_to_a_new_folder_created_for_it(ctx):
    eng = ctx["eng"]
    doc = checkin(eng, "Kosha/Products/Mixers", "MX-110-002 Bearing.SLDPRT",
                  {"Number": "MX-110-002", "Description": "BEARING", "Material": "Steel"})

    out = eng.call("POST", "/api/addin/relocate", {
        "document_id": doc["id"],
        "new_folder": "Kosha/Products/Frames",
    })

    assert out["folder"] == "Kosha/Products/Frames"
    assert out["folder_id"] != doc["folder_id"]
    assert out["filename"] == "MX-110-002 Bearing.SLDPRT"
    assert eng.call("GET", "/api/addin/status?folder=Kosha/Products/Frames"
                             "&filename=MX-110-002%20Bearing.SLDPRT")["id"] == doc["id"]
    assert eng.call("GET", "/api/addin/status?folder=Kosha/Products/Mixers"
                             "&filename=MX-110-002%20Bearing.SLDPRT")["exists"] is False


def test_rename_with_new_part_number_keeps_the_old_item_for_its_drawing(ctx):
    eng = ctx["eng"]
    part = checkin(eng, "Kosha/Products/Mixers", "PN-OLD-101 Shaft.SLDPRT",
                   {"Number": "PN-OLD-101", "Description": "SHAFT", "Material": "42CrMo4"})
    drawing = checkin(eng, "Kosha/Products/Mixers", "PN-OLD-101 Shaft.SLDDRW",
                      {"Number": "PN-OLD-101", "Description": "SHAFT", "Material": "42CrMo4"})
    assert drawing["item_id"] == part["item_id"]

    out = eng.call("POST", "/api/addin/relocate", {
        "document_id": part["id"],
        "new_filename": "PN-NEW-101 Shaft.SLDPRT",
        "new_part_number": "PN-NEW-101",
    })

    assert out["filename"] == "PN-NEW-101 Shaft.SLDPRT"
    assert out["part_number"] == "PN-NEW-101"
    assert out["item_id"] != part["item_id"], "a shared part must not be renumbered under the drawing"
    new_item = eng.call("GET", f"/api/items/{out['item_id']}")["item"]
    old_item = eng.call("GET", f"/api/items/{part['item_id']}")["item"]
    assert new_item["part_number"] == "PN-NEW-101"
    assert old_item["part_number"] == "PN-OLD-101"
    still_drawing = eng.call("GET", f"/api/documents/{drawing['id']}")
    assert still_drawing["item_id"] == part["item_id"]

    # the only file on its part: the part number changes in place, so its BOM links and history stay
    only = checkin(eng, "Kosha/Products/Mixers", "PN-OLD-102 Plate.SLDPRT",
                   {"Number": "PN-OLD-102", "Description": "PLATE", "Material": "S275JR"})
    moved = eng.call("POST", "/api/addin/relocate", {
        "document_id": only["id"],
        "new_part_number": "pn-new-102",
    })
    assert moved["item_id"] == only["item_id"]
    assert moved["part_number"] == "PN-NEW-102"
    assert eng.call("GET", f"/api/items/{only['item_id']}")["item"]["part_number"] == "PN-NEW-102"

    # the new number already belongs to a part: the file is linked to that part instead of making a duplicate
    target = checkin(eng, "Kosha/Products/Mixers", "PN-KEEP-103 Gear.SLDPRT",
                     {"Number": "PN-KEEP-103", "Description": "GEAR", "Material": "Steel"})
    cover = checkin(eng, "Kosha/Products/Mixers", "PN-OLD-103 Cover.SLDPRT",
                    {"Number": "PN-OLD-103", "Description": "COVER", "Material": "Steel"})
    linked = eng.call("POST", "/api/addin/relocate", {
        "document_id": cover["id"],
        "new_part_number": "PN-KEEP-103",
    })
    assert linked["item_id"] == target["item_id"]
    assert linked["part_number"] == "PN-KEEP-103"


def test_rename_refuses_a_name_that_already_exists(ctx):
    eng = ctx["eng"]
    checkin(eng, "Kosha/Products/Pumps", "MX-120-001 Body.SLDPRT",
            {"Number": "MX-120-001", "Description": "BODY", "Material": "Steel"})
    second = checkin(eng, "Kosha/Products/Pumps", "MX-120-002 Cover.SLDPRT",
                     {"Number": "MX-120-002", "Description": "COVER", "Material": "Steel"})

    err = eng.call("POST", "/api/addin/relocate", {
        "document_id": second["id"],
        "new_filename": "MX-120-001 Body.SLDPRT",
    }, expect=409)
    assert err["code"] == "already_exists"
    unchanged = eng.call("GET", f"/api/documents/{second['id']}")
    assert unchanged["filename"] == "MX-120-002 Cover.SLDPRT"


def test_relocate_refuses_a_checked_out_file_and_one_that_is_not_in_work(ctx):
    eng, other = ctx["eng"], ctx["other"]
    doc = checkin(eng, "Kosha/Products/Pumps", "MX-120-010 Impeller.SLDPRT",
                  {"Number": "MX-120-010", "Description": "IMPELLER", "Material": "Bronze"})
    eng.call("POST", "/api/addin/checkout", {"folder": "Kosha/Products/Pumps", "filename": "MX-120-010 Impeller.SLDPRT"})

    err = other.call("POST", "/api/addin/relocate", {"document_id": doc["id"], "new_filename": "Renamed.SLDPRT"},
                     expect=409)
    assert err["code"] == "checked_out_by_other"
    assert eng.call("GET", f"/api/documents/{doc['id']}")["filename"] == "MX-120-010 Impeller.SLDPRT"

    review = checkin(eng, "Kosha/Products/Pumps", "MX-120-011 Casing.SLDPRT",
                     {"Number": "MX-120-011", "Description": "CASING", "Material": "Cast iron"})
    eng.call("POST", f"/api/documents/{review['id']}/state", {"to": "in_review"})
    err = eng.call("POST", "/api/addin/relocate", {"document_id": review["id"], "new_filename": "Renamed.SLDPRT"},
                   expect=409)
    assert err["code"] == "not_in_work"


def test_relocate_refuses_an_unsafe_file_name(ctx):
    eng = ctx["eng"]
    doc = checkin(eng, "Kosha/Products/Pumps", "MX-120-020 Gland.SLDPRT",
                  {"Number": "MX-120-020", "Description": "GLAND", "Material": "Steel"})
    eng.call("POST", "/api/addin/relocate", {"document_id": doc["id"], "new_filename": "bad:name.SLDPRT"}, expect=400)
    eng.call("POST", "/api/addin/relocate", {"document_id": doc["id"], "new_filename": "tool.exe"}, expect=400)
    assert eng.call("GET", f"/api/documents/{doc['id']}")["filename"] == "MX-120-020 Gland.SLDPRT"


def test_where_used_names_the_parent_assemblies(ctx):
    eng = ctx["eng"]
    child = checkin(eng, "Kosha/Products/Discs", "MX-130-010 Disc.SLDPRT",
                    {"Number": "MX-130-010", "Description": "DISC", "Material": "Steel"})
    assembly = checkin(
        eng, "Kosha/Products/Discs", "MX-130-000 Filter.SLDASM",
        {"Number": "MX-130-000", "Description": "DISC FILTER", "Material": "Steel"},
        structure=[{"file": "MX-130-010 Disc.SLDPRT", "part_number": "MX-130-010", "description": "DISC", "qty": 4}],
    )
    assert assembly["bom"]["lines"] == 1

    out = eng.call("POST", "/api/addin/relocate", {
        "document_id": child["id"],
        "new_filename": "MX-130-010 Disc Rev A.SLDPRT",
    })

    assert out["where_used"] == [{
        "id": assembly["id"],
        "filename": "MX-130-000 Filter.SLDASM",
        "folder": "Kosha/Products/Discs",
    }]
