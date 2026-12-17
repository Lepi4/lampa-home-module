# Channel Manager IPTV: каналы из нескольких источников (Enigma2, Tvheadend, M3U/HLS), буферизованный поток /stream/<id>,
# плейлист /playlist.m3u8, при необходимости перекодирование на GPU (VAAPI, Intel/AMD).
FROM python:3.12-slim-bookworm

RUN apt-get update \
 && apt-get install -y --no-install-recommends ffmpeg ca-certificates \
 && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY channel-manager/requirements.txt /app/
RUN pip install --no-cache-dir -r requirements.txt
COPY channel-manager/channel_manager.py channel-manager/measure_gain.py channel-manager/migrate_from_tvlink.py /app/

# Исходный код ожидает данные в /opt/channel-manager/ (база, config.json, кэши). Переносим их в том /data, исходник не правя.
RUN sed -i 's#/opt/channel-manager/#/data/#g' /app/channel_manager.py /app/measure_gain.py \
 && mkdir -p /data

VOLUME /data
EXPOSE 3002
CMD ["python3", "/app/channel_manager.py", "--port", "3002", "--db", "/data/channels.db"]
