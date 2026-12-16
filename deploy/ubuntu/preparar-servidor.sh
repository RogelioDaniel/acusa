#!/usr/bin/env bash
# Deja listo un Ubuntu recién instalado: Docker, carpetas, respaldo diario y actualizaciones de seguridad. Se puede repetir.
#   sudo bash preparar-servidor.sh                prepara el servidor
#   sudo bash preparar-servidor.sh --cortafuegos  además deja abiertos solo 22, 80 y 443
set -euo pipefail

[ "$(id -u)" -eq 0 ] || { echo "Ejecute con sudo" >&2; exit 1; }
cd "$(dirname "$0")"
carpeta="${ACUSA_CARPETA:-/srv/acusa}"

export DEBIAN_FRONTEND=noninteractive
# Con un espejo de Ubuntu lento o caído, reintenta en lugar de quedarse esperando.
reintentos=(-o Acquire::Retries=5 -o Acquire::http::Timeout=30)
apt-get "${reintentos[@]}" update -q
apt-get "${reintentos[@]}" install -y -q docker.io docker-compose-v2 docker-buildx sqlite3 git curl openssl unattended-upgrades
systemctl enable --now docker

# Solo los administradores del servidor (grupo sudo) pueden copiar los respaldos; los datos y los secretos son de root.
install -d -m 751 "$carpeta"
install -d -m 700 "$carpeta/datos" "$carpeta/caddy"
install -d -m 750 -g sudo "$carpeta/respaldos"
if [ ! -f "$carpeta/central.env" ]; then install -m 600 central.env.ejemplo "$carpeta/central.env"; fi
if [ ! -f .env ]; then cp .env.ejemplo .env; fi

install -m 755 respaldar.sh /usr/local/sbin/acusa-respaldar
cat > /etc/systemd/system/acusa-respaldo.service <<FIN
[Unit]
Description=Respaldo de Acusa Central

[Service]
Type=oneshot
Environment=ACUSA_CARPETA=$carpeta
ExecStart=/usr/local/sbin/acusa-respaldar
FIN
cat > /etc/systemd/system/acusa-respaldo.timer <<'FIN'
[Unit]
Description=Respaldo diario de Acusa Central

[Timer]
OnCalendar=*-*-* 09:20:00 UTC
Persistent=true

[Install]
WantedBy=timers.target
FIN
systemctl daemon-reload
systemctl enable --now acusa-respaldo.timer

if [ "${1:-}" = "--cortafuegos" ]; then
  apt-get "${reintentos[@]}" install -y -q ufw
  ufw allow 22/tcp
  ufw allow 80/tcp
  ufw allow 443/tcp
  ufw --force enable
fi

echo "Servidor listo. Siga con: llenar $carpeta/central.env y .env, y ejecutar: sudo bash actualizar.sh"
