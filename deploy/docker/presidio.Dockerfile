# Build from the repository root:  docker build -f deploy/docker/presidio.Dockerfile -t <registry>/rag-presidio:1.0.0 .
# Adds Stanza (English and Arabic NER) and this project's recognizers to the official image.
# Models are downloaded at build time, so the running container needs no internet access.
FROM ghcr.io/data-privacy-stack/presidio-analyzer:2.2.366

USER root
# CPU-only torch first, otherwise pip pulls several gigabytes of GPU libraries for Stanza.
RUN pip install --no-cache-dir "torch==2.16.0" --index-url https://download.pytorch.org/whl/cpu \
 && pip install --no-cache-dir "stanza==1.15.1"

ENV STANZA_RESOURCES_DIR=/app/stanza_resources \
    TLDEXTRACT_CACHE=/app/tldextract_cache \
    ANALYZER_CONF_FILE=/app/rag/analyzer.yaml \
    NLP_CONF_FILE=/app/rag/nlp.yaml \
    RECOGNIZER_REGISTRY_CONF_FILE=/app/rag/recognizers.yaml

COPY deploy/presidio/analyzer.yaml deploy/presidio/nlp.yaml deploy/presidio/recognizers.yaml /app/rag/

# Fetch the Stanza models and the public-suffix list used by the email recognizer.
RUN python -c "import stanza; stanza.download('en'); stanza.download('ar')" \
 && python -c "import tldextract; tldextract.extract('a@example.com')" \
 && chown -R 1001:1001 /app
USER 1001
