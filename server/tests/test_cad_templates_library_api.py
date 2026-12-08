# SPDX-License-Identifier: AGPL-3.0-or-later
"""Templates and read-only library manifests for the CAD add-ins: which documents SolidWorks can start a new
part from (GET /api/addin/templates) and which library files every workstation must mirror read-only
(GET /api/addin/folder-manifest)."""
import hashlib
import json

import pytest


def sha(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


PRTDOT = b"solidworks part template"
ASMDOT = b"solidworks assembly template"
DRWDOT = b"solidworks drawing template"
TEMPLATE_PART = b"a part stored in the Templates folder"
DEPTH_PART = b"a part in a Templates folder one level down"
LOOSE_PART = b"a part outside the Templates folder"
BOLT = b"hex bolt"
BEARING = b"deep groove bearing"


@pytest.fixture(scope="module")
def ctx(kosha):
    eng = kosha.add_user("cad-tpl-eng", "engineer")
    approver = kosha.add_user("cad-tpl-appr", "approver")

    def checkin(name, data, folder, props=None):
        fields = {"folder": folder}
        if props:
            fields["props"] = json.dumps(props)
        return eng.call("POST", "/api/addin/checkin", files={"file": (name, data)}, fields=fields)

    prtdot = checkin("PART.PRTDOT", PRTDOT, "Kosha/CAD")
    asmdot = checkin("FRAME.ASMDOT", ASMDOT, "Kosha/CAD")
    drwdot = checkin("SHEET.DRWDOT", DRWDOT, "Kosha/CAD")
    in_templates = checkin("EMPTY.SLDPRT", TEMPLATE_PART, "Kosha/Templates")
    depth = checkin("DEEP.SLDPRT", DEPTH_PART, "Kosha/Standard/Templates")
    loose = checkin("OTHER.SLDPRT", LOOSE_PART, "Kosha/CAD")
    bolt = checkin("BOLT.SLDPRT", BOLT, "Kosha/Library/Fasteners", {
        "part_number": "STD-BOLT-010", "description": "HEX BOLT M10", "material": "Steel",
    })
    bearing = checkin("BEARING.SLDPRT", BEARING, "Kosha/Library/Bearings", {
        "part_number": "STD-BRG-6205", "description": "BEARING 6205", "material": "Steel",
    })
    approver.call("POST", f"/api/documents/{bearing['id']}/state",
                  {"to": "released", "reason": "standard part released by the approver"})
    return {"eng": eng, "prtdot": prtdot, "asmdot": asmdot, "drwdot": drwdot, "in_templates": in_templates,
            "depth": depth, "loose": loose, "bolt": bolt, "bearing": bearing}


def test_templates_endpoint_reports_kind_folder_and_fingerprint(ctx):
    templates = ctx["eng"].call("GET", "/api/addin/templates")["templates"]
    by_name = {t["filename"].upper(): t for t in templates}

    part = by_name["PART.PRTDOT"]
    assert part["id"] == ctx["prtdot"]["id"]
    assert part["ext"] == "prtdot"
    assert part["kind"] == "part"
    assert part["folder_path"] == "CAD"
    assert part["latest_sha"] == sha(PRTDOT)
    assert part["revision"] == "A"
    assert part["description"]

    assert by_name["FRAME.ASMDOT"]["kind"] == "assembly"
    assert by_name["SHEET.DRWDOT"]["kind"] == "drawing"

    # a normal SolidWorks part is only a template when it sits in a folder named Templates
    inside = by_name["EMPTY.SLDPRT"]
    assert inside["id"] == ctx["in_templates"]["id"]
    assert inside["kind"] == "part"
    assert inside["folder_path"] == "Templates"
    assert inside["latest_sha"] == sha(TEMPLATE_PART)

    # a Templates folder one level down counts too
    deeper = by_name["DEEP.SLDPRT"]
    assert deeper["id"] == ctx["depth"]["id"]
    assert deeper["kind"] == "part"
    assert deeper["folder_path"] == "Standard/Templates"
    assert "OTHER.SLDPRT" not in by_name


def test_folder_manifest_returns_nested_files_relative_to_kosha(ctx):
    manifest = ctx["eng"].call("GET", "/api/addin/folder-manifest?folder=Library")
    assert manifest["exists"] is True
    assert manifest["folder"] == "Library"
    files = {f["filename"]: f for f in manifest["files"]}
    assert set(files) == {"BOLT.SLDPRT", "BEARING.SLDPRT"}

    bolt = files["BOLT.SLDPRT"]
    assert bolt["id"] == ctx["bolt"]["id"]
    assert bolt["folder_path"] == "Library/Fasteners"
    assert bolt["latest_sha"] == sha(BOLT)
    assert bolt["size"] == len(BOLT)
    assert bolt["state"] == "in_work"
    assert bolt["revision"] == "A"
    assert bolt["version"] == 1
    assert bolt["part_number"] == "STD-BOLT-010"

    bearing = files["BEARING.SLDPRT"]
    assert bearing["folder_path"] == "Library/Bearings"
    assert bearing["state"] == "released"
    assert bearing["latest_sha"] == sha(BEARING)

    # the leading Kosha/ and the case of the folder name do not matter
    same = ctx["eng"].call("GET", "/api/addin/folder-manifest?folder=Kosha/library")
    assert {f["id"] for f in same["files"]} == {ctx["bolt"]["id"], ctx["bearing"]["id"]}


def test_folder_manifest_released_only_excludes_in_work_files(ctx):
    manifest = ctx["eng"].call("GET", "/api/addin/folder-manifest?folder=Library&released_only=1")
    assert manifest["exists"] is True
    assert {f["filename"] for f in manifest["files"]} == {"BEARING.SLDPRT"}
    assert {f["state"] for f in manifest["files"]} <= {"released", "spares_only"}


def test_folder_manifest_of_a_missing_folder_is_an_empty_answer(ctx):
    manifest = ctx["eng"].call("GET", "/api/addin/folder-manifest?folder=NoSuchLibrary")
    assert manifest["exists"] is False
    assert manifest["files"] == []
