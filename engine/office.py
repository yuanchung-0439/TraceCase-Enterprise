"""Bounded local conversion and single-page rendering for the document reader."""

import base64
from io import BytesIO
import os

from .errors import Unavailable

LEGACY = {"doc", "xls", "ppt", "odt", "ods", "odp", "rtf"}
OFFICE = LEGACY | {"docx", "xlsx", "pptx"}
PAGED = OFFICE | {"pdf"}


def configured():
    return bool(os.getenv("TRACECASE_PREVIEW_SOCKET"))


def request(ext=None, body=None):
    import httpx

    if not configured() or (ext is not None and ext not in OFFICE):
        raise ValueError()
    try:
        with httpx.Client(
            transport=httpx.HTTPTransport(uds=os.environ["TRACECASE_PREVIEW_SOCKET"]),
            timeout=33 if ext else 4,
            trust_env=False,
            base_url="http://localhost",
        ) as client:
            if ext is None:
                client.get("/ready").raise_for_status()
                return
            with client.stream("POST", "/convert/" + ext, content=body) as response:
                response.raise_for_status()
                limit = 32 * 1024**2
                if not 0 < int(response.headers.get("content-length", 0)) <= limit:
                    raise ValueError()
                data = bytearray()
                for part in response.iter_raw():
                    if len(data) + len(part) > limit:
                        raise ValueError()
                    data.extend(part)
                if not data.startswith(b"%PDF-"):
                    raise ValueError()
                return bytes(data)
    except httpx.HTTPError:
        raise ValueError("Office conversion unavailable") from None


def check():
    """Tell a file that cannot be converted from a converter that is down."""
    import httpx

    try:
        request()
    except (ValueError, OSError, httpx.HTTPError):
        raise Unavailable("office") from None


def render(body, ext, number):
    """Executed only by the resource-limited inspection subprocess."""
    import pypdfium2 as pdf
    from .media import recognize
    from .screen import normalize

    if ext not in PAGED or number < 1:
        raise ValueError()
    with pdf.PdfDocument(body if ext == "pdf" else request(ext, body)) as doc:
        if not 1 <= len(doc) <= 100:
            raise ValueError()
        if number > len(doc):
            return {"missing": True}
        page = doc[number - 1]
        width, height = page.get_size()
        if not 0 < min(width, height) <= max(width, height) <= 4000:
            raise ValueError()
        text = normalize(page.get_textpage().get_text_bounded())
        bitmap = page.render(scale=min(4, 1920 / max(width, height)))
        image = bitmap.to_pil().convert("RGB")
        # The visible image may include graphs, stamps and text in embedded images.
        visible = normalize(recognize(image))
        if len(text) + len(visible) > 47998:
            raise ValueError()
        out = BytesIO()
        image.save(out, format="WEBP", quality=87)
        return dict(
            pages=len(doc),
            image="data:image/webp;base64," + base64.b64encode(out.getvalue()).decode(),
            evidence=text + "\n" + visible,
            layer_length=len(text),
        )
