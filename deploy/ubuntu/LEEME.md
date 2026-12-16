# Acusa Central en un servidor Ubuntu

Central y Caddy (HTTPS) con Docker. Probado en Ubuntu 24.04 y 26.04. El worker no va aquí: sigue en el servidor Windows de CONTPAQi Comercial.

| Dónde | Qué |
|---|---|
| `/opt/acusa` | Código y guiones de instalación |
| `/srv/acusa/central.env` | Secretos y primer arranque; solo lo lee root |
| `/srv/acusa/datos` | Base de datos |
| `/srv/acusa/respaldos` | Los últimos 7 respaldos |

Antes de empezar: el registro DNS ya apunta a la IP del servidor, y los puertos 80 y 443 llegan desde internet. Sin eso no sale el certificado HTTPS.

En los comandos, cambiar `USUARIO`, `IP` y `acusa.ejemplo.mx` por los reales.

## 1. Entrar al servidor

En PowerShell, en la computadora que tiene la llave:

```powershell
ssh -i $env:USERPROFILE\.ssh\acusa_central USUARIO@IP
```

## 2. Copiar el código

No hace falta dejar una cuenta de GitHub en el servidor. En PowerShell, dentro de la carpeta del repositorio:

```powershell
git bundle create "$env:TEMP\acusa.bundle" main
```

```powershell
scp -i $env:USERPROFILE\.ssh\acusa_central "$env:TEMP\acusa.bundle" USUARIO@IP:acusa.bundle
```

En el servidor:

```bash
sudo git clone -b main ~/acusa.bundle /opt/acusa
```

Si dice que no existe `git`: `sudo apt-get update && sudo apt-get install -y git`.

## 3. Preparar el servidor

Instala Docker, crea las carpetas y programa el respaldo diario. Descarga unos 140 MB: tarda de medio minuto a varios minutos, según el
servidor de Ubuntu que toque. Se puede repetir si se corta.

```bash
cd /opt/acusa/deploy/ubuntu && sudo bash preparar-servidor.sh
```

Con `--cortafuegos` deja abiertos solo los puertos 22, 80 y 443. No usarlo si SSH entra por otro puerto.

## 4. Llenar la configuración

La dirección:

```bash
echo "ACUSA_DIRECCION=acusa.ejemplo.mx" | sudo tee .env
```

Si todavía no hay registro DNS, se puede usar la IP. El certificado sale a nombre de la IP:

```bash
printf 'ACUSA_DIRECCION=IP\nACUSA_CADDYFILE=Caddyfile.ip\n' | sudo tee .env
```

Los secretos. Cada renglón del archivo explica qué lleva; las llaves `ak_` y `wk_` se copian de Render para no cambiar nada en el sistema
de facturación ni en el worker:

```bash
sudo nano /srv/acusa/central.env
```

`Orquestador__EmpresasIniciales` lleva las empresas con su número actual. Se ven en Render con `GET /api/empresas/listar`.
El primer arranque crea la base con estos datos; después, cambiar las empresas, las llaves o las cuentas en el archivo ya no tiene efecto.

## 5. Instalar

```bash
sudo bash actualizar.sh
```

Debe terminar con `Acusa Central … en línea`. Comprobar desde otra computadora:

| Comprobación | Resultado esperado |
|---|---|
| `https://acusa.ejemplo.mx/health` | `"status":"ok"` |
| `https://acusa.ejemplo.mx/` | El portal, con candado |
| `https://acusa.ejemplo.mx/admin/clientes` | 403 |

## 6. Conectar el worker

En el servidor de CONTPAQi, un administrador abre Acusa Worker y cambia la dirección de Central. La llave no cambia.

## Actualizar

Crear y copiar otra vez `acusa.bundle` (paso 2). En el servidor:

```bash
sudo git -C /opt/acusa pull --ff-only && sudo bash /opt/acusa/deploy/ubuntu/actualizar.sh
```

Antes de actualizar hace un respaldo. Si la versión nueva no responde, regresa sola a la anterior.

## Regresar a la versión anterior

`sudo docker images acusa-central` muestra las dos versiones que se conservan. Con la anterior:

```bash
sudo bash /opt/acusa/deploy/ubuntu/actualizar.sh VERSION
```

## Respaldos

Se hacen solos cada día a las 09:20 UTC. Uno en el momento:

```bash
sudo acusa-respaldar
```

Copia fuera del servidor, en PowerShell:

```powershell
scp -i $env:USERPROFILE\.ssh\acusa_central "USUARIO@IP:/srv/acusa/respaldos/*.gz" "$env:USERPROFILE\Documents"
```

Restaurar. La base que estaba en uso no se borra; queda en `/srv/acusa/datos` con el nombre `anterior-…`:

```bash
sudo bash /opt/acusa/deploy/ubuntu/restaurar.sh /srv/acusa/respaldos/ARCHIVO.db.gz
```

## Si algo falla

| Qué pasa | Qué revisar |
|---|---|
| Central no responde | `sudo docker logs --tail 50 acusa-central-1` |
| El navegador marca el certificado como inválido | `sudo docker logs --tail 50 acusa-caddy-1`. Casi siempre es el DNS o el puerto 80 cerrado |
| No se hizo el respaldo | `sudo journalctl -u acusa-respaldo.service -n 20` |
| Disco lleno | `df -h /` y `sudo du -sh /srv/acusa/*`. El respaldo avisa en la bitácora desde 80 % |
