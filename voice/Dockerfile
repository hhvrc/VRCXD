# The voice worker. Two images from one file: `cpu`, which also serves hosted transcription, and
# `cuda` with the CUDA 12 libraries CTranslate2 loads. Neither holds a model (README.md).

FROM python:3.13-slim-trixie AS cpu
WORKDIR /app
COPY requirements.txt ./
RUN pip install --no-cache-dir --require-hashes -r requirements.txt
COPY vrcxd_voice/ vrcxd_voice/
# No bytecode and no model hub at run time: the container is read-only and has no way out.
ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    VOICE_HOST=0.0.0.0 \
    VOICE_MODELS_DIR=/models
USER 10001:10001
EXPOSE 8090
HEALTHCHECK --start-period=120s --interval=15s --timeout=5s --retries=3 \
    CMD ["python", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:8090/ready', timeout=4)"]
ENTRYPOINT ["python", "-m", "vrcxd_voice"]

FROM cpu AS cuda
USER root
COPY requirements-cuda.txt ./
RUN pip install --no-cache-dir --require-hashes -r requirements-cuda.txt
ENV LD_LIBRARY_PATH=/usr/local/lib/python3.13/site-packages/nvidia/cublas/lib:/usr/local/lib/python3.13/site-packages/nvidia/cudnn/lib
USER 10001:10001
