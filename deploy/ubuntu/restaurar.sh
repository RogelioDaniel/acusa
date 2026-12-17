#!/usr/bin/env bash
# Regresa la base de Central a un respaldo. La base actual no se borra: queda junto a la nueva con la fecha en el nombre.
#   sudo bash restaurar.sh /srv/acusa/respaldos/central-AAAAMMDD-HHMMSS.db.gz
set -euo pipefail

respaldo="${1:?Indique el archivo de respaldo}"
carpeta="${ACUSA_CARPETA:-/srv/acusa}"
base="$carpeta/datos/orquestador.db"
[ -s "$respaldo" ] || { echo "No existe $respaldo" >&2; exit 1; }

nueva="$(mktemp "$carpeta/datos/restaurando-XXXXXX")"
gunzip -c "$respaldo" > "$nueva"
[ "$(sqlite3 "$nueva" 'PRAGMA integrity_check')" = "ok" ] || { rm -f "$nueva"; echo "El respaldo está dañado; no se cambió nada" >&2; exit 1; }

cd "$(dirname "$0")"
docker compose stop central
marca="$(date +%Y%m%d-%H%M%S)"
for sufijo in '' -wal -shm; do
  if [ -e "$base$sufijo" ]; then mv "$base$sufijo" "$carpeta/datos/anterior-$marca.db$sufijo"; fi
done
mv "$nueva" "$base"
chmod 644 "$base"
docker compose start central
echo "Restaurado $respaldo. La base anterior quedó en $carpeta/datos/anterior-$marca.db"
