FROM python:3.11-slim
WORKDIR /srv
ENV PYTHONUNBUFFERED=1 PYTHONDONTWRITEBYTECODE=1 TRACECASE_OCR_ZH=1 TRACECASE_SIGN_FONT=/srv/sign.otf
RUN apt-get update \
    && apt-get install -y --no-install-recommends file tesseract-ocr tesseract-ocr-eng tesseract-ocr-chi-tra fonts-noto-cjk \
    && rm -rf /var/lib/apt/lists/*
COPY engine/requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt
COPY guard/__init__.py guard/fusion.py guard/ollama.py guard/
COPY engine/ engine/
RUN python engine/font.py /usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc 'Noto Sans CJK TC' /srv/sign.otf
USER 10001:10001
ENTRYPOINT ["python", "-m", "engine.worker"]
