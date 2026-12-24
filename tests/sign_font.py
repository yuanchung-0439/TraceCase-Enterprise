"""A small font for tests: only the characters that tests and the approval page write.

The engine image carries a whole Chinese font. Reading one again for every file would slow the tests down.
"""

from pathlib import Path
import sys

from fontTools import subset

ROOT = Path(__file__).parents[1]
sys.path.insert(0, str(ROOT))
from engine import font  # noqa: E402

FONTS = (
    ("/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc", "Noto Sans CJK TC"),
    ("/System/Library/Fonts/STHeiti Medium.ttc", "Heiti TC Medium"),
)


def build(target):
    for path, name in FONTS:
        if Path(path).exists():
            break
    else:
        raise RuntimeError("install fonts-noto-cjk")
    font.extract(path, name, target)
    sources = [*(ROOT / "tests").glob("*.cjs"), ROOT / "tests/test_signing.py"]
    sources += [ROOT / "engine/seal.py", ROOT / "src/TraceCase.Core/TraceDb.cs"]
    options = subset.Options(
        ignore_missing_unicodes=True,
        notdef_outline=True,
        name_IDs=["*"],
        name_languages=["*"],
        name_legacy=True,
    )
    face = subset.load_font(target, options)
    keep = subset.Subsetter(options)
    keep.populate(text="".join(p.read_text() for p in sources))
    keep.subset(face)
    subset.save_font(face, target, options)


if __name__ == "__main__":
    build(sys.argv[1])
