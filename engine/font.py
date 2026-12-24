"""Run once while the image is built: PDF text needs a single font file, and Noto ships its Asian faces as one collection."""

import sys

from fontTools.ttLib import TTCollection


def extract(collection, name, target):
    with TTCollection(collection) as fonts:
        next(f for f in fonts if f["name"].getDebugName(4) == name).save(target)


if __name__ == "__main__":
    extract(*sys.argv[1:])
