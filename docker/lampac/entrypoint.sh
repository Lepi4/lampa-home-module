#!/bin/sh
# Первый запуск: создаёт недостающие файлы конфигурации в томе /lampac/conf, дальше их правит администратор.
# Существующие файлы НЕ перезаписываются (обновление образа не затирает ваши настройки).
set -eu
CONF=/lampac/conf
mkdir -p "$CONF" /lampac/database /lampac/cache /lampac/plugins/override

# 1. пароль администратора Lampac (/lampac/passwd) — из переменной LAMPAC_ROOT_PASSWORD или случайный
if [ ! -s "$CONF/passwd" ]; then
  if [ -n "${LAMPAC_ROOT_PASSWORD:-}" ]; then
    printf '%s' "$LAMPAC_ROOT_PASSWORD" > "$CONF/passwd"
  else
    head -c 24 /dev/urandom | od -An -tx1 | tr -d ' \n' > "$CONF/passwd"
    echo "[home] LAMPAC_ROOT_PASSWORD не задан: создан случайный пароль в томе conf (файл passwd)" >&2
  fi
  chmod 600 "$CONF/passwd" || true
fi

# 2. init.conf из шаблона. Прокси подставляются один раз при создании файла (дальше правьте init.conf, см. docs/PROXY.md):
#    TMDB_PROXY          — прокси для постеров и данных TMDB (tmdb.proxyapi / tmdb.proxyimg)
#    LAMPAC_GLOBAL_PROXY — именованный общий прокси "main" (globalproxy); модулям подключается ключом "globalnameproxy": "main"
if [ ! -s "$CONF/init.conf" ]; then
  tmdb_proxy="${TMDB_PROXY:-}"
  if [ -n "$tmdb_proxy" ]; then use=true; else use=false; tmdb_proxy="socks5://user:pass@proxy.example:1080"; fi
  if [ -n "${LAMPAC_GLOBAL_PROXY:-}" ]; then
    glob="[ { \"name\": \"main\", \"list\": [ \"${LAMPAC_GLOBAL_PROXY}\" ] } ]"
  else
    glob="[]"
  fi
  sed -e "s#__TMDB_PROXY__#${tmdb_proxy}#g"       -e "s#\"useproxy\": false#\"useproxy\": ${use}#g"       -e "s#__GLOBALPROXY__#${glob}#"       /opt/home-defaults/init.conf.template > "$CONF/init.conf"
fi

# 3. настройки торрент-клиента, которые Lampa применяет при первом входе (только если задан TorrServer)
if [ -n "${HOME_TORRSERVER:-}" ] && [ ! -s "$CONF/lampainit-invc.js" ]; then
  cat > "$CONF/lampainit-invc.js" <<JS
var lampainit_invc = {};
lampainit_invc.appload = function appload() {};
lampainit_invc.appready = function appready() {
  try {
    var u = location.protocol + '//' + location.host + '/jr';
    if (Lampa.Storage.get('jackett_url', '') !== u) Lampa.Storage.set('jackett_url', u);
  } catch (e) {}
};
lampainit_invc.first_initiale = function firstinitiale() {
  Lampa.Storage.set('torrserver_url', '${HOME_TORRSERVER}');
  Lampa.Storage.set('torrserver_use_link', 'one');
  Lampa.Storage.set('torrserver_auth', 'false');
  Lampa.Storage.set('parser_torrent_type', 'jackett');
  Lampa.Storage.set('jackett_url', location.protocol + '//' + location.host + '/jr');
};
JS
fi

# 4. Lampac ищет эти файлы в своём каталоге: даём ссылки на том
ln -sf "$CONF/passwd" /lampac/passwd
ln -sf "$CONF/init.conf" /lampac/init.conf
[ -s "$CONF/lampainit-invc.js" ] && ln -sf "$CONF/lampainit-invc.js" /lampac/plugins/override/lampainit-invc.js || true

exec /usr/share/dotnet/dotnet Core.dll
