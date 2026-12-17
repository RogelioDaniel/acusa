using System.Globalization;
using System.Text;
using Acusa.Sdk.Application;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Integration.Contpaqi.Native;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>
/// Documentos sobre el SDK real. Busca, crea borradores, timbra y cancela; edita y borra facturas sin timbrar y sus movimientos
/// (ver <c>DocumentoGatewayContpaqi.Edicion.cs</c>). El servicio ya validó candados, documento de prueba y motivo: aquí solo se
/// ejecuta.
/// Crear: <c>fAltaDocumento</c>, un <c>fAltaMovimiento</c> por partida y <c>fGuardaDocumento</c>.
/// Timbrar y cancelar: <c>fEmitirDocumento</c>, <c>fCancelaDocumentoConMotivo</c> y <c>fCancelaDocumento</c>.
/// Probado con un PAC y certificado de pruebas.
/// </summary>
public sealed partial class DocumentoGatewayContpaqi(SesionContpaqi sesion, TrazaSdk traza, OpcionesContpaqi? opciones = null) : IDocumentoGateway
{
    private const long LimiteContenido = 3 * 1024 * 1024;
    private const int Sistema = 6;

    // Campo del documento donde Comercial guarda la forma de pago. Verificado en Comercial real (empresa de pruebas, 10-nov-2026).
    // El uso del CFDI NO es un campo del documento: el SDK responde 73 «el nombre del campo es inválido» a CUSOCFDI. Vive en el
    // cliente (cliente.actualizar), de donde lo toma Comercial al timbrar.
    private const string CampoFormaPago = "CMETODOPAG";
    private const string CampoMaximoMovimientos = "CMAXIMOMOVTOS";

