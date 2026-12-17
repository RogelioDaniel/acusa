# Changelog

## Worker 1.5.2

- Actualizar las unidades de un movimiento asigna también CUNIDADESCAPTURADAS: con solo CUNIDADES, Comercial respondía 0 y
  conservaba las unidades anteriores (prueba en vivo del 17 de diciembre). Después de guardar se compara lo guardado con lo
  pedido; si Comercial no aplicó algún campo, la API responde error en lugar de 200.

## Worker 1.5.1

- Al cancelar un CFDI timbrado, el worker entrega a Comercial la contraseña del certificado de la empresa con `fCancelaDoctoInfo`
  antes de `fCancelaDocumentoConMotivo`. Con un certificado real, Comercial firma la cancelación con el CSD y sin la contraseña
  responde 130229; el mensaje ahora dice dónde guardarla.

## Worker 1.5.0 y Central · edición de facturas sin timbrar

- `GET /api/documentos/{id}/movimientos/consultar` devuelve los movimientos de la factura con sus importes; cada uno trae su
  `movimientoId` y el `productoId` de Acusa.
- `POST /api/documentos/{id}/movimientos/agregar` agrega un movimiento con el mismo formato y las mismas validaciones que en
  `documentos/crear`: sin `precio` se usa el precio actual del producto; los porcentajes de IVA, retención de IVA e IEPS van de 0 a
  100.
- `PATCH /api/documentos/{id}/movimientos/{movimientoId}/actualizar` cambia unidades, precio, porcentajes u observaciones. El
  producto no se cambia: se elimina el movimiento y se agrega otro.
- `DELETE /api/documentos/{id}/movimientos/{movimientoId}/eliminar` quita un movimiento.
- `PATCH /api/documentos/{id}/actualizar` cambia referencia, fecha, forma y método de pago u observaciones, con las mismas claves
  del SAT que al crear.
- `DELETE /api/documentos/{id}/eliminar` borra la factura de CONTPAQi Comercial y su `id` deja de existir en Acusa.
- Todas responden con la factura y sus totales recalculados. Una factura timbrada o cancelada no se modifica ni se elimina:
  responden 422. Una timbrada se cancela con `POST /api/documentos/{id}/cancelar`.
- El worker usa `fAltaMovimiento`, `fEditarMovimiento`, `fBorraMovimiento`, `fEditarDocumento` y `fBorraDocumento`, y recorre los
  movimientos con `fSetFiltroMovimiento`. Un worker anterior a 1.5.0 responde que no implementa la operación (422).
- `productos/crear` y `productos/{id}/actualizar` rechazan con 422 una `claveSat` que no tenga 8 dígitos o que no esté vigente
  en el catálogo c_ClaveProdServ del SAT (catCFDI del 4 de diciembre de 2026, incrustado en Central).
- Al terminar una tarea, el worker vuelve a preguntar por la misma empresa antes de revisar las demás (hasta 20 seguidas). Con
  17 empresas, la vuelta completa dejaba unos 3 s sin trabajo entre dos tareas de la misma cola.

## Worker 1.4.9

- Las observaciones del movimiento se guardan con un espacio al inicio, porque Comercial las pega al nombre del producto en la
  descripción del XML sin separarlas.

## Worker 1.4.8 y Central · observaciones del movimiento

- Cada movimiento de `POST /api/empresas/{empresaId}/documentos/crear` acepta `observaciones` (hasta 900 caracteres), que se guardan en
  las observaciones del movimiento de CONTPAQi Comercial (`COBSERVAMOV`).
- El XML de la factura toma la descripción del concepto del nombre del producto, no de su descripción. Comercial agrega las observaciones
  a esa descripción cuando el concepto del documento tiene «Observaciones» en Escritura y «Observaciones en el XML» en Incluir
  (Configuración › Conceptos › pestaña 3. Movimiento).
- Un worker anterior a 1.4.8 ignora el campo.

