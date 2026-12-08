# SPDX-License-Identifier: AGPL-3.0-or-later
"""SolidWorks multi-configuration parts and weldment cut lists through the CAD add-in check-in: one Kosha item
per configuration, and an engineering BOM built from the cut list of a weldment part."""
import json

CONFIGURATIONS = [
    {"name": "M10x20", "part_number": "CFG-FAST-M10-20", "description": "HEX BOLT M10x20",
     "material": "8.8", "weight_kg": 0.021, "props": {"Length": "20", "Thread": "M10"}},
    {"name": "M10x30", "part_number": "CFG-FAST-M10-30", "description": "HEX BOLT M10x30",
     "material": "8.8", "weight_kg": 0.028, "props": {"Length": "30", "Thread": "M10"}},
]

CUT_LIST = [
    {"item_no": 1, "part_number": "RAW-UPN120-1450", "description": "UPN 120", "material": "S355J2",
     "length_mm": 1450.0, "qty": 2, "mass_kg": 19.4, "profile": "UPN 120"},
    {"item_no": 2, "part_number": "", "description": "PLATE 10mm 200x150", "material": "S355J2",
     "length_mm": 200.0, "qty": 4, "mass_kg": 2.35},
]


def checkin(client, filename, props, configurations=None, cut_list=None, keep_checked_out=False):
    fields = {"folder": "Kosha/CAD", "props": json.dumps(props)}
    if configurations is not None:
        fields["configurations"] = json.dumps(configurations)
    if cut_list is not None:
        fields["cut_list"] = json.dumps(cut_list)
    if keep_checked_out:
        fields["keep_checked_out"] = "1"
    return client.call("POST", "/api/addin/checkin",
                       files={"file": (filename, b"sw-part-" + filename.encode())}, fields=fields)


def test_multi_configuration_checkin_creates_an_item_per_configuration(kosha):
    eng = kosha.add_user("cfg-eng", "engineer")
    project = eng.call("POST", "/api/projects", {"code": "PRJ-CFG-046", "name": "Bolts"})["project"]
    configurations = CONFIGURATIONS + [
        {"name": "Default", "part_number": "CFG-FAST-M10", "description": "HEX BOLT"},
        {"name": "Unresolved", "part_number": '"SW-File Name"', "description": "HEX BOLT"},
        {"name": "NoNumber", "part_number": "", "description": "HEX BOLT"},
    ]
    checked = checkin(eng, "CFG-FAST-M10 BOLT.SLDPRT", {
        "Number": "CFG-FAST-M10", "Description": "HEX BOLT", "Material": "8.8", "Project": "PRJ-CFG-046",
    }, configurations=configurations)

    items = checked["configuration_items"]
    assert [i["part_number"] for i in items] == ["CFG-FAST-M10-20", "CFG-FAST-M10-30"]

    first = eng.call("GET", f"/api/items/{items[0]['id']}")["item"]
    assert first["description"] == "HEX BOLT M10x20"
    assert first["material"] == "8.8"
    assert first["weight_kg"] == 0.021
    assert first["props"]["Configuration"] == "M10x20"
    assert first["props"]["SourceDocument"] == "CFG-FAST-M10 BOLT.SLDPRT"
    assert first["props"]["Length"] == "20" and first["props"]["Thread"] == "M10"

    second = eng.call("GET", f"/api/items/{items[1]['id']}")["item"]
    assert second["description"] == "HEX BOLT M10x30"
    assert second["weight_kg"] == 0.028
    assert second["props"]["Configuration"] == "M10x30"
    assert second["props"]["Length"] == "30"

    linked = {i["part_number"] for i in eng.call("GET", f"/api/projects/{project['id']}")["project"]["items"]}
    assert {"CFG-FAST-M10-20", "CFG-FAST-M10-30"} <= linked


def test_weldment_cut_list_generates_an_engineering_bom(kosha):
    eng = kosha.add_user("cl-eng", "engineer")
    checked = checkin(eng, "CL-WELD-100 FRAME.SLDPRT",
                      {"Number": "CL-WELD-100", "Description": "WELDED FRAME", "Material": "S355J2"},
                      cut_list=CUT_LIST)
    assert checked["bom"]["lines"] == 2
    bom = eng.call("GET", f"/api/boms/{checked['bom']['bom_id']}")
    assert bom["bom"]["state"] == "draft"
    assert bom["bom"]["source"] == "solidworks"

    lines = {line["part_number"]: line for line in bom["lines"]}
    assert lines["RAW-UPN120-1450"]["qty"] == 2
    assert lines["RAW-UPN120-1450"]["description"] == "UPN 120"
    assert lines["RAW-UPN120-1450"]["material"] == "S355J2"
    assert lines["RAW-UPN120-1450"]["note"] == "L=1450 mm"
    assert lines["CL-WELD-100-CL02"]["qty"] == 4
    assert lines["CL-WELD-100-CL02"]["description"] == "PLATE 10mm 200x150"
    assert lines["CL-WELD-100-CL02"]["note"] == "L=200 mm"

    member = eng.call("GET", f"/api/items/{lines['RAW-UPN120-1450']['item_id']}")["item"]
    assert member["material"] == "S355J2" and member["weight_kg"] == 19.4
    assert member["props"]["CutListLength_mm"] == "1450"
    assert member["props"]["CutListProfile"] == "UPN 120"
    plate = eng.call("GET", f"/api/items/{lines['CL-WELD-100-CL02']['item_id']}")["item"]
    assert plate["weight_kg"] == 2.35
    assert plate["props"]["CutListLength_mm"] == "200"
    assert "CutListProfile" not in plate["props"]


def test_rechecked_weldment_keeps_a_released_bom(kosha):
    admin = kosha.client()
    eng = kosha.add_user("cl-rel-eng", "engineer")
    props = {"Number": "CL-REL-200", "Description": "RELEASED FRAME", "Material": "S355J2"}
    checked = checkin(eng, "CL-REL-200 FRAME.SLDPRT", props, cut_list=CUT_LIST, keep_checked_out=True)
    bom_id = checked["bom"]["bom_id"]
    admin.call("POST", f"/api/boms/{bom_id}/release")

    changed = [dict(CUT_LIST[0], qty=5)]
    again = checkin(eng, "CL-REL-200 FRAME.SLDPRT", props, cut_list=changed)
    assert "bom" not in again
    bom = admin.call("GET", f"/api/boms/{bom_id}")
    assert bom["bom"]["state"] == "released"
    assert {line["part_number"]: line["qty"] for line in bom["lines"]} == {
        "RAW-UPN120-1450": 2, "CL-REL-200-CL02": 4}
