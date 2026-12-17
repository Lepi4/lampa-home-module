FROM python:3.12-alpine
WORKDIR /app
COPY hub.py /app/hub.py
COPY hub-peer /usr/local/bin/hub-peer
RUN chmod +x /usr/local/bin/hub-peer && mkdir -p /data && chown 65534:65534 /data
USER 65534:65534
EXPOSE 18765
CMD ["python3", "/app/hub.py"]
