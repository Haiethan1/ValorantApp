# Privacy-safe daily prod digest runner (docs/plans/prod-digest.md).
# Build from the repo root:
#   docker build -f deploy/digest/Dockerfile -t valorantapp-digest:latest .
FROM python:3.9-slim

LABEL org.opencontainers.image.source=https://github.com/Haiethan1/ValorantApp

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1

WORKDIR /app
COPY tools/digest/ .

# Non-root default; the k8s CronJob sets runAsUser/runAsGroup to match the NAS data owner.
USER 65534:65534

ENTRYPOINT ["python3", "/app/post.py"]
