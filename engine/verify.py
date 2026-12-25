"""Check a signed PDF with other software than the one that signed it."""

import io


def check(signature, roots=()):
    from pyhanko.sign.validation import validate_pdf_signature, validate_pdf_timestamp
    from pyhanko_certvalidator import ValidationContext

    context = ValidationContext(trust_roots=list(roots), allow_fetching=False)
    # A long-term signature is followed by a time stamp for the whole document.
    if signature.sig_object_type == "/DocTimeStamp":
        return validate_pdf_timestamp(signature, context)
    return validate_pdf_signature(signature, context)


def untouched(status):
    """Whether the signed bytes are the same, and nothing later altered the content."""
    from pyhanko.sign.diff_analysis import ModificationLevel
    from pyhanko.sign.validation.status import DocumentTimestampStatus

    level = status.modification_level
    allowed = level is None or level <= ModificationLevel.FORM_FILLING
    # A time stamp grants no permissions, so there are none to exceed.
    permitted = status.docmdp_ok or isinstance(status, DocumentTimestampStatus)
    return status.intact and status.valid and allowed and permitted


def run(args, inside, out):
    from asn1crypto import pem, x509
    from pyhanko.pdf_utils.misc import PdfError
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.validation import SignatureCoverageLevel
    from pyhanko.sign.validation.errors import SignatureValidationError

    result = dict(
        valid=False,
        trusted=False,
        wholeFile=False,
        timestamp=None,
        signer=None,
        earlierSignaturesValid=False,
    )
    roots = [
        x509.Certificate.load(der)
        for text in args["roots"]
        for _, _, der in pem.unarmor(text.encode(), multiple=True)
    ]

    try:
        reader = PdfFileReader(io.BytesIO((inside / "signed").read_bytes()))
        *earlier, ours = reader.embedded_signatures
        status = check(ours, roots)
        time = status.timestamp_validity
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
        pass
    return result
