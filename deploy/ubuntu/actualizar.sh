#!/usr/bin/env bash
# Instala o actualiza Central con el código de esta carpeta. Si la versión nueva no responde, regresa a la anterior.
set -euo pipefail

cd "$(dirname "$0")"
[ -f .env ] || { echo "Falta .env: copie .env.ejemplo y ponga la dirección" >&2; exit 1; }
anterior="$(sed -n 's/^ACUSA_VERSION=//p' .env)"
nueva="${1:-$(git rev-parse --short HEAD)}"

poner_version() { sed -i '/^ACUSA_VERSION=/d' .env; echo "ACUSA_VERSION=$1" >> .env; }
responde() {
  for _ in $(seq 1 30); do
    if docker compose exec -T caddy wget -q -O /dev/null http://central:8080/health < /dev/null 2> /dev/null; then return 0; fi
    sleep 2
  done
  return 1
}

if [ -n "$anterior" ] && [ -x /usr/local/sbin/acusa-respaldar ]; then /usr/local/sbin/acusa-respaldar; fi
poner_version "$nueva"
if docker image inspect "acusa-central:$nueva" > /dev/null 2>&1; then echo "La versión $nueva ya está construida"; else docker compose build central; fi
docker compose up -d

quitar_versiones_viejas() {
  # Si se repite la misma versión no se sabe cuál es la anterior: no se quita ninguna.
  if [ -z "$anterior" ] || [ "$anterior" = "$nueva" ]; then return 0; fi
  docker images acusa-central --format '{{.Tag}}' | while read -r version; do
    if [ "$version" != "$nueva" ] && [ "$version" != "$anterior" ]; then docker rmi "acusa-central:$version" > /dev/null; fi
  done
  docker builder prune -f --filter until=168h > /dev/null
}

if responde; then
  quitar_versiones_viejas || echo "No se pudieron quitar las versiones viejas" >&2
  echo "Acusa Central $nueva en línea"
  exit 0
fi

docker compose logs --tail 20 central >&2
if [ -n "$anterior" ] && [ "$anterior" != "$nueva" ]; then
  poner_version "$anterior"
  docker compose up -d
  if responde; then echo "La versión $nueva no respondió: se regresó a $anterior" >&2; else echo "Tampoco respondió la versión $anterior" >&2; fi
fi
exit 1
