# Acusa Central en la nube

Central (API, cola, portal y `/api-docs`) puede vivir en cualquier proveedor que corra contenedores y ponga HTTPS. El worker NO se mueve:
sigue en el servidor Windows de Comercial y llama hacia Central (saliente), así que no se abre ningún puerto en ese servidor.

## Qué se necesita del proveedor
- Contenedor Linux construido con `deploy/nube/Dockerfile` (contexto: la raíz del repositorio).
- Un volumen persistente montado en `/datos` (ahí vive la base SQLite; sin volumen se pierde al reiniciar).
- HTTPS delante del contenedor (lo ponen casi todos los proveedores). Puerto interno: 8080.
- **Una sola instancia**: la cola usa SQLite, no admite varias réplicas.

## Variables de entorno (secretas, no van en el repositorio)
| Variable | Qué es |
|---|---|
| `Orquestador__SecretoJwt` | Cadena larga y aleatoria (48 caracteres o más) para firmar los tokens |
| `Orquestador__ClaveAdmin` | Clave de administración |
| `Orquestador__CorreoInicial`, `Orquestador__NombreInicial`, `Orquestador__ClaveInicial` | Primera cuenta del portal (solo se aplica si no hay usuarios) |

Ya vienen puestas en la imagen: `Urls`, `Orquestador__BaseDatos=/datos/orquestador.db` y `Orquestador__ProxyInverso=true`.

## Después del primer arranque
1. Abrir `https://<dirección>/` e iniciar sesión; cambiar la contraseña inicial.
2. En el portal: dar de alta la empresa (`dbName`), crear una llave **api** para el sistema de Alain y una llave **worker** para el servidor.
3. En el servidor Windows, apuntar el worker a la dirección de la nube (`Orquestador__Url`, o en el asistente de Worker Desktop) con la llave worker.
4. Probar en `https://<dirección>/api-docs`.

## PAC de pruebas (opcional)
Con una empresa de pruebas, Comercial timbra en modo demo: el UUID empieza con `00000000-` y el CFDI no llega a ningún PAC. Para ver
los mismos documentos timbrados y cancelados en un portal, Central puede repetir cada timbrado y cada cancelación en el sandbox de
Facturama (gratis, sin validez fiscal).

1. Crear la cuenta de sandbox en https://dev.facturama.mx y revisar que el emisor sea `EKU9003173C9` (ESCUELA KEMPER URGATE). En el
   sandbox solo se cancelan los CFDI de ese RFC.
2. Poner las variables en el proveedor:

| Variable | Qué es |
|---|---|
| `Orquestador__PacPruebasUsuario` | Usuario de la cuenta de sandbox |
| `Orquestador__PacPruebasClave` | Contraseña de la cuenta de sandbox |
| `Orquestador__PacPruebasEmpresas` | Empresas de Comercial que se repiten en el sandbox, separadas por coma (por ejemplo `adHERRERIA__ELECTRICO`) |
| `Orquestador__PacPruebasUrl` | Opcional. Por omisión `https://apisandbox.facturama.mx` |

Qué hace Central en esas empresas:
- `POST /api/documentos/{id}/timbrar`: después de timbrar en Comercial, toma el XML, lo manda a `POST /3/cfdis` del sandbox y agrega a
  la respuesta `pacPruebas` con `estado` (`timbrada` o `error`), `id` y `uuid` del sandbox, `detalle` y la dirección del portal.
- `POST /api/documentos/{id}/cancelar`: después de cancelar en Comercial, cancela en el sandbox con el mismo motivo
  (`DELETE /cfdi/{id}?type=issued&motive=…`). Con el motivo 01 manda el UUID del sustituto que tiene el sandbox.
- Notas de crédito, sustituciones y pagos se relacionan con el UUID que el sandbox le dio a la factura original, así que la factura
  se timbra primero.
- El emisor en el sandbox es el de la cuenta (`EKU9003173C9`), no el de Comercial; el receptor, los conceptos, los impuestos, las
  relaciones y el complemento de pago salen del XML de Comercial.
- Si el sandbox rechaza el CFDI, el timbrado en Comercial no cambia: la respuesta trae `pacPruebas.estado = "error"` y el motivo.
- El timbrado y la cancelación por lote (`/api/documentos/timbrar` y `/cancelar`) no se repiten en el sandbox.

## Seguridad
- La contraseña del certificado (CSD) nunca llega a Central: vive solo en el proceso del worker.
- Las rutas de administración solo responden desde el propio servidor de Central, nunca por internet.
- Las llaves se guardan con hash; se muestran una sola vez al crearlas.
