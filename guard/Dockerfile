FROM python:3.11-slim
WORKDIR /srv
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1
COPY requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt
COPY *.py guard/
RUN install -d -m 700 -o 10001 -g 10001 /run/guard
USER 10001:10001
ENTRYPOINT ["python","-m","guard.service"]
