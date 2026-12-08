# SPDX-License-Identifier: AGPL-3.0-or-later
"""CAD property mapping through the add-in API: the admin's map, the check-in that fills the part from a CAD
file's custom properties, the project a file names, the values written back, and editing a part's properties."""
import json

import pytest

PROJECT_CODE = "PRJ-CAD-014"

RAW_PROPS = {
    "Number": "CP-100-001",
    "Description": "BRACKET",
    "Description_EN": "BRACKET, ENGLISH",
    "PartType": "MANUFACTURED",
    "UnitOfMeasure": "EA",
    "Material": "S355J2",
    "Mass": "12.5",
    "Supplier": "Example Supplier",
    "Finish": "Painted",
    "NCAGE": "1234A",
    "NSN": "5340-00-000-0000",
    "MTBF_h": "50000",
    "LRCS_Include": "Yes",
    "Project": PROJECT_CODE,
    "Color": "RAL 7035",
    "SurfaceTreatment": "Zinc plated",
    "WeightTolerance": "+/- 2 %",
    "RoHS": "Compliant",
    "OriginCountry": "IN",
    "LeadTime_days": "21",
    "CostCenter": "CC-42",
    "Datasheet": "DS-100-001",
    "BOM_Level": "2",
    "HeatTreatment": "None",
}


@pytest.fixture(scope="module")
def ctx(kosha):
    admin = kosha.client()
    eng = kosha.add_user("cad-props-eng", "engineer")
    project = eng.call("POST", "/api/projects", {"code": PROJECT_CODE, "name": "Bracket family"})["project"]
    checked = eng.call("POST", "/api/addin/checkin",
                       files={"file": ("CP-100-001 Bracket.SLDPRT", b"sw-part-cad-properties")},
                       fields={"folder": "Kosha/CAD", "props": json.dumps(RAW_PROPS)})
    return {"admin": admin, "eng": eng, "project": project, "checked": checked}


def test_property_map_get_and_put(ctx):
    admin, eng = ctx["admin"], ctx["eng"]
    cfg = eng.call("GET", "/api/addin/property-map")
    assert cfg["standard_map"]["partno"] == "part_number"
    assert cfg["standard_map"]["supplier"] == "vendor"
    assert cfg["make_buy_values"]["manufactured"] == "make"
    assert cfg["writeback_map"]["part_number"] == "Number"

    eng.call("PUT", "/api/addin/property-map", {"standard_map": {"designation": "part_number"}}, expect=403)
    before = admin.call("GET", "/api/addin/property-map")
    try:
        saved = admin.call("PUT", "/api/addin/property-map", {
            "standard_map": {"designation": "part_number", "partno": "part_number"},
            "make_buy_values": {"fabricated": "make", "bought": "buy"},
            "writeback_map": {"part_number": "PartNumber", "checked_by": "CheckedBy"},
        })
        assert saved["standard_map"] == {"designation": "part_number", "partno": "part_number"}
        assert saved["make_buy_values"] == {"fabricated": "make", "bought": "buy"}
        assert saved["writeback_map"] == {"part_number": "PartNumber", "checked_by": "CheckedBy"}
        got = eng.call("GET", "/api/addin/property-map")
        assert got["standard_map"]["designation"] == "part_number"
        assert got["make_buy_values"]["fabricated"] == "make"
        assert got["writeback_map"]["part_number"] == "PartNumber"
        admin.call("PUT", "/api/addin/property-map", {"standard_map": {"wrong": "not_a_field"}}, expect=400)
    finally:
        admin.call("PUT", "/api/addin/property-map", before)


def test_checkin_maps_standard_fields_and_keeps_custom_properties(ctx):
    checked = ctx["checked"]
    assert checked["part_number"] == "CP-100-001"
    assert checked["item_id"]
    item = ctx["eng"].call("GET", f"/api/items/{checked['item_id']}")["item"]
    assert item["part_number"] == "CP-100-001"
    assert item["description"] == "BRACKET"
    assert item["make_buy"] == "make"
    assert item["uom"] == "EA"
    assert item["material"] == "S355J2"
    assert item["weight_kg"] == 12.5

    props = item["props"]
    assert isinstance(props, dict)
    for key, value in {
        "Description_EN": "BRACKET, ENGLISH",
        "NCAGE": "1234A",
        "NSN": "5340-00-000-0000",
        "MTBF_h": "50000",
        "LRCS_Include": "Yes",
        "Color": "RAL 7035",
        "SurfaceTreatment": "Zinc plated",
        "WeightTolerance": "+/- 2 %",
        "RoHS": "Compliant",
        "OriginCountry": "IN",
        "LeadTime_days": "21",
        "CostCenter": "CC-42",
        "Datasheet": "DS-100-001",
        "BOM_Level": "2",
        "HeatTreatment": "None",
    }.items():
        assert props[key] == value, (key, props)
    # finish and vendor live on the part and stay visible as custom properties too
    assert props["Supplier"] == "Example Supplier" and props["vendor"] == "Example Supplier"
    assert props["Finish"] == "Painted" and props["finish"] == "Painted"


