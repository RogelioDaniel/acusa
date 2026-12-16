#!/usr/bin/env bash
# Respalda la base de Central sin detenerla y conserva los últimos respaldos. Lo ejecuta cada día acusa-respaldo.timer.
set -euo pipefail

carpeta="${ACUSA_CARPETA:-/srv/acusa}"
conservar="${ACUSA_RESPALDOS:-7}"
base="$carpeta/datos/orquestador.db"
destino="$carpeta/respaldos"
archivo="$destino/central-$(date +%Y%m%d-%H%M%S).db"

[ -s "$base" ] || { echo "No existe la base $base" >&2; exit 1; }
install -d -m 750 -g sudo "$destino"
umask 027

sqlite3 -cmd '.timeout 30000' "$base" "VACUUM INTO '$archivo'"
[ "$(sqlite3 "$archivo" 'PRAGMA integrity_check')" = "ok" ] || { rm -f "$archivo"; echo "El respaldo salió dañado y se descartó" >&2; exit 1; }
gzip "$archivo"
chgrp sudo "$archivo.gz"

ls -1t "$destino"/central-*.db.gz | tail -n "+$((conservar + 1))" | xargs -r rm -f
echo "Respaldo listo: $archivo.gz ($(du -h "$archivo.gz" | cut -f1))"

uso="$(df --output=pcent "$carpeta" | tail -1 | tr -dc '0-9')"
if [ "$uso" -ge 80 ]; then
  echo "AVISO: el disco está al $uso %" >&2
  logger -p user.warning -t acusa "El disco está al $uso %"
fi