## Worker 1.4.7

- El listado de clientes y productos salta el registro «(Ninguno)» que CONTPAQi Comercial guarda con id 0 en cada catálogo.
  Con 1.4.6 el recorrido se detenía en ese registro y los dos listados llegaban vacíos.

## Worker 1.4.6 y Central · listado de clientes y productos

- `GET /api/empresas/{empresaId}/clientes/listar` y `GET /api/empresas/{empresaId}/productos/listar` devuelven el catálogo completo
  de la empresa por páginas (`pagina` desde 1, `porPagina` de 1 a 500, 100 por omisión), con `total` y `totalPaginas`.
- Cada elemento trae el mismo `id` que devuelve buscar, así que sirve directo para consultar, actualizar o facturar.
- Clientes: tipo cliente y cliente-proveedor; los proveedores no se incluyen. Productos: productos, paquetes y servicios.
- El worker recorre el catálogo con `fPosPrimerCteProv`/`fPosSiguienteCteProv` y `fPosPrimerProducto`/`fPosSiguienteProducto`,
  sin escribir cada lectura en la bitácora. Un worker anterior a 1.4.6 responde que no implementa la operación.

## Central · instalación en Ubuntu

- `deploy/ubuntu`: instalación con Docker y HTTPS, respaldo diario, restauración y regreso a la versión anterior. Ver `deploy/ubuntu/LEEME.md`.
- `Orquestador__EmpresasIniciales` acepta el número de cada empresa (`31:adEMPRESA`) y `Orquestador__PrimerId` indica dónde empiezan los ids
  nuevos. Al cambiar de servidor, las empresas conservan su número.
- `Orquestador__DiasConArchivos` quita de Central el contenido de los XML y PDF después de esos días. Con 0, el valor por omisión, los conserva.

## Worker 1.4.5

- Si la empresa redondea las cantidades o los precios y eso cambia el subtotal, crear el documento responde `422` antes de crearlo.
  Antes el documento ya quedaba en Comercial, sin timbrar.
- Cancelar una factura que nunca se timbró responde `422` y lo explica: CONTPAQi Comercial solo cancela facturas timbradas; las demás se
  eliminan desde Comercial.

## Worker 1.4.4

- `ivaPorcentaje: 0` factura con tasa 0. Antes el cero no se enviaba y CONTPAQi Comercial aplicaba su 16 %.
- Si el concepto tiene el IEPS o la retención de IVA «Sin uso», crear el documento responde `422` y dice cuál activar. Antes se creaba
  sin ese impuesto y sin avisar.
- Si el subtotal o los impuestos que calculó Comercial no son los pedidos, responde `422` con los dos importes.
- Acusa Worker ya no muestra «Abrir panel del worker» ni «Código del panel»: ese panel no funciona cuando el worker corre como servicio.

## Worker 1.4.3

- Contraseña del certificado (CSD) por empresa. En Acusa Worker se elige la empresa, se escribe la contraseña y se guarda cifrada en
  `C:\ProgramData\Acusa\worker-csd-{empresa}.dat`. Se usa desde el siguiente timbrado, sin reiniciar el servicio.
- La contraseña que ya estaba guardada (`worker-csd.dat`) queda como general: se usa en las empresas que no tienen una propia.
- Si CONTPAQi no valida el certificado (160401) o falta la contraseña, el error dice de qué empresa es la contraseña por revisar.

## Worker 1.3.0

- Acusa Worker no se abre dos veces en el mismo servidor: la segunda vez muestra la ventana que ya estaba abierta y avisa.
- El instalador espera a que el servicio y la app terminen antes de reemplazar los archivos y reintenta la copia si siguen ocupados.
  Si la instalación falla, regresa a la versión anterior y vuelve a iniciar el servicio. Si la app estaba abierta, la vuelve a abrir.
