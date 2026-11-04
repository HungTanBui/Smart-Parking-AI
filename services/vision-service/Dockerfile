# vision-service chạy bằng ONNX Runtime: không PyTorch / EasyOCR → image ~700 MB thay vì ~3 GB, khởi động vài giây.
FROM python:3.12-slim

RUN apt-get update && apt-get install -y --no-install-recommends libglib2.0-0 \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY requirements.txt ./
RUN pip install --no-cache-dir --default-timeout=1000 -r requirements.txt

COPY app ./app
# Model ONNX (xe, biển số, đọc chữ, kiểu thân xe, tìm mặt + so khớp mặt) + file .json mô tả nhãn – file .pt chỉ dùng cho train (.dockerignore).
COPY models/ ./models/

ENV VISION_DEVICE=cpu VISION_RUNTIME=onnx VISION_OCR_ENGINE=crnn VISION_PORT=5001 PYTHONUNBUFFERED=1
EXPOSE 5001
RUN useradd --create-home vision
USER vision
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD python -c "import urllib.request; urllib.request.urlopen('http://127.0.0.1:5001/health', timeout=3)"
CMD ["python", "-m", "app.main"]
