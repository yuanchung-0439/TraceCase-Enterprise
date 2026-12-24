FROM python:3.11-slim
WORKDIR /srv
ENV PYTHONUNBUFFERED=1 PYTHONDONTWRITEBYTECODE=1 TRACECASE_CONTAINER=1 TRACECASE_OCR_ZH=1
RUN apt-get update && apt-get install -y --no-install-recommends file tesseract-ocr-chi-tra tesseract-ocr-eng tesseract-ocr && rm -rf /var/lib/apt/lists/*
COPY requirements.txt ./
COPY --chown=10001:10001 enterprise/requirements.txt enterprise/
RUN pip install --no-cache-dir -r requirements.txt -r enterprise/requirements.txt && mkdir data && chown 10001 data
COPY enterprise/flow-requirements.txt enterprise/
RUN pip install --no-cache-dir -r enterprise/flow-requirements.txt -r enterprise/requirements.txt
COPY --chown=10001:10001 guard/__init__.py guard/fusion.py guard/ollama.py guard/
COPY --chown=10001:10001 engine/ engine/
COPY --chown=10001:10001 enterprise/ enterprise/
COPY --chown=10001:10001 web/canvas.mjs web/
USER 10001
ENTRYPOINT ["python","-m","enterprise.server"]