- La app reporta la versión 1.3.0 (antes se quedaba en 1.2.0 aunque se actualizara).
- Central responde `400` (no `500`) a un cuerpo que no es UTF-8 válido o que no es un objeto JSON.
- La espera de 30 s es de toda la petición, no de cada paso. Si el paso previo de una factura no alcanza a responder, la factura
  se encola igual y se devuelve su tarea.
- Crear cliente guarda el régimen fiscal y el uso de CFDI que se envían. Las respuestas de cliente ya no traen `email`.

## Sin publicar

- PAC de pruebas: en las empresas de `Orquestador__PacPruebasEmpresas`, Central repite en el sandbox de Facturama cada timbrado y
  cancelación por `id` (facturas, notas de crédito, sustituciones y pagos) y lo informa en `pacPruebas`. Ver `deploy/nube/LEEME.md`.

- Errores con un solo campo de texto: `{ codigo, detalles, idCorrelacion }`. Se quita `mensaje`; su texto va en `detalles`.
- El máximo de documentos por lote se configura en el portal (Configuración); 500 por omisión.
- El límite de crédito del cliente se guarda siempre en 0; `limiteCredito` deja de aceptarse.
- Un movimiento sin `precio` usa el precio del producto en CONTPAQi Comercial.
- Swagger con un ejemplo de respuesta en cada ruta.

- La empresa también va por `id`: `GET /api/empresas/listar` devuelve `[{ id, nombre }]` y las rutas son `/api/empresas/{empresaId}/…`.
  El nombre de la empresa en la ruta responde `404`.

- API REST con identificadores de Acusa: los clientes, productos y documentos se crean dentro de la empresa y se consultan, actualizan,
  timbran y cancelan con su `id` (`/api/clientes/{id}`, `/api/productos/{id}`, `/api/documentos/{id}`), sin repetir la empresa. Búsqueda
  por código (o concepto, serie y folio) para registros que ya existían.
- Rutas con la acción: `/timbrar` y `/cancelar` en lugar de `/timbrado` y `/cancelacion`.
- Timbrado y cancelación de varios documentos asíncronos: responden `202` de inmediato con una tarea por documento; máximo configurable
  (500 por omisión) en lugar de 25. Nueva consulta `GET /api/sdk/tasks/pendientes`.
- Espera máxima de 30 segundos, configurable y reducible con `?esperar=N`.
- Cliente sin correo; código postal y país obligatorios. Direcciones con `tipo` numérico (0 fiscal, 1 envío), consulta de todas las
  direcciones del cliente, alta que responde `409` si ya existe y actualización aparte que conserva los campos que no se envían.

- Formato único de error en toda la API: `{ "codigo", "mensaje", "detalles": [ … ], "idCorrelacion" }`, con códigos estables
  (`validacion`, `no_autorizado`, `no_encontrado`, `error_sdk`, `error_interno`, …) y estados HTTP consistentes. Una excepción no
  controlada responde `500` con el mismo formato.
- Los errores del SDK de CONTPAQi se traducen a un mensaje que explica qué corregir; el texto original del SDK queda en `detalles` y el
  código en `codigoSdk`.
- Cada respuesta incluye `X-Correlation-Id` (se conserva el que envía quien llama). Central escribe logs JSON, una línea por evento, con
  el identificador de correlación; el worker escribe `worker-AAAAMMDD.log` en JSON.
- Los logs ocultan llaves de API y de worker, tokens, contraseñas y datos del certificado; no registran cabeceras, cuerpos ni query strings.
- El worker opera en todas las empresas que el cliente elige en su configuración. Ya no se exige el prefijo `PRUEBA` en códigos, razón
  social, nombres ni referencias, y desaparecen `EmpresasEscritura`, `EmpresasReales`, `ClientesPermitidos` y la casilla «Producción»
  del asistente. Escritura, documentos y timbrado siguen siendo interruptores de la configuración, encendidos por omisión.
