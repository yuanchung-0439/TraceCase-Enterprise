"""The engine draws, prepares and checks signed files. It never holds a key and never decides what is signed."""

import asyncio
import base64
import datetime
import hashlib
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

try:
    import pyhanko  # noqa: F401
except ImportError:
    # It needs a newer cryptography than the previous platform allows, so the two have separate environments.
    raise unittest.SkipTest("install engine/requirements.txt") from None

import httpx
import pypdfium2
from asn1crypto import keys, x509 as asn1
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import ExtendedKeyUsageOID, NameOID
from pyhanko.pdf_utils.incremental_writer import IncrementalPdfFileWriter
from pyhanko.pdf_utils.writer import PageObject, PdfFileWriter
from pyhanko.pdf_utils import generic
from pyhanko.sign import signers, timestamps
from pyhanko_certvalidator.registry import SimpleCertificateStore

from engine import office, render, sandbox, seal, worker
from engine.errors import Unavailable
import sign_font
from test_engine import CONTRACTS, pdf, valid

NOW = datetime.datetime.now(datetime.timezone.utc)
FONT = None


def setUpModule():
    """The image carries one extracted face. Take the same step here, from whatever this machine has."""
    global FONT
    FONT = tempfile.TemporaryDirectory()
    os.environ["TRACECASE_SIGN_FONT"] = FONT.name + "/sign.otf"
    sign_font.build(os.environ["TRACECASE_SIGN_FONT"])


def tearDownModule():
    FONT.cleanup()


class Authority:
    """A root with a company certificate and a time-stamping certificate."""

    def __init__(self, crl=None):
        self.crl_url, self.days = crl, 30
        self.root_key = rsa.generate_private_key(65537, 2048)
        self.root = self.issue("測試根憑證", self.root_key.public_key(), None, ca=True)
        self.signer = self.credentials("示範股份有限公司")
        cert, key = self.pair("測試時間戳", tsa=True)
        self.timestamper = timestamps.DummyTimeStamper(
            cert, key, SimpleCertificateStore.from_certs([self.asn1(self.root)])
        )

    @property
    def pem(self):
        return self.root.public_bytes(serialization.Encoding.PEM).decode()

    @staticmethod
    def asn1(cert):
        return asn1.Certificate.load(cert.public_bytes(serialization.Encoding.DER))

    def issue(self, name, public, issuer, ca=False, tsa=False):
        subject = x509.Name([x509.NameAttribute(NameOID.COMMON_NAME, name)])
        usage = dict.fromkeys(
            "digital_signature content_commitment key_encipherment data_encipherment key_agreement"
            " key_cert_sign crl_sign encipher_only decipher_only".split(),
            False,
        )
        usage.update(key_cert_sign=ca, crl_sign=ca, digital_signature=not ca, content_commitment=not ca)
        cert = (
            x509.CertificateBuilder()
            .subject_name(subject)
            .issuer_name(issuer or subject)
            .public_key(public)
            .serial_number(x509.random_serial_number())
            .not_valid_before(NOW - datetime.timedelta(days=1))
            .not_valid_after(NOW + datetime.timedelta(days=self.days if not ca else 3650))
            .add_extension(x509.BasicConstraints(ca, None), True)
            .add_extension(x509.KeyUsage(**usage), True)
        )
        if self.crl_url and not ca:
            place = x509.DistributionPoint(
                [x509.UniformResourceIdentifier(self.crl_url)], None, None, None
            )
            cert = cert.add_extension(x509.CRLDistributionPoints([place]), False)
        if tsa:
            cert = cert.add_extension(
                x509.ExtendedKeyUsage([ExtendedKeyUsageOID.TIME_STAMPING]), True
            )
        return cert.sign(self.root_key, hashes.SHA256())

    def crl(self, *revoked, at=NOW):
        """The list of certificates that no longer count, as text for a job."""
        made = (
            x509.CertificateRevocationListBuilder()
            .issuer_name(self.root.subject)
            .last_update(at - datetime.timedelta(minutes=5))
            .next_update(at + datetime.timedelta(days=7))
        )
        for signer in revoked:
            made = made.add_revoked_certificate(
                x509.RevokedCertificateBuilder()
                .serial_number(signer.signing_cert.serial_number)
                .revocation_date(NOW - datetime.timedelta(hours=1))
                .build()
            )
        der = made.sign(self.root_key, hashes.SHA256()).public_bytes(
            serialization.Encoding.DER
        )
        return base64.b64encode(der).decode()

    def pair(self, name, tsa=False):
        key = rsa.generate_private_key(65537, 2048)
        cert = self.issue(name, key.public_key(), self.root.subject, tsa=tsa)
        der = key.private_bytes(
            serialization.Encoding.DER,
            serialization.PrivateFormat.PKCS8,
            serialization.NoEncryption(),
        )
        return self.asn1(cert), keys.PrivateKeyInfo.load(der)

    def credentials(self, name):
        cert, key = self.pair(name)
        return signers.SimpleSigner(
            cert, key, SimpleCertificateStore.from_certs([self.asn1(self.root)])
        )

    def cms(self, digest, **options):
        signing = self.signer.async_sign(digest, "sha256", use_pades=True, **options)
        return asyncio.run(signing).dump()

    def fill(self, prepared, place):
        """What the C# core does with the prepared file."""
        a, b = place["before"], place["after"]
        digest = hashlib.sha256(prepared[:a] + prepared[b:]).digest()
        cms = self.cms(digest, timestamper=self.timestamper)
        return (
            prepared[: a + 1] + cms.hex().encode().ljust(b - a - 2, b"0") + prepared[b - 1 :]
        )