    public Task<Documento?> BuscarAsync(string concepto, string serie, long folio, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => Buscar(concepto, serie, folio)));

    public Task<ResultadoCrearDocumento> CrearAsync(NuevoDocumento documento, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => Crear(documento)));

    public Task<Documento?> BuscarPorIdAsync(int id, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => BuscarPorId(id)));

    public Task<ResultadoDocumento> EmitirAsync(Documento documento, string claveCertificado, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => Emitir(documento, claveCertificado)));

    public Task<ResultadoDocumento> CancelarAsync(Documento documento, string? motivo, string? uuidSustituto, string? claveCertificado, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => CancelarDocumento(documento, motivo, uuidSustituto, claveCertificado)));

    public Task<ResultadoArchivos> EntregarArchivosAsync(Documento documento, FormatoArchivo formato, bool incluirContenido, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => Entregar(documento, formato, incluirContenido)));

    /// <summary>
    /// Ejecuta una operación sobre un documento y, al terminar, lo libera con <c>fDesbloqueaDocumento</c>. Sin esto el SDK deja el
    /// último documento bloqueado y Comercial lo muestra «en uso por otro usuario», sin poder imprimirlo ni abrirlo.
    /// </summary>
    private T Liberando<T>(Func<T> operacion)
    {
        try
        {
            return operacion();
        }
        finally
        {
            try
            {
                traza.Llamar("fDesbloqueaDocumento()", SdkNative.fDesbloqueaDocumento);
            }
            catch (Exception)
            {
                // Una versión del SDK sin esta función no debe romper la operación.
            }
        }
    }

    /// <summary>
    /// Pide el XML (formato 0) y/o el PDF (formato 1) con <c>fEntregEnDiscoXML</c>, que los escribe en la carpeta de entrega
    /// del concepto, y luego busca los archivos nuevos en disco. La carpeta exacta depende de
    /// la configuración del concepto, así que se puede fijar con Contpaqi:CarpetaEntrega.
    /// </summary>
    private ResultadoArchivos Entregar(Documento documento, FormatoArchivo formato, bool incluirContenido)
    {
        var serie = documento.Serie ?? string.Empty;
        var desde = DateTime.UtcNow.AddSeconds(-3);
        var archivos = new List<ArchivoEntregado>();
        var avisos = new List<string>();

        var pedidos = new List<(string Tipo, int Codigo)>();
        if (formato is FormatoArchivo.Xml or FormatoArchivo.Ambos)
        {
            pedidos.Add(("xml", 0));
        }

        if (formato is FormatoArchivo.Pdf or FormatoArchivo.Ambos)
        {
            pedidos.Add(("pdf", 1));
        }

        foreach (var (tipo, codigo) in pedidos)
        {
            var r = traza.Llamar(
                $"fEntregEnDiscoXML('{documento.Concepto}','{serie}',{documento.Folio},{codigo},'')",
                () => SdkNative.fEntregEnDiscoXML(documento.Concepto, serie, documento.Folio, codigo, string.Empty));
            if (r != 0)
            {
                return new ResultadoArchivos(
                    TipoResultadoDocumento.ErrorSdk,
                    documento,
                    archivos,
                    $"fEntregEnDiscoXML ({tipo.ToUpperInvariant()}) = {r}: {SdkNative.Mensaje(r)}",
                    r);
            }

            var ruta = BuscarArchivo(tipo, documento.Uuid, desde);
            if (ruta is null)
            {
                avisos.Add($"El SDK entregó el {tipo.ToUpperInvariant()} sin error, pero no lo encontré en disco. Indique en Contpaqi:CarpetaEntrega la carpeta de entrega de archivos del concepto.");
                continue;
            }

            var info = new FileInfo(ruta);
            string? base64 = null;
            if (incluirContenido)
            {
                if (info.Length <= LimiteContenido)
                {
                    base64 = Convert.ToBase64String(File.ReadAllBytes(ruta));
                }
                else
                {
                    avisos.Add($"El {tipo.ToUpperInvariant()} pesa {info.Length / 1024} KB y no se incluye su contenido; tómelo de {ruta}.");
                }
            }

            archivos.Add(new ArchivoEntregado(tipo, ruta, info.Length, base64));
        }

        return new ResultadoArchivos(
            TipoResultadoDocumento.Hecho,
            documento,
            archivos,
            Aviso: avisos.Count == 0 ? null : string.Join(" ", avisos));
    }

    /// <summary>El archivo más reciente del tipo pedido que apareció después de la llamada; prefiere el que lleva el UUID.</summary>
    private string? BuscarArchivo(string tipo, string? uuid, DateTime desde)
    {
        var raices = new List<string>();
        void Agregar(string? carpeta)
        {
            if (!string.IsNullOrWhiteSpace(carpeta) && Directory.Exists(carpeta) && !raices.Contains(carpeta, StringComparer.OrdinalIgnoreCase))
            {
                raices.Add(carpeta);
            }
        }

        // Verificado en Comercial real: el SDK deja los archivos en <empresa>\XML_SDK\<serie><folio>.xml y .pdf.
        Agregar(opciones?.CarpetaEntrega);
        if (!string.IsNullOrWhiteSpace(opciones?.RutaEmpresa))
        {
            Agregar(Path.Combine(opciones.RutaEmpresa, "XML_SDK"));
        }

        Agregar(opciones?.RutaEmpresa);
        Agregar(Path.GetTempPath());
        Agregar(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Agregar(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
        Agregar(Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments));

        var patron = tipo == "pdf" ? "*.pdf" : "*.xml";
        string? mejor = null;
        var mejorFecha = DateTime.MinValue;
        var mejorConUuid = false;
        foreach (var raiz in raices)
        {
            var revisados = 0;
            try
            {
                foreach (var archivo in Directory.EnumerateFiles(raiz, patron, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                {
                    if (++revisados > 20000)
                    {
                        break;
                    }

                    var fecha = File.GetLastWriteTimeUtc(archivo);
                    if (fecha < desde)
                    {
                        continue;
                    }

                    var conUuid = !string.IsNullOrWhiteSpace(uuid) && Path.GetFileName(archivo).Contains(uuid, StringComparison.OrdinalIgnoreCase);
                    if ((conUuid && !mejorConUuid) || (conUuid == mejorConUuid && fecha > mejorFecha))
                    {
                        mejor = archivo;
                        mejorFecha = fecha;
                        mejorConUuid = conUuid;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Una carpeta que no se puede leer no impide revisar las demás.
            }
        }

        return mejor;
    }

    private Documento? BuscarPorId(int id)
    {
        var r = traza.Llamar($"fBuscarIdDocumento({id})", () => SdkNative.fBuscarIdDocumento(id));
        if (r == SdkNative.NoEncontrado)
        {
            return null;
        }

        if (r != 0)
        {
            throw new InvalidOperationException($"fBuscarIdDocumento = {r}: {SdkNative.Mensaje(r)}");
        }

        return Leer();
    }

    /// <summary>
    /// Timbra con <c>fEmitirDocumento</c>. La contraseña del certificado se pasa al SDK pero no se escribe en la traza.
    /// Probado con un PAC y certificado de pruebas.
    /// </summary>
    private ResultadoDocumento Emitir(Documento documento, string clave)
    {
        var serie = documento.Serie ?? string.Empty;
        var r = traza.Llamar(
            $"fEmitirDocumento('{documento.Concepto}','{serie}',{documento.Folio},'***','')",
            () => SdkNative.fEmitirDocumento(documento.Concepto, serie, documento.Folio, clave, string.Empty));
        if (r != 0)
        {
            return ErrorDocumento("fEmitirDocumento", r);
        }

        var despues = Buscar(documento.Concepto, serie, documento.Folio);
        if (despues is null)
        {
            return new ResultadoDocumento(
                TipoResultadoDocumento.ErrorSdk,
                Mensaje: "El SDK timbró sin error, pero no se pudo volver a leer el documento. Revíselo en CONTPAQi antes de reintentar.");
        }

        return string.IsNullOrWhiteSpace(despues.Uuid)
            ? new ResultadoDocumento(
                TipoResultadoDocumento.Hecho,
                despues,
                Aviso: "El SDK no devolvió error, pero el documento no tiene UUID. Revise que el concepto esté configurado para CFDI.")
            : new ResultadoDocumento(TipoResultadoDocumento.Hecho, despues);
    }

    /// <summary>
    /// Con UUID cancela con <c>fCancelaDocumentoConMotivo</c> (el SAT puede pedir la aceptación del receptor); sin UUID,
    /// con <c>fCancelaDocumento</c>. Con un certificado real, Comercial firma la solicitud de cancelación con el CSD: si no
    /// tiene guardada la contraseña responde 130229, así que antes se le da con <c>fCancelaDoctoInfo</c>.
    /// </summary>
    private ResultadoDocumento CancelarDocumento(Documento documento, string? motivo, string? uuidSustituto, string? claveCertificado)
    {
        var serie = documento.Serie ?? string.Empty;
        if (Buscar(documento.Concepto, serie, documento.Folio) is null)
        {
            return new ResultadoDocumento(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {documento.Concepto} {serie} {documento.Folio}.");
        }

        if (motivo is not null && !string.IsNullOrEmpty(claveCertificado))
        {
            var datos = traza.Llamar("fCancelaDoctoInfo(contraseña del certificado)", () => SdkNative.fCancelaDoctoInfo(claveCertificado));
            if (datos != 0)
            {
                return ErrorDocumento("fCancelaDoctoInfo", datos);
            }
        }

        var r = motivo is null
            ? traza.Llamar("fCancelaDocumento()", SdkNative.fCancelaDocumento)
            : traza.Llamar(
                $"fCancelaDocumentoConMotivo('{motivo}','{uuidSustituto}')",
                () => SdkNative.fCancelaDocumentoConMotivo(motivo, uuidSustituto ?? string.Empty));
        if (r == SdkNative.DocumentoSinEmitir)
        {
            return new ResultadoDocumento(
                TipoResultadoDocumento.Invalido,
                documento,
                "La factura no está timbrada y CONTPAQi Comercial solo cancela facturas timbradas. Elimínela desde Comercial.");
        }

        if (r != 0)
        {
            return ErrorDocumento(motivo is null ? "fCancelaDocumento" : "fCancelaDocumentoConMotivo", r);
        }

        var despues = Buscar(documento.Concepto, serie, documento.Folio);
        if (despues is null)
        {
            return new ResultadoDocumento(
                TipoResultadoDocumento.ErrorSdk,
                Mensaje: "El SDK canceló sin error, pero no se pudo volver a leer el documento. Revíselo en CONTPAQi.");
        }

        return despues.Cancelado
            ? new ResultadoDocumento(TipoResultadoDocumento.Hecho, despues)
            : new ResultadoDocumento(
                TipoResultadoDocumento.Hecho,
                despues,
                Aviso: "El SDK aceptó la cancelación, pero el documento aún no figura cancelado. Con un CFDI, el SAT puede pedir la aceptación del receptor.");
    }

    private static ResultadoDocumento ErrorDocumento(string funcion, int codigo) =>
        new(TipoResultadoDocumento.ErrorSdk, Mensaje: $"{funcion} = {codigo}: {SdkNative.Mensaje(codigo)}", CodigoSdk: codigo);

    private Documento? Buscar(string concepto, string serie, long folio)
    {
        var f = folio.ToString(CultureInfo.InvariantCulture);
        var r = traza.Llamar($"fBuscarDocumento('{concepto}','{serie}','{f}')", () => SdkNative.fBuscarDocumento(concepto, serie, f));
        if (r == SdkNative.NoEncontrado)
        {
            return null;
        }

        if (r != 0)
        {
            throw new InvalidOperationException($"fBuscarDocumento = {r}: {SdkNative.Mensaje(r)}");
        }

        return Leer();
    }


    private ResultadoCrearDocumento Crear(NuevoDocumento documento)
    {
        // Validaciones previas: fallar aquí no consume folio.
        var cliente = traza.Llamar($"fBuscaCteProv('{documento.ClienteCodigo}')", () => SdkNative.fBuscaCteProv(documento.ClienteCodigo));
        if (cliente != 0)
        {
            return Invalido($"No existe el cliente {documento.ClienteCodigo}.", cliente);
        }

        Direccion? direccionEnvio = null;
        if (documento.IdDireccionEnvio is { } idDireccionEnvio)
        {
            direccionEnvio = DireccionEnvioDelCliente(documento.ClienteCodigo, idDireccionEnvio);
            if (direccionEnvio is null)
            {
                return new ResultadoCrearDocumento(
                    TipoResultadoCrear.Invalido,
                    Mensaje: $"La dirección de envío {idDireccionEnvio} no es del cliente {documento.ClienteCodigo}.");
            }
        }

        var problemaDeLasPartidas = RevisarProductos(documento.Partidas) ?? RevisarImportesEnElConcepto(documento.Partidas, documento.Concepto);
        if (problemaDeLasPartidas is not null)
        {
            return new ResultadoCrearDocumento(TipoResultadoCrear.Invalido, Mensaje: problemaDeLasPartidas.Mensaje, CodigoSdk: problemaDeLasPartidas.Codigo);
        }

        var maximoMovimientos = MaximoMovimientosDelConcepto();
        if (maximoMovimientos > 0 && documento.Partidas.Count > maximoMovimientos)
        {
            return new ResultadoCrearDocumento(
                TipoResultadoCrear.Invalido,
                Mensaje: $"El concepto {documento.Concepto} admite hasta {maximoMovimientos} movimientos por documento y la factura trae {documento.Partidas.Count}. Divida la factura o aumente el número máximo de movimientos del concepto en CONTPAQi Comercial.");
        }

        var estructura = new TDocumento
        {
            aCodConcepto = documento.Concepto,
            aSerie = documento.Serie ?? string.Empty,
            aFecha = (documento.Fecha?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Now).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
            aCodigoCteProv = documento.ClienteCodigo,
            aFolio = 0,
            aNumMoneda = documento.IdMoneda,
            aTipoCambio = (double)documento.TipoCambio,
            aSistemaOrigen = Sistema,
        };

        var id = 0;
        var e = traza.Llamar(
            $"fAltaDocumento('{documento.Concepto}','{documento.Serie}','{documento.ClienteCodigo}')",
            () => SdkNative.fAltaDocumento(ref id, ref estructura));
        if (e != 0)
        {
            return Error("fAltaDocumento", e);
        }

        try
        {
            // En una empresa real la referencia es opcional: sin ella no se asigna el campo.
            e = string.IsNullOrEmpty(documento.Referencia)
                ? 0
                : traza.Llamar($"fSetDatoDocumento('CREFERENCIA','{documento.Referencia}')", () => SdkNative.fSetDatoDocumento("CREFERENCIA", documento.Referencia));
            if (e != 0)
            {
                return ErrorConDocumentoIncompleto(id, "fSetDatoDocumento(CREFERENCIA)", e);
            }

            if (documento.FormaPago is { } forma)
            {
                e = traza.Llamar($"fSetDatoDocumento('{CampoFormaPago}','{forma}')", () => SdkNative.fSetDatoDocumento(CampoFormaPago, forma));
                if (e != 0)
                {
                    return ErrorConDocumentoIncompleto(id, $"fSetDatoDocumento({CampoFormaPago})", e);
                }
            }

            if (documento.MetodoPago is { } metodoPago)
            {
                var parcialidades = ParcialidadesDe(metodoPago);
                e = traza.Llamar($"fSetDatoDocumento('{CampoParcialidades}','{parcialidades}')", () => SdkNative.fSetDatoDocumento(CampoParcialidades, parcialidades));
                if (e != 0)
                {
                    return ErrorConDocumentoIncompleto(id, $"fSetDatoDocumento({CampoParcialidades})", e);
                }
            }

            var indice = 0;
            foreach (var partida in documento.Partidas)
            {
                indice++;
                var movimiento = new TMovimiento
                {
                    aCodProdSer = partida.ProductoCodigo,
                    aUnidades = (double)partida.Unidades,
                    aPrecio = (double)partida.Precio,
                    aCodAlmacen = partida.Almacen ?? string.Empty,
                };

                var idMovimiento = 0;
                e = traza.Llamar(
                    $"fAltaMovimiento(doc={id},'{partida.ProductoCodigo}',x{partida.Unidades})",
                    () => SdkNative.fAltaMovimiento(id, ref idMovimiento, ref movimiento));
                if (e != 0)
                {
                    return ErrorConDocumentoIncompleto(id, $"fAltaMovimiento(partida {indice})", e);
                }

                var problemaDelMovimiento = AsignarDatosAlMovimiento(partida, $"partida {indice}");
                if (problemaDelMovimiento is not null)
                {
                    return RechazoConDocumentoIncompleto(id, problemaDelMovimiento);
                }
            }

            e = traza.Llamar("fGuardaDocumento()", SdkNative.fGuardaDocumento);
            if (e != 0)
            {
                return ErrorConDocumentoIncompleto(id, "fGuardaDocumento", e);
            }

            if (direccionEnvio is not null)
            {
                var (funcion, codigo) = AsignarDireccionEnvio(id, direccionEnvio);
                if (codigo != 0)
                {
                    return ErrorConDocumentoIncompleto(id, funcion, codigo);
                }
            }

            if (documento.Relacion is { } relacion)
            {
                var problema = Relacionar(id, relacion);
                if (problema is not null)
                {
                    return RechazoConDocumentoIncompleto(id, problema);
                }
            }
        }
        catch
        {
            Cancelar();
            throw;
        }

        var r = traza.Llamar($"fBuscarIdDocumento({id})", () => SdkNative.fBuscarIdDocumento(id));
        if (r != 0)
        {
            return new ResultadoCrearDocumento(
                TipoResultadoCrear.ErrorSdk,
                Mensaje: $"El SDK guardó el documento {id} sin error, pero no se pudo leer: fBuscarIdDocumento = {r}: {SdkNative.Mensaje(r)}",
                CodigoSdk: r);
        }

        var importes = LeerImportes();
        var guardado = Leer();
        var diferencia = DiferenciaConLoPedido(documento, guardado) ?? ImportesDelDocumento.Diferencia(documento.Partidas, importes);
        if (diferencia is not null)
        {
            return RechazoConDocumentoIncompleto(id, new ProblemaSdk(diferencia));
        }

        return new ResultadoCrearDocumento(TipoResultadoCrear.Creado, guardado);
    }

    /// <summary>Que exista el producto de cada partida. Es la primera revisión al crear una factura y al agregarle un movimiento.</summary>
    private ProblemaSdk? RevisarProductos(IReadOnlyList<NuevaPartida> partidas)
    {
        foreach (var partida in partidas)
        {
            var busqueda = traza.Llamar($"fBuscaProducto('{partida.ProductoCodigo}')", () => SdkNative.fBuscaProducto(partida.ProductoCodigo));
            if (busqueda != 0)
            {
                return new ProblemaSdk($"No existe el producto {partida.ProductoCodigo}.", busqueda);
            }
        }

        return null;
    }

    /// <summary>
    /// Que exista el concepto, que use los impuestos que se piden y que los decimales de la empresa no cambien el importe. Deja
    /// posicionado el concepto para leer su máximo de movimientos.
    /// </summary>
    private ProblemaSdk? RevisarImportesEnElConcepto(IReadOnlyList<NuevaPartida> partidas, string concepto)
    {
        var busqueda = traza.Llamar($"fBuscaConceptoDocto('{concepto}')", () => SdkNative.fBuscaConceptoDocto(concepto));
        if (busqueda != 0)
        {
            return new ProblemaSdk($"No existe el concepto {concepto}.", busqueda);
        }

        if (ImpuestosDelMovimiento.SinUsoEnElConcepto(partidas, concepto, DatoDelConcepto) is { } impuestoSinUso)
        {
            return new ProblemaSdk(impuestoSinUso);
        }

        var decimales = new DecimalesDeLaEmpresa(DecimalesDe("CDECIMALESUNIDADES"), DecimalesDe("CDECIMALESPRECIOVENTA"));
        if (ImportesDelDocumento.DiferenciaPorRedondeo(partidas, decimales) is { } redondeo)
        {
            return new ProblemaSdk(redondeo);
        }

        return null;
    }

    /// <summary>
    /// Asigna al movimiento recién dado de alta el precio y, en una sola edición, los impuestos y las observaciones. Lo usan la
    /// creación de la factura y el movimiento que se agrega después.
    /// </summary>
    /// <remarks>
    /// Nombres reales de los campos del movimiento (admMovimientos, consultados en la empresa de pruebas el 2026-11-12):
    /// CPORCENTAJEIMPUESTO1..3 y CPORCENTAJERETENCION1..2. «CPORCENTAJERETENCION» sin número y CPORCENTAJEIMPUESTO4 no existen
    /// (error 73). La retención de IVA va en CPORCENTAJERETENCION2. Sin editar y guardar el movimiento, Comercial ignora el
    /// porcentaje enviado y aplica el de su configuración; lo mismo pasa si no se le envía uno en cero (2026-12-13).
    /// </remarks>
    /// <param name="descripcion">Cómo se nombra el movimiento en el mensaje de error, por ejemplo «partida 2».</param>
    private ProblemaSdk? AsignarDatosAlMovimiento(NuevaPartida partida, string descripcion)
    {
        if (partida.Precio > 0)
        {
            var precio = partida.Precio.ToString(CultureInfo.InvariantCulture);
            var asignacion = traza.Llamar($"fSetDatoMovimiento('CPRECIO','{precio}')", () => SdkNative.fSetDatoMovimiento("CPRECIO", precio));
            if (asignacion != 0)
            {
                return Problema($"fSetDatoMovimiento(CPRECIO, {descripcion})", asignacion);
            }
        }

        return EditarMovimiento(DatosDelMovimiento.PorAsignar(partida), descripcion);
    }

    /// <summary>
    /// Edita el movimiento en el que está posicionado el SDK: <c>fEditarMovimiento</c>, un <c>fSetDatoMovimiento</c> por dato y
    /// <c>fGuardaMovimiento</c>. Si algo falla, descarta los cambios con <c>fCancelaCambiosMovimiento</c>.
    /// </summary>
    private ProblemaSdk? EditarMovimiento(IReadOnlyList<DatoDelMovimiento> datos, string descripcion)
    {
        if (datos.Count == 0)
        {
            return null;
        }

        var edicion = traza.Llamar("fEditarMovimiento()", SdkNative.fEditarMovimiento);
        if (edicion != 0)
        {
            return Problema($"fEditarMovimiento ({descripcion})", edicion);
        }

        foreach (var (campo, texto) in datos)
        {
            var asignacion = traza.Llamar($"fSetDatoMovimiento('{campo}','{texto}')", () => SdkNative.fSetDatoMovimiento(campo, texto));
            if (asignacion != 0)
            {
                traza.Llamar("fCancelaCambiosMovimiento()", SdkNative.fCancelaCambiosMovimiento);
                return Problema($"fSetDatoMovimiento({campo}, {descripcion})", asignacion);
            }
        }

        var guardado = traza.Llamar("fGuardaMovimiento()", SdkNative.fGuardaMovimiento);
        if (guardado != 0)
        {
            traza.Llamar("fCancelaCambiosMovimiento()", SdkNative.fCancelaCambiosMovimiento);
            return Problema($"fGuardaMovimiento ({descripcion})", guardado);
        }

        return null;
    }

    private ImportesGuardados LeerImportes() =>
        new(ImporteLeido("CNETO"), ImporteLeido("CIMPUESTO1"), ImporteLeido("CIMPUESTO2"), ImporteLeido("CRETENCION2"));

    private decimal? ImporteLeido(string campo)
    {
        var texto = Campo(campo);
        if (texto.Length == 0)
        {
            return null;
        }

        return Decimal(texto);
    }

    private void Cancelar() =>
        traza.Llamar("fCancelarModificacionDocumento()", SdkNative.fCancelarModificacionDocumento);

    /// <summary>La dirección de envío con ese CIDDIRECCION, solo si es del cliente; si no, <c>null</c>.</summary>
    private Direccion? DireccionEnvioDelCliente(string codigoCliente, int idDireccion)
    {
        var idCliente = new StringBuilder(64);
        var lectura = traza.Llamar(
            "fLeeDatoCteProv('CIDCLIENTEPROVEEDOR')",
            () => SdkNative.fLeeDatoCteProv("CIDCLIENTEPROVEEDOR", idCliente, idCliente.Capacity),
            valor: () => idCliente.ToString().Trim());
        if (lectura != 0)
        {
            return null;
        }

        var registro = DireccionesSdk.Posicionar(traza, codigoCliente, idDireccion);
        if (registro is null
            || registro.IdCatalogo != DireccionesSdk.Entero(idCliente.ToString().Trim())
            || registro.TipoCatalogo != DireccionesSdk.CatalogoClientes
            || registro.Datos.Tipo != DireccionesSdk.TipoEnvio)
        {
            return null;
        }

        return registro.Datos;
    }

    /// <summary>
    /// Copia la dirección de envío elegida al documento (admDomicilios con CTIPOCATALOGO 3): edita la que Comercial le haya
    /// puesto o, si no tiene, la da de alta. Un campo vacío que el SDK no acepte se deja como está.
    /// </summary>
    private (string Funcion, int Codigo) AsignarDireccionEnvio(int idDocumento, Direccion envio)
    {
        var busqueda = traza.Llamar(
            $"fBuscaDireccionDocumento({idDocumento},{DireccionesSdk.TipoEnvio})",
            () => SdkNative.fBuscaDireccionDocumento(idDocumento, (byte)DireccionesSdk.TipoEnvio));
        var campos = new List<(string Campo, string Valor)>();
        var funcion = "fEditaDireccion";
        var apertura = busqueda;
        if (busqueda == 0)
        {
            apertura = traza.Llamar("fEditaDireccion()", SdkNative.fEditaDireccion);
        }

        if (busqueda != 0)
        {
            funcion = "fInsertaDireccion";
            apertura = traza.Llamar("fInsertaDireccion()", SdkNative.fInsertaDireccion);
            campos.Add(("CIDCATALOGO", idDocumento.ToString(CultureInfo.InvariantCulture)));
            campos.Add(("CTIPOCATALOGO", DireccionesSdk.CatalogoDocumentos.ToString(CultureInfo.InvariantCulture)));
            campos.Add(("CTIPODIRECCION", DireccionesSdk.TipoEnvio.ToString(CultureInfo.InvariantCulture)));
        }

        if (apertura != 0)
        {
            return (funcion, apertura);
        }

        campos.AddRange(DireccionesSdk.TodosLosCampos(envio));
        foreach (var (campo, valor) in campos)
        {
            var asignacion = traza.Llamar($"fSetDatoDireccion('{campo}','{valor}')", () => SdkNative.fSetDatoDireccion(campo, valor));
            if (asignacion != 0 && valor.Length > 0)
            {
                traza.Llamar("fCancelarModificacionDireccion()", SdkNative.fCancelarModificacionDireccion);
                return ($"fSetDatoDireccion({campo})", asignacion);
            }
        }

        var guardado = traza.Llamar("fGuardaDireccion()", SdkNative.fGuardaDireccion);
        if (guardado != 0)
        {
            traza.Llamar("fCancelarModificacionDireccion()", SdkNative.fCancelarModificacionDireccion);
            return ("fGuardaDireccion", guardado);
        }

        return (string.Empty, 0);
    }

    private int? DecimalesDe(string campo)
    {
        var valor = new StringBuilder(64);
        int lectura;
        try
        {
            lectura = traza.Llamar(
                $"fLeeDatoParametros('{campo}')",
                () => SdkNative.fLeeDatoParametros(campo, valor, valor.Capacity),
                valor: () => valor.ToString().Trim());
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }

        var texto = valor.ToString().Trim();
        if (lectura != 0 || texto.Length == 0)
        {
            return null;
        }

        return (int)Decimal(texto);
    }

    private int MaximoMovimientosDelConcepto()
    {
        var valor = new StringBuilder(64);
        var lectura = traza.Llamar(
            $"fLeeDatoConceptoDocto('{CampoMaximoMovimientos}')",
            () => SdkNative.fLeeDatoConceptoDocto(CampoMaximoMovimientos, valor, valor.Capacity),
            valor: () => valor.ToString().Trim());
        if (lectura != 0)
        {
            return 0;
        }

        return (int)Decimal(valor.ToString().Trim());
    }

    private ResultadoCrearDocumento ErrorConDocumentoIncompleto(int idDocumento, string funcion, int codigo)
    {
        Cancelar();
        var situacionDelDocumento = CancelarDocumentoIncompleto(idDocumento);
        return new ResultadoCrearDocumento(
            TipoResultadoCrear.ErrorSdk,
            Mensaje: $"{funcion} = {codigo}: {SdkNative.Mensaje(codigo)} {situacionDelDocumento}",
            CodigoSdk: codigo);
    }

    private string CancelarDocumentoIncompleto(int idDocumento)
    {
        var busqueda = traza.Llamar($"fBuscarIdDocumento({idDocumento})", () => SdkNative.fBuscarIdDocumento(idDocumento));
        if (busqueda == SdkNative.NoEncontrado)
        {
            return "No quedó ningún documento en CONTPAQi Comercial.";
        }

        if (busqueda != 0)
        {
            return $"No se pudo revisar si quedó el documento {idDocumento} en CONTPAQi Comercial (fBuscarIdDocumento = {busqueda}); revíselo antes de reintentar.";
        }

        var concepto = Campo("CCODIGOCONCEPTO");
        var serie = Campo("CSERIEDOCUMENTO");
        var folio = ((long)Decimal(Campo("CFOLIO"))).ToString(CultureInfo.InvariantCulture);
        var descripcion = $"con folio {folio} (concepto {concepto}, serie {serie})";
        if (string.IsNullOrWhiteSpace(serie))
        {
            descripcion = $"con folio {folio} (concepto {concepto})";
        }

        var resultado = traza.Llamar($"fBuscarDocumento('{concepto}','{serie}','{folio}')", () => SdkNative.fBuscarDocumento(concepto, serie, folio));
        if (resultado == 0)
        {
            resultado = traza.Llamar("fCancelaDocumento()", SdkNative.fCancelaDocumento);
        }

        if (resultado == SdkNative.DocumentoSinEmitir)
        {
            return $"El documento {descripcion} quedó sin timbrar en CONTPAQi Comercial, que no permite cancelar lo que no se ha timbrado; elimínelo desde ahí.";
        }

        if (resultado != 0)
        {
            return $"El documento {descripcion} quedó incompleto y no se pudo cancelar ({resultado}: {SdkNative.Mensaje(resultado)}); cancélelo desde CONTPAQi Comercial.";
        }

        return $"El documento {descripcion} que alcanzó a crearse quedó cancelado en CONTPAQi Comercial, sin timbrar.";
    }

    private static ResultadoCrearDocumento Error(string funcion, int codigo) =>
        new(TipoResultadoCrear.ErrorSdk, Mensaje: $"{funcion} = {codigo}: {SdkNative.Mensaje(codigo)}", CodigoSdk: codigo);

    private static ResultadoCrearDocumento Invalido(string mensaje, int codigo) =>
        new(TipoResultadoCrear.Invalido, Mensaje: mensaje, CodigoSdk: codigo);

    /// <summary>Lee el documento en el que está posicionado el SDK.</summary>
    private Documento Leer()
    {
        // Primero todos los campos del documento; las consultas del UUID y del cliente pueden mover el cursor del SDK.
        var serie = Campo("CSERIEDOCUMENTO");
        var referencia = Campo("CREFERENCIA");
        var id = Entero(Campo("CIDDOCUMENTO"));
        var concepto = Campo("CCODIGOCONCEPTO");
        var folio = (long)Decimal(Campo("CFOLIO"));
        var fecha = Campo("CFECHA");
        var neto = Decimal(Campo("CNETO"));
        var total = Decimal(Campo("CTOTAL"));
        var cancelado = Entero(Campo("CCANCELADO")) != 0;
        var idCliente = Entero(Campo("CIDCLIENTEPROVEEDOR"));
        var idMoneda = Entero(Campo("CIDMONEDA"));
        var tipoCambio = Decimal(Campo("CTIPOCAMBIO"));
        var metodoPago = MetodoDe(Campo(CampoParcialidades));
        var textoPendiente = Campo("CPENDIENTE");
        decimal? pendiente = null;
        if (textoPendiente.Length > 0)
        {
            pendiente = Decimal(textoPendiente);
        }

        var formaPago = Campo(CampoFormaPago);
        var observaciones = Campo(CampoObservacionesDelDocumento);

        // fLeeDatoDocumento no tiene CUUIDCFDI ni CCODIGOCLIENTE (error 73): el UUID sale de fDocumentoUUID,
        // y el código del cliente de su id.
        var uuid = UuidDe(concepto, serie, folio);
        var cliente = CodigoDeCliente(idCliente);
        return new Documento(
            Id: id,
            Concepto: concepto,
            Serie: string.IsNullOrWhiteSpace(serie) ? null : serie,
            Folio: folio,
            Fecha: fecha,
            ClienteCodigo: cliente,
            Referencia: string.IsNullOrWhiteSpace(referencia) ? null : referencia,
            Neto: neto,
            Total: total,
            Cancelado: cancelado,
            Uuid: string.IsNullOrWhiteSpace(uuid) ? null : uuid,
            IdMoneda: idMoneda,
            TipoCambio: tipoCambio,
            MetodoPago: metodoPago,
            Pendiente: pendiente,
            FormaPago: TextoOpcional(formaPago),
            Observaciones: TextoOpcional(observaciones));
    }

    private static string? TextoOpcional(string texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return null;
        }

        return texto;
    }

    /// <summary>UUID del CFDI con <c>fDocumentoUUID</c>; vacío si el documento no está timbrado.</summary>
    private string UuidDe(string concepto, string serie, long folio)
    {
        var c = new StringBuilder(concepto, 64);
        var s = new StringBuilder(serie, 64);
        var u = new StringBuilder(128);
        var r = traza.Llamar(
            $"fDocumentoUUID('{concepto}','{serie}',{folio})",
            () => SdkNative.fDocumentoUUID(c, s, folio, u),
            valor: () => u.ToString().Trim());
        return r == 0 ? u.ToString().Trim() : string.Empty;
    }

    private string CodigoDeCliente(int idCliente)
    {
        if (idCliente <= 0)
        {
            return string.Empty;
        }

        var r = traza.Llamar($"fBuscaIdCteProv({idCliente})", () => SdkNative.fBuscaIdCteProv(idCliente));
        if (r != 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(128);
        var l = traza.Llamar(
            "fLeeDatoCteProv('CCODIGOCLIENTE')",
            () => SdkNative.fLeeDatoCteProv("CCODIGOCLIENTE", sb, sb.Capacity),
            valor: () => sb.ToString().Trim());
        return l == 0 ? sb.ToString().Trim() : string.Empty;
    }

    private string Campo(string campo)
    {
        var sb = new StringBuilder(512);
        var r = traza.Llamar(
            $"fLeeDatoDocumento('{campo}')",
            () => SdkNative.fLeeDatoDocumento(campo, sb, sb.Capacity),
            valor: () => sb.ToString().Trim());
        return r == 0 ? sb.ToString().Trim() : string.Empty;
    }

    private static int Entero(string texto) =>
        int.TryParse(texto, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static decimal Decimal(string texto) =>
        decimal.TryParse(texto, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : 0m;
}
