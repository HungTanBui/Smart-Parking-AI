# Self-hosted Piper TTS for assistant-service (docker compose: service "piper", compose internal network only).
FROM python:3.12-slim
ARG VOICE=vi_VN-vais1000-medium
WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt \
 && mkdir voices \
 && python -m piper.download_voices ${VOICE} --data-dir voices \
 && useradd --create-home piper && chown -R piper /app
USER piper
ENV VOICE=${VOICE}
EXPOSE 5002
CMD ["sh", "-c", "python -m piper.http_server --host 0.0.0.0 --port 5002 --data-dir voices -m ${VOICE}"]