- Central registra para el cliente la empresa que su worker consulta por primera vez; solo rechaza nombres mal formados.
- Si Central rechaza una empresa, el worker la salta y sigue con las demás (antes detenía la ronda completa y esperaba 60 s).
- La referencia del documento es opcional.
- Actualización automática del worker (1.2.0). `deploy/instalador/publicar-actualizacion.ps1` empaqueta y firma la versión con la
  llave privada de quien publica (RSA-PSS, SHA-256) y la sube a Central (`POST /api/admin/worker/versiones`, clave de administración).
  Central verifica la firma y solo la distribuye (`GET /api/worker/actualizacion`, `…/{version}/paquete`). Cada 30 minutos, sin
  tareas en curso y fuera de los minutos 00 a 14, el worker descarga la versión más nueva, verifica firma, tamaño y SHA-256, respalda la
  instalada y la instala conservando la configuración. Si la nueva no abre CONTPAQi, regresa a la anterior y no vuelve a intentar esa versión.
- El instalador avisa al terminar: versión anterior y nueva, configuración conservada, estado del servicio y de la conexión a CONTPAQi.
- Corregido: el servicio iniciaba con el diálogo de CONTPAQi en lugar de usuario y contraseña (1.1.0); `instalar.ps1` tenía la marca
  BOM repetida y PowerShell no reconocía sus parámetros (1.1.1).

## 1.1.0 (2026-11-13)

- API REST por recursos bajo `/api/empresas/{empresa}`: clientes (con direcciones), productos, documentos, timbrado individual y por
  lote, XML, PDF y cancelación. Cada petición espera al worker hasta 60 segundos y admite `Idempotency-Key`.
- El timbrado devuelve el UUID y el XML en texto plano. Al crear un documento son obligatorios `usoCfdi` y `regimenFiscal`, y cada
  movimiento admite IVA, retención de IVA e IEPS.
- Los impuestos del movimiento se escriben con la secuencia del SDK (`fEditarMovimiento`, `fSetDatoMovimiento`, `fGuardaMovimiento`) y
  los nombres reales de campo (`CPORCENTAJERETENCION2` (la que usa Montek para la retención de IVA)); antes Comercial los ignoraba y aplicaba los valores por omisión.
- Documentación OpenAPI en `/api-docs` con ejemplos de cuerpo y modo claro y oscuro. El portal incluye una consola para lanzar
  peticiones, secciones de prueba y un importador de colecciones de Postman.
- Cada tarea del portal muestra la petición REST que la originó.
- Central siembra llaves, empresas y usuarios iniciales desde variables de entorno (varias llaves separadas por coma), para hosting sin
  disco.
- El worker es un servicio de Windows: arranca con el servidor, se reinicia si falla y admite una sola instancia por servidor. La
  configuración y los secretos cifrados viven en `C:\ProgramData\Acusa`; solo el propietario o un administrador pueden cambiarlos.
- Instalador `AcusaWorker-Setup.exe` que registra el servicio, y asistente de configuración de siete pasos.

## 1.0.0

- Primera versión de Acusa: Acusa Central (portal y API), Acusa Worker (con panel web), Acusa Worker Desktop y Acusa Programador.
- API de integración reducida a lo necesario para un timbrado sencillo: `cliente.crear`, `cliente.leer`, `producto.crear`,
  `producto.leer`, `documento.crear`, `documento.emitir`, `documento.obtener-archivo` y `documento.cancelar`.
  El orquestador rechaza con 400 cualquier otra operación.
- Portal con Panel, Workers, Tareas, Llaves de API, Desarrolladores y Configuración (cuenta y empresas).
- Interfaz web sencilla con una sola hoja de estilos compartida por el portal, el panel del worker y el Programador.
- El worker conserva el cambio entre empresas, el desbloqueo del documento y las guardas de escritura (solo PRUEBA).
- `deploy\demo-servidor.ps1` para levantar la demo en el servidor, con las carpetas `orquestador\`, `worker\`, `programador\` y `desktop\`.
