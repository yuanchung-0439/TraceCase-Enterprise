"""The reader never exposes source bytes, unmasked findings or stale grants."""

import base64
import io
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from fastapi.testclient import TestClient
from PIL import Image
from enterprise import reader
from engine import fileguard, office
from enterprise.server import make_app


def pdf(first="Production roadmap"):
    """Two standalone text pages. No system fonts or office tools needed."""

    def page(index):
        return f"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 480 270] /Resources << /Font << /F 5 0 R >> >> /Contents {index} 0 R >>"

    def content(label):
        body = f"BT /F 24 Tf 52 165 Td ({label}) Tj ET"
        return f"<< /Length {len(body)} >>\nstream\n{body}\nendstream"

    objects = [
        "<< /Type /Catalog /Pages 2 0 R >>",
        "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>",
        page(6),
        page(7),
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        content(first),
        content("Project summary"),
    ]
    data = "%PDF-1.4\n"
    rows = ["0000000000 65535 f \n"]
    for i, obj in enumerate(objects, 1):
        rows.append(f"{len(data):010} 00000 n \n")
        data += f"{i} 0 obj\n{obj}\nendobj\n"
    return (
        data
        + f"xref\n0 {len(rows)}\n"
        + "".join(rows)
        + f"trailer\n<< /Size {len(rows)} /Root 1 0 R >>\nstartxref\n{len(data)}\n%%EOF\n"
    ).encode()


class Reader(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.app = make_app(
            "sqlite:///" + str(Path(tmp.name) / "preview.db"), demo=True
        )
        self.client = TestClient(
            self.app,
            base_url="http://localhost/api/",
            headers={"Authorization": "Bearer FIN-17"},
        )
        self.addCleanup(self.app.state.ledger.engine.dispose)
        self.addCleanup(self.client.close)

    def upload(self, name, content, grade="auto"):
        receipt = self.client.post(
            "documents", params={"name": name, "grade": grade}, content=content
        )
        self.assertEqual(receipt.status_code, 200, receipt.text[:200])
        self.assertEqual(receipt.json()["state"], "released")
        return f"documents/{receipt.json()['doc']}/1/"

    def test_pdf_pages_are_rasterized_and_bound_to_the_version(self):
        path = self.upload("roadmap.pdf", pdf())
        route = path + "reader?layout=true"
        one = self.client.get(route)
        self.assertIn("no-store", one.headers["cache-control"])
        self.assertEqual(one.json()["mode"], "page")
        self.assertEqual(one.json()["pages"], 2)
        self.assertNotIn("evidence", one.json())
        self.assertNotIn("roadmap", one.text)
        self.assertIn("FIN-17", one.json()["watermark"])
        two = self.client.get(route + "&page=2").json()
        self.assertEqual(two["page"], 2)
        self.assertNotEqual(one.json()["image"], two["image"])
        image = Image.open(io.BytesIO(base64.b64decode(two["image"].split(",")[1])))
        self.assertEqual(image.format, "WEBP")
        self.assertLessEqual(max(image.size), 1920)
        for n in [0, 3]:
            self.assertEqual(self.client.get(route + f"&page={n}").status_code, 404)
        self.assertIn(
            "Project summary", self.client.get(path + "reader").json()["text"]
        )

    def test_sensitive_pages_and_restricted_grades_stay_text_only(self):
        for name, content, grade in [
            ("staff.pdf", pdf("owner@example.com"), "auto"),
            ("board.pdf", pdf(), "L3"),
        ]:
            path = self.upload(name, content, grade)
            with patch("enterprise.reader.page_image") as render:
                r = self.client.get(path + "reader?layout=true")
            self.assertEqual(r.json()["mode"], "text")
            self.assertIsNone(r.json()["image"])
            self.assertNotIn("owner@example.com", r.text)
            render.assert_not_called()

    def test_new_visual_finding_does_not_leak_the_render(self):
        path = self.upload("plan.pdf", pdf())
        real = reader.inspect

        def extra(*args, **kwargs):
            if "page" in kwargs:
                return {
                    "image": "private-pixels",
                    "pages": 2,
                    "evidence": "owner@example.com\nignored",
                    "layer_length": 17,
                }
            return real(*args, **kwargs)

        with patch("engine.preview.inspect", side_effect=extra):
            result = self.client.get(path + "reader?layout=true&page=2")
        self.assertEqual(result.json()["mode"], "masked")
        self.assertEqual(result.json()["page"], 2)
        self.assertEqual(result.json()["pages"], 2)
        self.assertIn("•", result.json()["text"])
        self.assertNotIn("ignored", result.text)
        self.assertNotIn("private-pixels", result.text)
        self.assertNotIn("owner@example.com", result.text)

    def test_share_revoked_during_render(self):
        path = self.upload("review.pdf", pdf())
        headers = {"Authorization": "Bearer FIN-18"}
        route = path + "reader?layout=true"

        def grant(enable):
            self.assertEqual(
                self.client.post(
                    path + "grant", json={"recipient": "FIN-18", "enable": enable}
                ).status_code,
                200,
            )

        def revoke(*_):
            grant(False)
            return {"mode": "page", "text": "", "image": "private-pixels", "pages": 1}

        grant(True)
        with patch("enterprise.reader.page_image", side_effect=revoke) as render:
            for _ in range(2):
                result = self.client.get(route, headers=headers)
                self.assertEqual(result.status_code, 403)
                self.assertNotIn("private-pixels", result.text)
            render.assert_called_once()

    def test_csv_quoted_fields_and_safe_plain_text(self):
        path = self.upload(
            "data.csv",
            b'Item,Contact\n"line\nbreak",owner@example.com\n' + b"memo,review\n" * 40,
        )
        view = self.client.get(path + "reader?layout=true").json()
        self.assertEqual(view["mode"], "table")
        self.assertEqual(view["rows"][1][0], "line\nbreak")
        self.assertNotIn("owner@example.com", str(view))
        self.assertEqual(view["pages"], 2)
        self.assertEqual(
            len(self.client.get(path + "reader?layout=true&page=2").json()["rows"]), 2
        )
        for ext in ["json", "xml", "md", "log", "txt", "tsv"]:
            route = self.upload("plain." + ext, b"notes\tuser@example.com")
            text = self.client.get(route + "reader?layout=true")
            self.assertEqual(text.json()["mode"], "table" if ext == "tsv" else "text")
            self.assertNotIn("user@example.com", text.text)

    def test_office_fallback_and_legacy_signature(self):
        data = io.BytesIO()
        with ZipFile(data, "w") as f:
            f.writestr(
                "word/document.xml",
                '<w:p xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:t>Production roadmap</w:t></w:p>',
            )
        path = self.upload("report.docx", data.getvalue())
        with patch.dict(os.environ, TRACECASE_PREVIEW_SOCKET="/missing/office.sock"):
            result = self.client.get(path + "reader?layout=true").json()
            self.assertEqual(result["text"], "Production roadmap")
            self.assertIsNone(result["image"])
            self.assertIn("文字模式", result["notice"])
        for ext in office.LEGACY:
            with self.assertRaises(ValueError):
                fileguard.identify(b"Plain text", ext)
        with patch("engine.office.request", return_value=pdf()) as convert:
            rendered = office.render(b"example", "pptx", 2)
            self.assertEqual(rendered["pages"], 2)
            convert.assert_called_once_with("pptx", b"example")