STAMP = dict(
    title="採購管理辦法.docx",
    number="2026-000128",
    version=4,
    sourceSha256="0a1b2c3d" * 8,
    signer="示範股份有限公司",
    rows=[
        dict(step="直屬主管", person="陳惠如", at="2026-12-24 14:41"),
        dict(step="稽核", person="吳建宏（代理劉芳瑜）", at="2026-12-24 15:06"),
    ],
    notice="測試憑證，不具效力",
)


def run(kind, args, **files):
    result, out = sandbox.run(kind, args, files)
    return result, out


def text(body, page):
    with pypdfium2.PdfDocument(body) as doc:
        return doc[page].get_textpage().get_text_bounded()


def rewrite(body, change):
    """The same file with something added by another program."""
    w = IncrementalPdfFileWriter(io.BytesIO(body), strict=False)
    change(w)
    out = io.BytesIO()
    w.write(out)
    return out.getvalue()


def add_page(w):
    empty = w.add_object(generic.StreamObject(stream_data=b""))
    w.insert_page(PageObject(contents=empty, media_box=(0, 0, 100, 100)))


class Signing(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ours = Authority()
        cls.source = pdf("First page", "Second page")
        cls.place, out = run("seal", dict(stamp=STAMP), rendition=cls.source)
        cls.prepared = out["prepared.pdf"]
        cls.signed = cls.ours.fill(cls.prepared, cls.place)

    def verify(self, body, *roots):
        result, _ = run(
            "verify", dict(roots=list(roots) or [self.ours.pem], crls=[]), signed=body
        )
        valid("done-verify", {"result": result})
        return result

    def test_prepared_file_starts_with_the_approved_bytes(self):
        self.assertEqual(self.source, self.prepared[: len(self.source)])

    def test_only_the_reserved_space_is_outside_the_signed_range(self):
        valid("done-seal", {"result": self.place})
        a, b, length = (self.place[k] for k in ("before", "after", "length"))
        self.assertEqual(len(self.prepared), length)
        self.assertRegex(self.prepared[a:b], rb"\A<0{32768}>\Z")
        spans = b"/ByteRange [0 %d %d %d" % (a, b, length - b)
        self.assertIn(spans, self.prepared)

    def test_signature_page_shows_chinese_names_and_the_source_digest(self):
        with pypdfium2.PdfDocument(self.prepared) as doc:
            self.assertEqual(3, len(doc))
        page = "".join(text(self.prepared, 2).split())
        for word in (
            "採購管理辦法.docx",
            "2026-000128",
            "第4版",
            "直屬主管",
            "陳惠如",
            "吳建宏（代理劉芳瑜）",
            "示範股份有限公司",
            "測試憑證，不具效力",
            STAMP["sourceSha256"],
        ):
            self.assertIn(word, page)

    def test_readers_draw_nothing_over_the_signature_box(self):
        with pypdfium2.PdfDocument(self.prepared) as doc:
            doc.init_forms()
            drawn, plain = (
                doc[2].render(draw_annots=on, may_draw_forms=on).buffer for on in (True, False)
            )
        self.assertTrue(bytes(drawn) == bytes(plain), "the field adds its own picture")

    def test_a_character_the_font_lacks_is_spelled_out_not_dropped(self):
        rows = [dict(STAMP["rows"][0], person="陳\U0010fffd如")]
        _, out = run("seal", dict(stamp=dict(STAMP, rows=rows)), rendition=self.source)
        self.assertIn("陳[U+10FFFD]如", text(out["prepared.pdf"], 2))

    def test_a_long_route_continues_on_another_page(self):
        rows = [dict(STAMP["rows"][0], person=f"簽核人{i}") for i in range(60)]
        _, out = run("seal", dict(stamp=dict(STAMP, rows=rows)), rendition=self.source)
        with pypdfium2.PdfDocument(out["prepared.pdf"]) as doc:
            pages = [text(out["prepared.pdf"], n) for n in range(2, len(doc))]
        self.assertGreater(len(pages), 1)
        for i in range(60):
            self.assertIn(f"簽核人{i}", "".join(pages))

    def test_the_company_signature_verifies(self):
        result = self.verify(self.signed)
        self.assertEqual(
            (True, True, True, True, "示範股份有限公司"),
            tuple(
                result[k]
                for k in ("valid", "trusted", "wholeFile", "earlierSignaturesValid", "signer")
            ),
        )
        at = datetime.datetime.fromisoformat(result["timestamp"])
        self.assertLess(abs(at - NOW), datetime.timedelta(minutes=5))

    def test_existing_signature_stays_valid_after_a_second_one(self):
        first = self.other_signature(self.source)
        rendered, out = run("render", {}, final=first)
        self.assertEqual((1, None), (rendered["signatures"], rendered["notice"]))
        place, out = run("seal", dict(stamp=STAMP), rendition=first)
        with pypdfium2.PdfDocument(out["prepared.pdf"]) as doc:
            self.assertEqual(2, len(doc))  # Another page would count as a change.
        result = self.verify(self.ours.fill(out["prepared.pdf"], place))
        self.assertTrue(result["valid"] and result["earlierSignaturesValid"])

    def other_signature(self, body, **options):
        w = IncrementalPdfFileWriter(io.BytesIO(body))
        meta = signers.PdfSignatureMetadata(field_name="Partner", **options)
        signer = Authority().credentials("合作廠商")
        return signers.sign_pdf(w, meta, signer).getvalue()

    def test_a_locked_pdf_is_reported_before_anyone_approves(self):
        from pyhanko.sign.fields import MDPPerm

        body = self.other_signature(
            self.source, certify=True, docmdp_permissions=MDPPerm.NO_CHANGES
        )
        result, out = run("render", {}, final=body)
        self.assertIn("不允許", result["notice"])
        self.assertEqual({}, out)

    def test_a_long_term_signature_with_its_own_time_stamp_stays_valid(self):
        w = IncrementalPdfFileWriter(io.BytesIO(self.other_signature(self.source)))
        stamper = signers.PdfTimeStamper(Authority().timestamper)
        body = stamper.timestamp_pdf(w, "sha256").getvalue()
        rendered, out = run("render", {}, final=body)
        self.assertIsNone(rendered["notice"])
        place, out = run("seal", dict(stamp=STAMP), rendition=body)
        result = self.verify(self.ours.fill(out["prepared.pdf"], place))
        self.assertTrue(result["valid"] and result["earlierSignaturesValid"])
        self.assertTrue(result["wholeFile"] and result["timestamp"])

    def test_a_signature_that_is_already_broken_is_reported_before_anyone_approves(
        self,
    ):
        signed = self.other_signature(self.source)
        spot = signed.index(b"First page")
        changed = signed[:spot] + b"G" + signed[spot + 1 :]
        for body in (changed, rewrite(signed, add_page)):
            result, out = run("render", {}, final=body)
            self.assertIn("原有的簽章", result["notice"] or "")
            self.assertEqual({}, out)

    def test_verify_rejects_one_changed_byte_an_added_page_and_an_unknown_root(self):
        spot = self.signed.index(b"First page")
        changed = self.signed[:spot] + b"G" + self.signed[spot + 1 :]
        self.assertFalse(self.verify(changed)["valid"])
        self.assertFalse(self.verify(rewrite(self.signed, add_page))["wholeFile"])
        self.assertFalse(self.verify(self.signed, Authority().pem)["trusted"])
        unsigned = self.verify(self.source)
        self.assertEqual((False, None), (unsigned["valid"], unsigned["signer"]))

    def test_without_a_trusted_timestamp_there_is_no_time(self):
        place, prepared = self.place, self.prepared
        ours = self.ours
        a, b = place["before"], place["after"]
        digest = hashlib.sha256(prepared[:a] + prepared[b:]).digest()
        cms = ours.cms(digest).hex().encode()
        bare = prepared[: a + 1] + cms.ljust(b - a - 2, b"0") + prepared[b - 1 :]
        self.assertIsNone(self.verify(bare)["timestamp"])


class Render(unittest.TestCase):
    def render(self, body, **more):
        result, out = run("render", {}, final=body, **more)
        valid("done-render", {"result": result})
        return result, out

    def test_every_page_is_drawn_and_the_file_is_kept_as_it_is(self):
        body = pdf("One", "Two", "Three")
        result, out = self.render(body)
        self.assertEqual(dict(pages=3, signatures=0, changes=None, notice=None), result)
        self.assertEqual(body, out["rendition.pdf"])
        self.assertEqual(
            {"rendition.pdf", "page-1.webp", "page-2.webp", "page-3.webp"}, set(out)
        )
        self.assertEqual(b"WEBP", out["page-1.webp"][8:12])

    def test_encrypted_or_xfa_pdf_is_reported_as_not_printable(self):
        w = PdfFileWriter()
        add_page(w)
        w.encrypt("owner", "")
        locked = io.BytesIO()
        w.write(locked)

        def xfa(w):
            form = generic.DictionaryObject(
                {
                    generic.pdf_name("/Fields"): generic.ArrayObject(),
                    generic.pdf_name("/XFA"): generic.pdf_string("x"),
                }
            )
            w.root["/AcroForm"] = w.add_object(form)
            w.update_root()

        for body, reason in (
            (locked.getvalue(), render.UNREADABLE),
            (rewrite(pdf("Form"), xfa), render.FORM),
            (b"%PDF-1.4 broken", render.UNREADABLE),
        ):
            result, out = self.render(body)
            self.assertEqual(reason, result["notice"])
            self.assertEqual((0, {}), (result["pages"], out))

    def test_over_100_pages_is_reported_not_cut(self):
        result, out = self.render(pdf(*["x"] * 101))
        self.assertIn("100", result["notice"])
        self.assertEqual({}, out)

    def test_diff_lists_changed_paragraphs_only(self):
        old = pdf("Rule one stays. Limit is ten thousand. Rule three stays.", "Appendix two.")
        new = pdf("Rule one stays. Limit is five thousand. Rule three stays.", "Appendix one.")
        result, out = self.render(new, previous=old)
        diff = json.loads(out["diff.json"])
        self.assertEqual((2, 2), (result["changes"], len(diff["changes"])))
        first = diff["changes"][0]
        self.assertEqual(1, first["page"])
        kept = "".join(p["text"] for p in first["parts"] if p["kind"] != "removed")
        self.assertEqual("Limit is five thousand.", kept)
        self.assertIn(dict(kind="removed", text="ten"), first["parts"])
        self.assertIn(dict(kind="added", text="five"), first["parts"])
        self.assertEqual(2, diff["changes"][1]["page"])
        self.assertEqual(0, self.render(new, previous=new)[0]["changes"])


class Jobs(unittest.TestCase):
    """Runs the real client against a stand-in for the C# API."""

    def run_job(self, kind, bodies, down=(), name=None, **more):
        ticket = json.loads((CONTRACTS / f"examples/claim-{kind}.json").read_text())
        base = "/internal/jobs/" + ticket["id"]
        for field, body in bodies.items():
            ticket[field] = dict(
                ticket["input"],
                url=f"{base}/{field}",
                sha256=hashlib.sha256(body).hexdigest(),
                size=len(body),
                name=name or ticket["input"]["name"],
            )
        ticket.update(more)
        calls = []

        def api(request):
            verb = request.url.path.split("/")[-1]
            self.assertEqual("api", request.url.host)
            if verb == "claim":
                return httpx.Response(200, json=ticket)
            if verb in down:
                return httpx.Response(down[verb])
            if verb in bodies:
                return httpx.Response(200, content=bodies[verb])
            if verb != "beat":
                calls.append((verb, request.content))
            return httpx.Response(204)

        client = worker.connect("http://api", "secret", httpx.MockTransport(api))
        self.assertTrue(worker.run_one(client, [kind]))
        return calls

    def test_a_rendering_uploads_everything_then_reports(self):
        body = pdf("One")
        *files, (verb, report) = self.run_job(
            "render", dict(input=body, previous=body), name="a.pdf"
        )
        self.assertEqual(
            {"rendition.pdf", "diff.json", "page-1.webp"}, {n for n, _ in files}
        )
        valid("done-render", json.loads(report))
        self.assertEqual("done", verb)

    def test_office_files_are_converted_and_an_outage_is_not_the_files_fault(self):
        source = json.loads((CONTRACTS / "examples/claim-render.json").read_text())
        self.assertTrue(source["input"]["name"].endswith(".docx"))
        with patch.object(office, "request", return_value=pdf("Converted")) as convert:
            calls = self.run_job("render", dict(input=b"word", previous=pdf("x")))
        self.assertEqual("docx", convert.call_args.args[0])
        self.assertIn("rendition.pdf", dict(calls))
        with (
            patch.object(office, "request", side_effect=ValueError),
            patch.object(office, "check"),
        ):
            [(verb, report)] = self.run_job("render", dict(input=b"word"), previous=None)
        self.assertTrue(json.loads(report)["result"]["notice"])
        with (
            patch.object(office, "request", side_effect=ValueError),
            patch.object(office, "check", side_effect=Unavailable("office")),
        ):
            [(verb, report)] = self.run_job("render", dict(input=b"word"), previous=None)
        self.assertEqual("dependency_unavailable", json.loads(report)["code"])

    def test_a_seal_uploads_the_prepared_file(self):
        (name, body), (verb, report) = self.run_job("seal", dict(input=pdf("One")))
        self.assertEqual(("prepared.pdf", "done"), (name, verb))
        self.assertEqual(len(body), json.loads(report)["result"]["length"])

    def test_job_never_receives_a_key_or_url_outside_the_core(self):
        claim = json.loads((CONTRACTS / "examples/claim-verify.json").read_text())
        for field, value in (
            ("input", dict(claim["input"], url="http://elsewhere/input")),
            ("roots", ["-----BEGIN PRIVATE KEY-----"]),
        ):
            with self.assertRaises(Exception):
                valid("claim", dict(claim, **{field: value}))
        calls = self.run_job(
            "verify", {}, input=dict(claim["input"], url="http://elsewhere/input")
        )
        self.assertEqual("fail", calls[-1][0])


if __name__ == "__main__":
    unittest.main()
