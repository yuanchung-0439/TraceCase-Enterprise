# For trying out company signatures only. Production uses a public time-stamping service.
FROM python:3.11-slim
RUN apt-get update && apt-get install -y --no-install-recommends openssl && rm -rf /var/lib/apt/lists/*
COPY tsa.py /tsa.py
USER 10001:10001
EXPOSE 8318
CMD ["python", "/tsa.py"]
