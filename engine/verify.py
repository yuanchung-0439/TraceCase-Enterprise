"""Check a signed PDF with other software than the one that signed it."""

import io


def run(args, inside, out):
    from asn1crypto import pem, x509
    from pyhanko.pdf_utils.misc import PdfError
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.diff_analysis import ModificationLevel
    from pyhanko.sign.validation import SignatureCoverageLevel, validate_pdf_signature
    from pyhanko.sign.validation.errors import SignatureValidationError
    from pyhanko_certvalidator import ValidationContext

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

    def check(signature):
        context = ValidationContext(trust_roots=roots, allow_fetching=False)
        return validate_pdf_signature(signature, context)

    def untouched(status):
        """Whether the signed bytes are the same, and nothing later altered the content."""
        level = status.modification_level
        allowed = level is None or level <= ModificationLevel.FORM_FILLING
        return status.intact and status.valid and allowed and status.docmdp_ok

    try:
        reader = PdfFileReader(io.BytesIO((inside / "signed").read_bytes()))
        *earlier, ours = reader.embedded_signatures
        status = check(ours)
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
