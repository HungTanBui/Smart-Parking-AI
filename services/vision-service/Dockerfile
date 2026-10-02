FROM python:3.12-slim

# OpenCV / EasyOCR cần các thư viện hệ thống này.
RUN apt-get update && apt-get install -y --no-install-recommends libgl1 libglib2.0-0 \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY requirements.txt ./
RUN pip install --no-cache-dir --default-timeout=1000 -r requirements.txt \
    --extra-index-url https://download.pytorch.org/whl/cpu

# Tải sẵn model OCR khi build → container khởi động không cần mạng.
RUN python -c "import easyocr; easyocr.Reader(['en'], gpu=False)"

COPY app ./app
COPY models ./models

ENV VISION_DEVICE=cpu VISION_PORT=5001
EXPOSE 5001
RUN useradd --create-home vision && cp -r /root/.EasyOCR /home/vision/ && chown -R vision /home/vision
USER vision
CMD ["python", "-m", "app.main"]
