# SPDX-License-Identifier: AGPL-3.0-or-later
"""End to end: neutral CAD formats (STEP for models, flat-pattern DXF for sheet metal) stored at check-in and
shipped with the release outputs, and the CAD job queue an unattended CAD computer works through."""
import io
import json

import pytest

STEP = (b"ISO-10303-21;\nHEADER;\nFILE_DESCRIPTION((''),'2;1');\nENDSEC;\nDATA;\nENDSEC;\n"
        b"END-ISO-10303-21;\n")
DXF = b"0\nSECTION\n2\nENTITIES\n0\nENDSEC\n0\nEOF\n"


def _pdf(pages: int = 1) -> bytes:
    pdfium = pytest.importorskip("pypdfium2")
    pdf = pdfium.PdfDocument.new()
    for _ in range(pages):
        pdf.new_page(842, 595)
    out = io.BytesIO()
    pdf.save(out)
    return out.getvalue()


def _text(data: bytes) -> str:
    pdfium = pytest.importorskip("pypdfium2")
    doc = pdfium.PdfDocument(data)
    return "\n".join(doc[i].get_textpage().get_text_range() for i in range(len(doc)))


def _checkin(eng, name: str, content: bytes, files: dict | None = None, props: dict | None = None):
    return eng.call("POST", "/api/addin/checkin",
                    files={"file": (name, content), **(files or {})},
                    fields={"folder": "Kosha/CAD", "props": json.dumps(props or {
                        "Number": name.split()[0], "Description": "BRACKET", "Material": "S235"})})


def _outputs(eng, doc_id: int) -> dict:
    return {o["kind"]: o for o in eng.call("GET", f"/api/documents/{doc_id}/outputs")["outputs"]}


def test_checkin_part_with_step_and_dxf_releases_them(kosha):
    """A part checked in with STEP and DXF keeps them, and the release ships both next to the release sheet."""
    admin = kosha.client()
    eng = kosha.add_user("cn-eng", "engineer")
    appr = kosha.add_user("cn-appr", "approver")
    name = "CN-100-001 Bracket.SLDPRT"
    assert admin.call("GET", "/api/folders")["folders"]
    doc = _checkin(eng, name, b"sw-part-neutral", files={"step": ("bracket.step", STEP),
                                                         "dxf": ("bracket.dxf", DXF)},
                   props={"Number": "CN-100-001", "Description": "BRACKET", "Material": "S235"})
    assert eng.call("GET", f"/api/documents/{doc['id']}/outputs")["outputs"] == []

    appr.call("POST", f"/api/documents/{doc['id']}/state", {"to": "released", "reason": "first release"})
    outs = _outputs(eng, doc["id"])
    assert {"released_step", "released_dxf", "release_sheet"} <= set(outs)
    assert outs["released_step"]["label"] == "STEP model"
    assert outs["released_dxf"]["label"] == "Flat-pattern DXF"
    assert outs["released_step"]["filename"] == "CN-100-001 Bracket Rev A.step"
    assert outs["released_dxf"]["filename"] == "CN-100-001 Bracket Rev A.dxf"
    assert outs["released_step"]["status"] == "ok" and outs["released_dxf"]["status"] == "ok"

    data, ctype = eng.call("GET", f"/api/outputs/{outs['released_step']['id']}/file", raw=True)
    assert data == STEP and ctype in ("model/step", "application/octet-stream")
    data, ctype = eng.call("GET", f"/api/outputs/{outs['released_dxf']['id']}/file", raw=True)
    assert data == DXF and ctype in ("image/vnd.dxf", "application/octet-stream")


def test_cad_job_makes_the_stamped_pdf_of_a_released_drawing(kosha):
    """A released drawing with no PDF: an unattended CAD computer claims the job, uploads the PDF, and the
    stamped release output appears at once."""
    eng = kosha.add_user("cj-eng", "engineer")
    appr = kosha.add_user("cj-appr", "approver")
    name = "CN-200-001 Shaft.SLDDRW"
    doc = _checkin(eng, name, b"sw-drawing-without-pdf",
                   props={"Number": "CN-200-001", "Description": "SHAFT", "Material": "S355J2"})
    appr.call("POST", f"/api/documents/{doc['id']}/state", {"to": "released", "reason": "first release"})
    assert "released_pdf" not in _outputs(eng, doc["id"])

    job = eng.call("POST", "/api/addin/jobs", {"document_id": doc["id"], "kinds": ["pdf"]})
    assert job["status"] == "queued" and job["kinds"] == ["pdf"] and job["document_id"] == doc["id"]
    assert job["revision"] == "A" and job["version"] == 1

    claimed = eng.call("POST", "/api/addin/jobs/claim", {"worker_name": "CAD-PC-01"})["job"]
    assert claimed["id"] == job["id"] and claimed["status"] == "running"
    assert claimed["worker_name"] == "CAD-PC-01" and claimed["claimed_at"]
    assert claimed["filename"] == name and claimed["ext"] == "slddrw"
    assert claimed["folder_path"] == "Kosha/CAD" and claimed["latest_sha"]
    assert eng.call("POST", "/api/addin/jobs/claim", {"worker_name": "CAD-PC-01"})["job"] is None

    pdf = _pdf()
    done = eng.call("POST", f"/api/addin/jobs/{job['id']}/complete",
                    files={"pdf": ("drawing.pdf", pdf), "preview": ("preview.png", b"\x89PNG\r\n\x1a\nfake")})
    assert done["job"]["status"] == "done" and done["job"]["finished_at"]

    outs = _outputs(eng, doc["id"])
    assert outs["released_pdf"]["status"] == "ok"
    assert outs["released_pdf"]["filename"] == "CN-200-001 Shaft Rev A.pdf"
    stamped, ctype = eng.call("GET", f"/api/outputs/{outs['released_pdf']['id']}/file", raw=True)
    assert ctype == "application/pdf"
    assert "Released — Rev A" in _text(stamped)

    listed = eng.call("GET", "/api/addin/jobs?status=done")["jobs"]
    assert [j["id"] for j in listed] == [job["id"]]


