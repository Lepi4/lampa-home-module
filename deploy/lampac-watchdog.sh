#!/bin/bash
# Каждую минуту: отвечает ли Lampac (CT116). 3 неудачи подряд -> перезапуск службы (не чаще раза в 30 минут), запись в журнал,
# уведомление в Telegram, если заданы TG_TOKEN и TG_CHAT в /etc/lampac-watchdog.conf. При смене статуса и раз в 10 минут пишет сводку в
# /opt/lampac/database/ops_host.json (её показывает панель Home).
URL="${LAMPAC_WATCHDOG_URL:?Set the host-side Lampac health URL}"
CT="${LAMPAC_WATCHDOG_CT:?Set the Proxmox container ID}"
S=/var/lib/lampac-watchdog; mkdir -p "$S"
LOG=/var/log/lampac-watchdog.log
[ -f /etc/lampac-watchdog.conf ] && . /etc/lampac-watchdog.conf
log() { echo "$(date '+%F %T') $*" >> "$LOG"; }
notify() { [ -n "$TG_TOKEN" ] && [ -n "$TG_CHAT" ] && curl -s -m 10 "https://api.telegram.org/bot$TG_TOKEN/sendMessage" --data-urlencode "chat_id=$TG_CHAT" --data-urlencode "text=$1" >/dev/null 2>&1 || true; }

# Planned code replacement has its own health checks and rollback journal.
# Do not restart Lampac while the update executor is replacing or recovering it.
if pct exec "$CT" -- sh -c 'test -f /opt/lmpc-service-backups/lampac/transaction.json || test -f /opt/lmpc-service-backups/homemedia/transaction.json || test -f /opt/lmpc-service-backups/parsers/transaction.json'; then
  echo 0 > "$S/fail"
  log "?????????? Lampac: ???????? ?????????"
  exit 0
fi

fail=$(cat "$S/fail" 2>/dev/null || echo 0)
ok=1
if curl -fs -m 8 -o /dev/null "$URL"; then
  if [ "$fail" -ge 3 ]; then log "Lampac снова отвечает"; notify "Lampac снова отвечает"; fi
  echo 0 > "$S/fail"
else
  ok=0
  fail=$((fail+1)); echo "$fail" > "$S/fail"
  log "нет ответа ($fail)"
  if [ "$fail" -eq 3 ]; then
    last=$(cat "$S/last_restart" 2>/dev/null || echo 0); now=$(date +%s)
    if [ $((now-last)) -gt 1800 ]; then
      log "перезапускаю lampac в CT$CT"
      notify "Lampac не отвечает 3 минуты, перезапускаю"
      if pct exec "$CT" -- systemctl restart lampac >> "$LOG" 2>&1; then
        echo "$now" > "$S/last_restart"
        echo "$(date '+%F %T')" >> "$S/restarts"
      else
        log "перезапуск службы не выполнен"
      fi
    else
      log "перезапуск пропущен: был недавно"
      notify "Lampac не отвечает (перезапуск уже был в последние 30 минут)"
    fi
  fi
fi

# Публикуем смену статуса сразу. Время следующей сводки отсчитываем от последней записи.
now=$(date +%s)
read -r saved_at saved_ok < "$S/summary_status" 2>/dev/null || true
[[ "$saved_at" =~ ^[0-9]+$ ]] || saved_at=0
if [ "$saved_ok" != "$ok" ] || [ "$now" -lt "$saved_at" ] || [ $((now-saved_at)) -ge 600 ]; then
  err=$(pct exec $CT -- bash -c 'journalctl -u lampac --since "24 hours ago" --no-pager 2>/dev/null | grep -Ei "error CS|unhandled exception|failed with result" | wc -l' 2>/dev/null | tr -dc '0-9')
  cutoff=$(date -d '24 hours ago' '+%F %T')
  rs=$(awk -v c="$cutoff" '$0 >= c' "$S/restarts" 2>/dev/null | wc -l)
  lr=$(tail -n1 "$S/restarts" 2>/dev/null)
  if printf '{"ts":"%s","ok":%s,"errors_24h":%s,"restarts_24h":%s,"last_restart":"%s"}' "$(date '+%F %T')" "$([ "$ok" = 1 ] && echo true || echo false)" "${err:-0}" "$rs" "$lr" \
    | pct exec "$CT" -- sh -c '
        set -eu
        file=/opt/lampac/database/ops_host.json
        tmp=$(mktemp "${file}.XXXXXX")
        trap "rm -f -- \"$tmp\"" EXIT
        cat > "$tmp"
        chmod 644 "$tmp"
        mv -f -- "$tmp" "$file"
      ' 2>/dev/null; then
    printf '%s %s\n' "$now" "$ok" > "$S/summary_status"
  fi
fi
