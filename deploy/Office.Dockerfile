# The editor ships no Chinese font, and shows empty boxes without one.
FROM python:3.11-slim AS font
RUN apt-get update && apt-get install -y --no-install-recommends fonts-noto-cjk && pip install --no-cache-dir fonttools==4.60.1
COPY engine/font.py /srv/
RUN python /srv/font.py /usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc 'Noto Sans CJK TC' /srv/NotoSansCJKtc-Regular.otf

# Collabora Online Development Edition 26.04.7.1, for evaluation: 20 connections and 10 documents.
# For production, replace this with the image that comes with the licence.
FROM collabora/code@sha256:4bd55e0ce1d019bd491c661136c69eac51d8e2d0b273ce3d3da33f54f2fc798d
COPY --from=font --chmod=644 /srv/NotoSansCJKtc-Regular.otf /opt/collaboraoffice/share/fonts/truetype/
