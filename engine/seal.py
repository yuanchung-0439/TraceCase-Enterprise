"""Add the approval page and leave room for a signature. The C# core checks this file and signs it itself."""

import asyncio
import io
import os

RESERVED = 32768  # Hexadecimal digits, so 16 KB. A signature with its timestamp takes about 5 KB.
WIDTH, HEIGHT, LEFT, RIGHT = 595, 842, 64, 531
INK, MUTED, LINE, GOLD = "0.12 0.19 0.22", "0.34 0.40 0.43", "0.85 0.89 0.90", "0.85 0.63 0.23"
REHEARSAL = dict(
    title="x", number="x", version=1, sourceSha256="0" * 64, signer="x", rows=[], notice=None
)


def run(args, inside, out):
    prepared, before, after = prepare(
        (inside / "rendition").read_bytes(), args["stamp"]
    )
    (out / "prepared.pdf").write_bytes(prepared)
    return dict(before=before, after=after, length=len(prepared))


def prepare(body, stamp):
    from pyhanko.pdf_utils.incremental_writer import IncrementalPdfFileWriter
    from pyhanko.sign import signers
    from pyhanko.sign.fields import MDPPerm, SigFieldSpec, SigSeedSubFilter
    from pyhanko.stamp import TextStampStyle

    w = IncrementalPdfFileWriter(io.BytesIO(body), strict=False)
    earlier = len(w.prev.embedded_signatures)
    field = SigFieldSpec(f"TraceCase{earlier + 1}")
    options = {}
    if not earlier:
        # Someone else's signature would count another page as a change. Only an unsigned file gets one.
        box = Pages(w, stamp).draw()
        field = SigFieldSpec("TraceCase1", on_page=-1, box=box)
        options = dict(certify=True, docmdp_permissions=MDPPerm.NO_CHANGES)
    meta = signers.PdfSignatureMetadata(
        field_name=field.sig_field_name,
        md_algorithm="sha256",
        subfilter=SigSeedSubFilter.PADES,
        name=stamp["signer"],
        **options,
    )
    # No certificate here, because the engine never signs.
    signer = signers.ExternalSigner(None, None, signature_value=256)
    # The page already shows the box. pyHanko would print its own stamp over it, in a font without Chinese.
    blank = TextStampStyle(stamp_text="", border_width=0)
    signing = signers.PdfSigner(meta, signer, new_field_spec=field, stamp_style=blank)
    digest, _, output = asyncio.run(
        signing.async_digest_doc_for_signing(w, bytes_reserved=RESERVED)
    )
    return (
        output.getvalue(),
        digest.reserved_region_start,
        digest.reserved_region_end,
    )


class Pages:
    """A plain table. Rows that do not fit continue on another page."""

    def __init__(self, writer, stamp):
        from pyhanko.pdf_utils.font.opentype import GlyphAccumulatorFactory

        self.w, self.stamp = writer, stamp
        self.font = GlyphAccumulatorFactory(
            os.environ["TRACECASE_SIGN_FONT"]
        ).create_font_engine(writer)
        self.known = self.font.tt.getBestCmap()
        self.content, self.y = [], HEIGHT - 80

    def width(self, text, size):
        return self.font.shape(text).x_advance * size

    def wrap(self, text, size, room):
        lines, line = [], ""
        for char in " ".join(text.split()):
            # Dropping a rare character would silently change somebody's name.
            if ord(char) not in self.known:
                char = f"[U+{ord(char):04X}]"
            if line and self.width(line + char, size) > room:
                lines.append(line)
                line = ""
            line += char
        return [*lines, line]

    def text(self, x, y, text, size=11, color=INK):
        ops = self.font.shape(text).graphics_ops.decode("latin-1")
        self.content.append(
            f"BT {color} rg /F1 {size} Tf {x:.2f} {y:.2f} Td {ops} ET"
        )

    def rule(self, y):
        self.content.append(f"{LINE} RG 0.8 w {LEFT} {y} m {RIGHT} {y} l S")

    def finish(self):
        from pyhanko.pdf_utils import generic
        from pyhanko.pdf_utils.generic import pdf_name
        from pyhanko.pdf_utils.writer import PageObject

        fonts = generic.DictionaryObject({pdf_name("/F1"): self.font.as_resource()})
        stream = generic.StreamObject(stream_data="\n".join(self.content).encode("latin-1"))
        stream.compress()
        self.w.insert_page(
            PageObject(
                contents=self.w.add_object(stream),
                media_box=(0, 0, WIDTH, HEIGHT),
                resources=generic.DictionaryObject({pdf_name("/Font"): fonts}),
            )
        )
        self.content, self.y = [], HEIGHT - 80

    def need(self, height):
        if self.y - height < 60:
            self.finish()

    def line(self, text, size=11, color=INK, leading=18):
        for part in self.wrap(text, size, RIGHT - LEFT):
            self.need(leading)
            self.text(LEFT, self.y, part, size, color)
            self.y -= leading

    def draw(self):
        """Returns the place of the signature field on the last page."""
        s = self.stamp
        self.line("簽核紀錄", 20, leading=34)
        self.line(f"{s['title']}　第 {s['version']} 版", 12, leading=20)
        self.line(f"案件 {s['number']}", 12, leading=20)
        self.line(f"原始檔案 SHA-256　{s['sourceSha256']}", 8.5, MUTED, 14)
        self.y -= 16
        columns = ((LEFT, 130), (LEFT + 140, 200), (LEFT + 350, 117))
        for (x, _), head in zip(columns, ("關卡", "核准人", "時間")):
            self.text(x, self.y, head, 10, MUTED)
        self.rule(self.y - 9)
        self.y -= 28
        for row in s["rows"]:
            cells = [
                self.wrap(row[key], 11, room)
                for key, (_, room) in zip(("step", "person", "at"), columns)
            ]
            height = 17 * max(map(len, cells))
            self.need(height)
            for (x, _), cell in zip(columns, cells):
                for i, part in enumerate(cell):
                    self.text(x, self.y - 17 * i, part)
            self.rule(self.y - height + 8)
            self.y -= height + 10
        self.need(120)
        top, low = self.y - 6, self.y - 86
        self.content.append(
            f"{GOLD} RG 1.4 w {LEFT} {low} {RIGHT - LEFT} {top - low} re S"
        )
        self.disc(LEFT + 42, (top + low) / 2, 20, 8)
        for i, part in enumerate(self.wrap(s["signer"], 14, RIGHT - LEFT - 100)[:2]):
            self.text(LEFT + 80, top - 28 - 17 * i, part, 14)
        self.text(LEFT + 80, low + 32, "公司數位簽章", 11)
        self.text(LEFT + 80, low + 15, "簽章時間與有效性請以 PDF 閱讀軟體顯示的為準。", 9, MUTED)
        self.y = low - 24
        if s["notice"]:
            self.line(s["notice"], 12)
        self.finish()
        return LEFT, low, RIGHT, top

    def disc(self, x, y, r, width):
        k = r * 0.5523
        self.content.append(
            f"{GOLD} RG {width} w {x + r} {y} m"
            f" {x + r} {y + k} {x + k} {y + r} {x} {y + r} c"
            f" {x - k} {y + r} {x - r} {y + k} {x - r} {y} c"
            f" {x - r} {y - k} {x - k} {y - r} {x} {y - r} c"
            f" {x + k} {y - r} {x + r} {y - k} {x + r} {y} c S"
        )
