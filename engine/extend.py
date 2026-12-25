"""Add what proves a signature later: certificates, revocation lists and room for a time stamp over all of it.

The C# core fetches the lists and the time stamp, because the engine has no network."""

import asyncio
import io

RESERVED = 32768


def run(args, inside, out):
    body, before, after = asyncio.run(
        extend((inside / "signed").read_bytes(), args["roots"], args["crls"])
    )
    (out / "prepared.pdf").write_bytes(body)
    return dict(before=before, after=after, length=len(body))


async def extend(body, roots, crls):
    from pyhanko.pdf_utils.incremental_writer import IncrementalPdfFileWriter
    from pyhanko.pdf_utils.reader import PdfFileReader
    from pyhanko.sign.fields import SigFieldSpec
    from pyhanko.sign.signers.cms_embedder import PdfCMSEmbedder, SigIOSetup, SigObjSetup
    from pyhanko.sign.signers.pdf_byterange import DocumentTimestamp
    from pyhanko.sign.validation.dss import async_add_validation_info
    from pyhanko_certvalidator.errors import PathBuildingError

    from .verify import trust

    def signatures():
        found = PdfFileReader(io.BytesIO(body), strict=False).embedded_signatures
        return [s for s in found if s.sig_object_type != "/DocTimeStamp"]

    count = len(signatures())
    for i in range(count):
        # A certificate that names a list which is not here is an error, not half a proof.
        context = trust(roots, crls, revocation_mode="hard-fail")
        try:
            added = await async_add_validation_info(signatures()[i], context)
        except PathBuildingError:
            # Somebody outside signed the file before it was uploaded. The last signature is always ours.
            if i == count - 1:
                raise
            continue
        body = added.getvalue()

    w = IncrementalPdfFileWriter(io.BytesIO(body), strict=False)
    name = f"TraceCaseTime{len(w.prev.embedded_signatures) + 1}"
    steps = PdfCMSEmbedder(new_field_spec=SigFieldSpec(name)).write_cms(
        field_name=name, writer=w, existing_fields_only=False
    )
    next(steps)
    steps.send(SigObjSetup(sig_placeholder=DocumentTimestamp(bytes_reserved=RESERVED)))
    digest, output = steps.send(SigIOSetup(md_algorithm="sha256", in_place=False))
    return output.getvalue(), digest.reserved_region_start, digest.reserved_region_end
