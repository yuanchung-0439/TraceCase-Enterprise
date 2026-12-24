"""People sign with their own card and software. The engine only says what it finds in the file they send."""

import asyncio
import base64
import datetime
import hashlib
import io
import unittest

import test_signing as base  # Skips by itself when the signing packages are missing.
from asn1crypto import crl
from pyhanko.pdf_utils.generic import pdf_name
from pyhanko.pdf_utils.incremental_writer import IncrementalPdfFileWriter
from pyhanko.pdf_utils.reader import PdfFileReader
from pyhanko.sign import fields, signers
from pyhanko.sign.validation.ades import ades_lta_validation
from pyhanko.sign.ades.report import AdESStatus
from pyhanko.sign.validation.policy_decl import (
    LocalKnowledge,
    PdfSignatureValidationSpec,
    SignatureValidationSpec,
)
from pyhanko_certvalidator.context import CertValidationPolicySpec
from pyhanko_certvalidator.ltv.types import ValidationTimingInfo
from pyhanko_certvalidator.policy_decl import REQUIRE_REVINFO, CertRevTrustPolicy
from pyhanko_certvalidator.revinfo.archival import CRLContainer
from pyhanko_certvalidator.registry import SimpleTrustManager

from test_engine import pdf, valid

setUpModule, tearDownModule = base.setUpModule, base.tearDownModule


def sign(body, signer, stamper=None, field="Mine", change=None, visible=False, **meta):
    """What an employee's own program does."""
    w = IncrementalPdfFileWriter(io.BytesIO(body))
    if change:
        change(w)
    spec = fields.SigFieldSpec(field, on_page=0, box=(40, 40, 200, 90) if visible else None)
    signing = signers.PdfSigner(
        signers.PdfSignatureMetadata(field_name=field, **meta),
        signer,
        timestamper=stamper,
        new_field_spec=spec,
    )
    return signing.sign_pdf(w).getvalue()


def retitle(w):
    """Puts other text on the page without touching the earlier bytes."""
    page = w.root["/Pages"]["/Kids"][0]
    other = w.add_object(
        base.generic.StreamObject(stream_data=b"BT /F1 24 Tf 72 720 Td (Changed) Tj ET")
    )
    page[pdf_name("/Contents")] = other
    w.update_container(page)