def test_cad_job_failure_is_recorded(kosha):
    """A CAD computer that cannot open the file answers with the reason; the job says failed and the queue moves on."""
    eng = kosha.add_user("cj2-eng", "engineer")
    doc = _checkin(eng, "CN-300-001 Plate.SLDPRT", b"sw-part-failing-job",
                   props={"Number": "CN-300-001", "Description": "PLATE", "Material": "S235"})
    job = eng.call("POST", "/api/addin/jobs", {"document_id": doc["id"], "kinds": ["step", "dxf"]})
    eng.call("POST", "/api/addin/jobs/claim", {"worker_name": "CAD-PC-02"})

    failed = eng.call("POST", f"/api/addin/jobs/{job['id']}/fail",
                      {"error": "SOLIDWORKS could not open the downloaded file."})["job"]
    assert failed["status"] == "failed"
    assert failed["error"] == "SOLIDWORKS could not open the downloaded file."
    assert failed["finished_at"]
    assert [j["id"] for j in eng.call("GET", "/api/addin/jobs?status=failed")["jobs"]] == [job["id"]]
    assert job["id"] not in [j["id"] for j in eng.call("GET", "/api/addin/jobs?status=queued")["jobs"]]


def test_auto_cad_jobs_setting_queues_the_missing_neutral_on_release(kosha):
    """With auto_cad_jobs on, a release asks for the neutral file it could not ship: STEP for a part, PDF for a
    drawing. Off by default, so a shop without an unattended CAD computer is not asked to do anything."""
    admin = kosha.client()
    eng = kosha.add_user("cj3-eng", "engineer")
    appr = kosha.add_user("cj3-appr", "approver")
    assert admin.call("GET", "/api/settings")["auto_cad_jobs"] is False
    admin.call("PUT", "/api/settings", {"auto_cad_jobs": True})
    try:
        part = _checkin(eng, "CN-400-001 Cover.SLDPRT", b"sw-part-no-step",
                        props={"Number": "CN-400-001", "Description": "COVER", "Material": "S235"})
        appr.call("POST", f"/api/documents/{part['id']}/state", {"to": "released", "reason": "cover"})
        drawing = _checkin(eng, "CN-400-002 Cover.SLDDRW", b"sw-drawing-no-pdf",
                           props={"Number": "CN-400-002", "Description": "COVER", "Material": "S235"})
        appr.call("POST", f"/api/documents/{drawing['id']}/state", {"to": "released", "reason": "cover drawing"})

        queued = {j["document_id"]: j for j in eng.call("GET", "/api/addin/jobs?status=queued")["jobs"]}
        assert queued[part["id"]]["kinds"] == ["step"]
        assert queued[drawing["id"]]["kinds"] == ["pdf"]
    finally:
        admin.call("PUT", "/api/settings", {"auto_cad_jobs": False})


def test_vendor_package_link_offers_the_release_step_and_dxf(kosha):
    """A vendor package is a share link: the supplier gets the released STEP and DXF with the drawn files."""
    eng = kosha.add_user("cj4-eng", "engineer")
    appr = kosha.add_user("cj4-appr", "approver")
    name = "CN-500-001 Sheet Bracket.SLDPRT"
    doc = _checkin(eng, name, b"sw-sheet-metal-part", files={"step": ("sheet.step", STEP),
                                                             "dxf": ("sheet.dxf", DXF)},
                   props={"Number": "CN-500-001", "Description": "SHEET BRACKET", "Material": "S235"})
    appr.call("POST", f"/api/documents/{doc['id']}/state", {"to": "released", "reason": "first release"})
    share = eng.call("POST", "/api/shares", {"document_ids": [doc["id"]], "recipient": "Example Supplier Ltd"})

    view = eng.call("GET", f"/api/share/{share['token']}")
    outputs = {o["kind"]: o for o in view["files"][0]["outputs"]}
    assert {"released_step", "released_dxf"} <= set(outputs)
    assert outputs["released_step"]["filename"] == "CN-500-001 Sheet Bracket Rev A.step"

    data, ctype = eng.call("GET", f"/api/share/{share['token']}/outputs/{outputs['released_step']['id']}",
                           raw=True)
    assert data == STEP and ctype in ("model/step", "application/octet-stream")
    data, ctype = eng.call("GET", f"/api/share/{share['token']}/outputs/{outputs['released_dxf']['id']}",
                           raw=True)
    assert data == DXF and ctype in ("image/vnd.dxf", "application/octet-stream")

