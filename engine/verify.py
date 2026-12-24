"""Check a signed PDF with other software than the one that signed it."""

import base64
import hashlib
import io


def trust(roots, crls=(), **options):
    from asn1crypto import crl, pem, x509
    from pyhanko_certvalidator import ValidationContext

    return ValidationContext(
        trust_roots=[
            x509.Certificate.load(der)
            for text in roots
            for _, _, der in pem.unarmor(text.encode(), multiple=True)
        ],
        crls=[crl.CertificateList.load(base64.b64decode(c)) for c in crls or ()],
        allow_fetching=False,
        **options,
    )


def check(signature, roots=(), crls=()):
    from pyhanko.sign.validation import validate_pdf_signature, validate_pdf_timestamp

    context = trust(roots, crls)
    # A long-term signature is followed by a time stamp for the whole document.
    if signature.sig_object_type == "/DocTimeStamp":
        return validate_pdf_timestamp(signature, context)
    # The time stamp of a personal signature may come from a service with a root of its own.
    return validate_pdf_signature(signature, context, ts_validation_context=trust(roots, crls))


def untouched(status):
    """Whether the signed bytes are the same, and nothing later altered the content."""
    from pyhanko.sign.diff_analysis import ModificationLevel
    from pyhanko.sign.validation.status import DocumentTimestampStatus

    level = status.modification_level
    allowed = level is None or level <= ModificationLevel.FORM_FILLING
    # A time stamp grants no permissions, so there are none to exceed.
    permitted = status.docmdp_ok or isinstance(status, DocumentTimestampStatus)
    return status.intact and status.valid and allowed and permitted


def look(args, inside):
    from pyhanko.pdf_utils.misc import PdfError
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.validation import SignatureCoverageLevel
    from pyhanko.sign.validation.errors import SignatureValidationError
    from pyhanko.sign.validation.status import DocumentTimestampStatus

    result = dict(
        valid=False,
        trusted=False,
        wholeFile=False,
        timestamp=None,
        signer=None,
        earlierSignaturesValid=False,
    )
    try:
        reader = PdfFileReader(io.BytesIO((inside / "signed").read_bytes()))
        *earlier, ours = reader.embedded_signatures
        status = check(ours, args["roots"], args["crls"])
        alone = isinstance(status, DocumentTimestampStatus)
        time = status if alone else status.timestamp_validity
        result.update(
            valid=untouched(status),
            trusted=status.trusted,
            wholeFile=status.coverage == SignatureCoverageLevel.ENTIRE_FILE,
            timestamp=time.timestamp.isoformat()
            if time and time.valid and time.intact and time.trusted
            else None,
            signer=status.signing_cert.subject.native.get("common_name"),
            earlierSignaturesValid=all(untouched(check(s)) for s in earlier),
        )
    except (PdfError, SignatureValidationError, ValueError):
        return result, None, None
    return result, reader, status


def run(args, inside, out):
    return look(args, inside)[0]


def personal(args, inside, out):
    """The same for a file that somebody signed elsewhere, compared with the one they were given."""
    from pyhanko.pdf_utils import generic
    from pyhanko.pdf_utils.misc import PdfError
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.diff_analysis import (
        DEFAULT_DIFF_POLICY,
        DiffResult,
        ModificationLevel,
        SuspiciousModification,
    )
    from pyhanko.sign.fields import MDPPerm

    name = generic.pdf_name
    result, reader, status = look(args, inside)
    result.update(unchanged=False, added=0, certificate=None, locked=False, revoked=False)
    if not reader:
        return result
    given = (inside / "previous").read_bytes()
    before = PdfFileReader(io.BytesIO(given), strict=False)
    result.update(
        added=max(0, len(reader.embedded_signatures) - len(before.embedded_signatures)),
        certificate=hashlib.sha256(status.signing_cert.dump()).hexdigest(),
        # A certifying signature also claims to be the first and only one of its kind.
        locked=reader.embedded_signatures[-1].docmdp_level == MDPPerm.NO_CHANGES
        or "/Perms" in reader.root
        and "/Perms" not in before.root,
        revoked=bool(getattr(status, "revoked", False)),
    )
    if (inside / "signed").read_bytes().startswith(given):
        try:
            base = reader.get_historical_resolver(before.xrefs.total_revisions - 1)
            # The rules are made for files that already carry a signature. An empty form says the same as none.
            if "/AcroForm" not in base.root:
                empty = generic.DictionaryObject({name("/Fields"): generic.ArrayObject()})
                base.root[name("/AcroForm")] = empty
            flags = reader.root["/AcroForm"].get("/SigFlags")
            if flags is not None:
                base.root["/AcroForm"][name("/SigFlags")] = flags
            found = DEFAULT_DIFF_POLICY.review_file(reader, base)
        except (PdfError, SuspiciousModification, ValueError) as error:
            found = error
        result["unchanged"] = (
            isinstance(found, DiffResult)
            and found.modification_level <= ModificationLevel.FORM_FILLING
            # Filling in another field is allowed by the format, but it changes what was approved.
            and found.changed_form_fields <= {reader.embedded_signatures[-1].field_name}
        )
    return result
