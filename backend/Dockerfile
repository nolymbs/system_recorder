FROM python:3.11-slim

LABEL org.opencontainers.image.source="https://github.com/nolymbs/system_recorder" \
      org.opencontainers.image.description="System Recorder Backend & Admin Panel (/adminnn)"

WORKDIR /app

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PORT=8033 \
    DB_PATH=/app/data/system_recorder.db \
    CONFIG_PATH=/app/config \
    SCREENSHOTS_DIR=/app/data/screenshots

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY app.py .
COPY assets ./assets

RUN mkdir -p /app/data /app/config

EXPOSE 8033

CMD ["sh", "-c", "uvicorn app:app --host 0.0.0.0 --port ${PORT:-8033}"]