def test_checkin_links_project_and_returns_writeback(ctx):
    checked, project, eng = ctx["checked"], ctx["project"], ctx["eng"]
    writeback = checked["writeback"]
    assert writeback["Number"] == "CP-100-001"
    assert writeback["Revision"] == "A"
    assert writeback["Description"] == "BRACKET"
    assert writeback["Project"] == PROJECT_CODE
    assert "CheckedBy" not in writeback and "ApprovedBy" not in writeback

    p = eng.call("GET", f"/api/projects/{project['id']}")["project"]
    assert any(d["id"] == checked["id"] for d in p["documents"])
    assert any(i["id"] == checked["item_id"] for i in p["items"])

    fetched = eng.call("GET", f"/api/addin/writeback?document_id={checked['id']}")["properties"]
    assert fetched == writeback


def test_patch_item_props_merge_update_and_delete(ctx):
    eng, item_id = ctx["eng"], ctx["checked"]["item_id"]
    eng.call("PATCH", f"/api/items/{item_id}",
             {"props": {"NCAGE": "9999B", "NewProp": "added", "MTBF_h": None, "LRCS_Include": ""}})
    props = eng.call("GET", f"/api/items/{item_id}")["item"]["props"]
    assert props["NCAGE"] == "9999B"
    assert props["NewProp"] == "added"
    assert "MTBF_h" not in props and "LRCS_Include" not in props
    assert props["NSN"] == "5340-00-000-0000"
    assert props["Description_EN"] == "BRACKET, ENGLISH"

    replaced = eng.call("PATCH", f"/api/items/{item_id}",
                        {"props": {"OnlyOne": "1", "Empty": ""}, "replace_props": True})["item"]
    assert replaced["props"] == {"OnlyOne": "1"}
    assert eng.call("GET", f"/api/items/{item_id}")["item"]["props"] == {"OnlyOne": "1"}


def test_unresolved_sw_tokens_fall_back_to_filename(ctx):
    eng = ctx["eng"]
    checked = eng.call(
        "POST",
        "/api/addin/checkin",
        files={"file": ("1002-0002-001.SLDPRT", b"sw-part-unresolved-token")},
        fields={
            "folder": "Kosha/CAD",
            "props": json.dumps({
                "Number": '"SW-File Name"',
                "DrawnBy": '"SW-Author"',
                "PartType": "ASSEMBLY",
                "Description": "FRAME WELDMENT",
            }),
        },
    )
    assert checked["part_number"] == "1002-0002-001"
    item = eng.call("GET", f"/api/items/{checked['item_id']}")["item"]
    assert item["make_buy"] == "make"
    assert "DrawnBy" not in item["props"]


def test_drawing_checkin_with_pdf_viewer_links_item_and_stamps_on_release(kosha, ctx):
    import io
    eng = ctx["eng"]
    appr = kosha.add_user("cad-drw-appr", "approver", full_name="Approver Example")
    part = eng.call(
        "POST",
        "/api/addin/checkin",
        files={"file": ("DRW-200-001.SLDPRT", b"sw-part-for-drawing")},
        fields={"folder": "Kosha/CAD", "props": json.dumps({
            "Number": "DRW-200-001", "Description": "SHAFT", "Material": "S355J2",
        })},
    )

    try:
        import pypdfium2 as pdfium
        pdf = pdfium.PdfDocument.new()
        pdf.new_page(842, 595)
        buf = io.BytesIO()
        pdf.save(buf)
        pdf_bytes = buf.getvalue()
        has_pdfium = True
    except ImportError:
        pdf_bytes = b"%PDF-1.4\n%minimal\n"
        has_pdfium = False

    drw = eng.call(
        "POST",
        "/api/addin/checkin",
        files={
            "file": ("DRW-200-001.SLDDRW", b"sw-drawing-bytes"),
            "preview": ("preview.png", b"\x89PNG\r\n\x1a\nfake"),
            "pdf": ("drawing.pdf", pdf_bytes),
        },
        fields={"folder": "Kosha/CAD", "props": json.dumps({
            "Number": "DRW-200-001", "Description": "SHAFT", "Material": "S355J2",
        })},
    )
    assert drw["item_id"] == part["item_id"]
    det = eng.call("GET", f"/api/documents/{drw['id']}")
    assert det["viewer_kind"] == "pdf"
    assert det["preview_kind"] == "png"

    appr.call("POST", f"/api/documents/{drw['id']}/state", {"to": "released", "reason": "initial release"})
    outs = {o["kind"]: o for o in eng.call("GET", f"/api/documents/{drw['id']}/outputs")["outputs"]}
    assert "released_pdf" in outs
    assert outs["released_pdf"]["filename"] == "DRW-200-001 Rev A.pdf"
    if has_pdfium:
        assert outs["released_pdf"]["status"] == "ok"
        stamped, ctype = eng.call("GET", f"/api/outputs/{outs['released_pdf']['id']}/file", raw=True)
        assert ctype == "application/pdf"
        text = pdfium.PdfDocument(stamped)[0].get_textpage().get_text_range()
        assert "Released — Rev A" in text and "Approver Example" in text
