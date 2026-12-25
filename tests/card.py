"""What people have outside the platform: an authority that issues cards, and a program that signs PDFs with them.

card.py authority FOLDER ADDRESS   makes the authority; ADDRESS is where it publishes its list of revoked cards
card.py issue FOLDER NAME DAYS     prints the certificate of a new card as PEM
card.py sign FOLDER NAME IN OUT [TIME-STAMPING ADDRESS]
card.py later FOLDER NAME DAYS FILE ROOT...   whether that signature can be proven that many days from now
"""

import asyncio
import base64
import datetime
import sys
from pathlib import Path

import test_signing as base
from asn1crypto import pem
from cryptography import x509
from cryptography.hazmat.primitives import serialization
from pyhanko.sign import signers, timestamps


def authority(folder, address):
    ca = base.Authority(crl=address)
    (folder / "people.pem").write_text(ca.pem)
    (folder / "people.crl").write_bytes(base64.b64decode(ca.crl()))
    (folder / "people.key").write_bytes(private(ca.root_key))
    (folder / "people.url").write_text(address)


def private(key):
    return key.private_bytes(
        serialization.Encoding.PEM,
        serialization.PrivateFormat.PKCS8,
        serialization.NoEncryption(),
    )


def issue(folder, name, days):
    ca = base.Authority(crl=(folder / "people.url").read_text())
    ca.root = x509.load_pem_x509_certificate((folder / "people.pem").read_bytes())
    ca.root_key = serialization.load_pem_private_key((folder / "people.key").read_bytes(), None)
    ca.days = int(days)
    cert, key = ca.pair(name)
    text = pem.armor("CERTIFICATE", cert.dump())
    (folder / f"{name}.pem").write_bytes(text)
    (folder / f"{name}.key").write_bytes(pem.armor("PRIVATE KEY", key.dump()))
    print(text.decode())


def sign(folder, name, source, target, time=None):
    from test_personal import sign as put

    card = signers.SimpleSigner.load(str(folder / f"{name}.key"), str(folder / f"{name}.pem"))
    stamper = timestamps.HTTPTimeStamper(time) if time else None
    body = Path(source).read_bytes()
    Path(target).write_bytes(put(body, card, stamper, field=name, visible=True))


def later(folder, name, days, file, *roots):
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.ades.report import AdESStatus
    from pyhanko.sign.validation.ades import ades_lta_validation
    from pyhanko.sign.validation.policy_decl import (
        PdfSignatureValidationSpec,
        SignatureValidationSpec,
    )
    from pyhanko_certvalidator.context import CertValidationPolicySpec
    from pyhanko_certvalidator.ltv.types import ValidationTimingInfo
    from pyhanko_certvalidator.policy_decl import CertRevTrustPolicy
    from pyhanko_certvalidator.policy_decl import RevocationCheckingPolicy as Checking
    from pyhanko_certvalidator.registry import SimpleTrustManager

    when = datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(days=int(days))
    trust = [
        base.Authority.asn1(x509.load_pem_x509_certificate(Path(r).read_bytes())) for r in roots
    ]
    policy = CertValidationPolicySpec(
        trust_manager=SimpleTrustManager.build(trust),
        revinfo_policy=CertRevTrustPolicy(Checking.from_legacy("hard-fail")),
    )
    spec = PdfSignatureValidationSpec(SignatureValidationSpec(policy))
    with open(file, "rb") as handle:
        signature = next(
            s for s in PdfFileReader(handle).embedded_signatures if s.field_name == name
        )
        timing = ValidationTimingInfo(when, when, False)
        found = asyncio.run(ades_lta_validation(signature, spec, timing))
    if found.ades_subindic.status != AdESStatus.PASSED:
        sys.exit(f"{name}: {found.ades_subindic}")
    print("proven")


if __name__ == "__main__":
    base.setUpModule()
    command, folder, *rest = sys.argv[1:]
    dict(authority=authority, issue=issue, sign=sign, later=later)[command](Path(folder), *rest)
