# Lampac NextGen + мод HomeMedia (единый просмотр, Кинопаб, ТВ, YouTube, «Продолжить»).
# Базовый образ — официальный: https://github.com/lampac-nextgen/lampac (лицензия AGPL v3, сам Lampac мы не изменяем).
# Версию лучше закрепить тегом: LAMPAC_TAG=1.59.4 (на этой версии мод проверялся), если такой тег есть в реестре.
ARG LAMPAC_TAG=latest
FROM ghcr.io/lampac-nextgen/lampac:${LAMPAC_TAG}

USER root

# quickjs — JS-рантайм для yt-dlp (расшифровка ссылок YouTube), python3 — для yt-dlp (zipapp)
RUN apt-get update \
 && apt-get install -y --no-install-recommends quickjs python3 curl ca-certificates \
 && rm -rf /var/lib/apt/lists/*

# yt-dlp кладём отдельным файлом; обновляется командой: docker compose exec lampac /lampac/yt/yt-dlp -U
ARG YTDLP_URL=https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp
RUN mkdir -p /lampac/yt && curl -fsSL "$YTDLP_URL" -o /lampac/yt/yt-dlp && chmod 755 /lampac/yt/yt-dlp

# мод и заготовки конфигурации
COPY --chown=lampac:lampac server-mod/HomeMedia /lampac/mods/HomeMedia
COPY --chown=lampac:lampac docker/lampac/init.conf.template /opt/home-defaults/init.conf.template
COPY docker/lampac/entrypoint.sh /usr/local/bin/home-entrypoint.sh
RUN chmod 755 /usr/local/bin/home-entrypoint.sh \
 && chown -R lampac:lampac /lampac/yt \
 && mkdir -p /lampac/conf /lampac/database /lampac/cache /lampac/plugins/override \
 && chown -R lampac:lampac /lampac/conf /lampac/database /lampac/cache /lampac/plugins

ENV HOME_YTDLP=/lampac/yt/yt-dlp

USER lampac
ENTRYPOINT ["/usr/local/bin/home-entrypoint.sh"]