class Personal(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.ca = base.Authority(crl="http://ca.test/list.crl")
        cls.lee, cls.chen = cls.ca.credentials("李小姐"), cls.ca.credentials("陳先生")
        cls.body = pdf("Contract")

    def check(self, signed, previous=None, crls=None):
        args = dict(roots=[self.ca.pem], crls=crls or [self.ca.crl()])
        files = dict(signed=signed, previous=previous or self.body)
        result, made = base.run("verifypersonal", args, **files)
        valid("done-verifypersonal", dict(result=result))
        self.assertEqual({}, made)
        return result

    def test_a_good_signature_is_described(self):
        for visible in (False, True):
            r = self.check(sign(self.body, self.lee, self.ca.timestamper, visible=visible))
            facts = "valid trusted wholeFile unchanged earlierSignaturesValid".split()
            self.assertEqual([True] * 5, [r[f] for f in facts], r)
            self.assertEqual((1, "李小姐", False), (r["added"], r["signer"], r["locked"]))
            self.assertEqual(
                hashlib.sha256(self.lee.signing_cert.dump()).hexdigest(), r["certificate"]
            )
            self.assertIsNotNone(r["timestamp"])

    def test_without_a_time_stamp_there_is_no_time(self):
        r = self.check(sign(self.body, self.lee))
        self.assertTrue(r["valid"] and r["trusted"])
        self.assertIsNone(r["timestamp"])

    def test_a_second_person_signs_on_top(self):
        first = sign(self.body, self.lee)
        r = self.check(sign(first, self.chen, field="Second"), first)
        self.assertEqual(
            (1, "陳先生", True, True),
            (r["added"], r["signer"], r["unchanged"], r["earlierSignaturesValid"]),
        )
        both = sign(first, self.chen, field="Second")
        self.assertEqual(2, self.check(both)["added"])
        self.assertEqual(0, self.check(first, first)["added"])

    def test_a_lock_is_noticed(self):
        lock = dict(certify=True, docmdp_permissions=fields.MDPPerm.NO_CHANGES)
        self.assertTrue(self.check(sign(self.body, self.lee, **lock))["locked"])

    def test_a_change_before_signing_is_noticed(self):
        r = self.check(sign(self.body, self.lee, change=retitle))
        self.assertTrue(r["valid"])
        self.assertFalse(r["unchanged"])
        other = sign(pdf("Another contract"), self.lee)
        self.assertFalse(self.check(other)["unchanged"])

    def test_a_form_field_filled_in_before_signing_is_noticed(self):
        body = pdf("Limit")
        w = IncrementalPdfFileWriter(io.BytesIO(body))
        text, name = base.generic.pdf_string, pdf_name
        page = w.root["/Pages"]["/Kids"][0]
        box = base.generic.ArrayObject(map(base.generic.NumberObject, (60, 600, 200, 620)))
        field = base.generic.DictionaryObject(
            {
                name("/Type"): name("/Annot"),
                name("/Subtype"): name("/Widget"),
                name("/FT"): name("/Tx"),
                name("/T"): text("limit"),
                name("/V"): text("1000"),
                name("/Rect"): box,
            }
        )
        ref = w.add_object(field)
        page[name("/Annots")] = base.generic.ArrayObject([ref])
        w.root[name("/AcroForm")] = base.generic.DictionaryObject(
            {name("/Fields"): base.generic.ArrayObject([ref])}
        )
        w.update_container(page)
        w.update_root()
        out = io.BytesIO()
        w.write(out)
        form = out.getvalue()

        def fill(w):
            found = w.root["/AcroForm"]["/Fields"][0]
            found[name("/V")] = text("9000")
            w.update_container(found)

        self.assertTrue(self.check(sign(form, self.lee), form)["unchanged"])
        self.assertFalse(self.check(sign(form, self.lee, change=fill), form)["unchanged"])

    def test_something_added_after_signing_is_noticed(self):
        w = IncrementalPdfFileWriter(io.BytesIO(sign(self.body, self.lee)))
        retitle(w)
        out = io.BytesIO()
        w.write(out)
        r = self.check(out.getvalue())
        self.assertFalse(r["valid"] and r["wholeFile"])

    def test_a_revoked_or_unknown_certificate_is_not_trusted(self):
        signed = sign(self.body, self.lee)
        r = self.check(signed, crls=[self.ca.crl(self.lee)])
        self.assertEqual((False, True), (r["trusted"], r["revoked"]))
        stranger = base.Authority(crl="http://ca.test/list.crl").signer
        r = self.check(sign(self.body, stranger))
        self.assertEqual((False, False), (r["trusted"], r["revoked"]))

    def test_not_a_pdf_is_only_a_bad_result(self):
        r = self.check(self.body + b"garbage" * 50)
        self.assertEqual((False, 0), (r["valid"], r["added"]))
        self.assertFalse(self.check(b"%PDF-1.7 nothing")["valid"])


class LongTerm(unittest.TestCase):
    def extend(self, ca, signed):
        args = dict(roots=[ca.pem], crls=[ca.crl()])
        place, made = base.run("extend", args, signed=signed)
        valid("done-extend", dict(result=place))
        prepared = made["prepared.pdf"]
        self.assertTrue(prepared.startswith(signed))
        a, b = place["before"], place["after"]
        digest = hashlib.sha256(prepared[:a] + prepared[b:]).digest()
        token = asyncio.run(ca.timestamper.async_timestamp(digest, "sha256")).dump()
        text = token.hex().encode().ljust(b - a - 2, b"0")
        return prepared[: a + 1] + text + prepared[b - 1 :]

    @staticmethod
    def later(ca, body, days):
        """What a careful reader finds that many days later. It can still ask about the time stamp, which is valid."""
        when = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(days=days)
        policy = CertValidationPolicySpec(
            trust_manager=SimpleTrustManager.build([ca.asn1(ca.root)]),
            revinfo_policy=CertRevTrustPolicy(REQUIRE_REVINFO),
        )
        fresh = CRLContainer(crl.CertificateList.load(base64.b64decode(ca.crl(at=when))))
        spec = PdfSignatureValidationSpec(
            SignatureValidationSpec(policy, local_knowledge=LocalKnowledge(known_crls=[fresh]))
        )
        signature = PdfFileReader(io.BytesIO(body)).embedded_signatures[0]
        found = asyncio.run(
            ades_lta_validation(signature, spec, ValidationTimingInfo(when, when, False))
        )
        return found.ades_subindic.status == AdESStatus.PASSED

    def test_an_archived_signature_verifies_after_the_certificate_expired(self):
        ca = base.Authority(crl="http://ca.test/list.crl")
        # The person's certificate ends after 30 days, the time stamp's after five years.
        ca.days = 1800
        cert, key = ca.pair("長效時間戳", tsa=True)
        store = base.SimpleCertificateStore.from_certs([ca.asn1(ca.root)])
        ca.timestamper = base.timestamps.DummyTimeStamper(cert, key, store)
        first = sign(pdf("Contract"), ca.signer, ca.timestamper)
        self.assertFalse(self.later(ca, first, 400))
        extended = self.extend(ca, first)
        self.assertTrue(self.later(ca, extended, 400))
        r, _ = base.run("verify", dict(roots=[ca.pem], crls=[]), signed=extended)
        facts = "valid trusted wholeFile earlierSignaturesValid".split()
        self.assertEqual([True] * 4, [r[f] for f in facts], r)
        self.assertIsNotNone(r["timestamp"])

    def test_the_company_seal_can_be_extended(self):
        ca = base.Authority(crl="http://ca.test/list.crl")
        place, made = base.run("seal", dict(stamp=base.STAMP), rendition=pdf("One"))
        extended = self.extend(ca, ca.fill(made["prepared.pdf"], place))
        r, _ = base.run("verify", dict(roots=[ca.pem], crls=[]), signed=extended)
        self.assertTrue(r["valid"] and r["earlierSignaturesValid"], r)

    def test_missing_revocation_data_is_an_error_and_not_half_a_result(self):
        ca = base.Authority(crl="http://ca.test/list.crl")
        signed = sign(pdf("Contract"), ca.signer, ca.timestamper)
        with self.assertRaises(Exception):
            base.run("extend", dict(roots=[ca.pem], crls=[]), signed=signed)


if __name__ == "__main__":
    unittest.main()
