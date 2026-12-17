using System.Globalization;
using System.Text;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Integration.Contpaqi.Native;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>
/// Edición de facturas sin timbrar: consultar, agregar, cambiar y quitar movimientos; cambiar los datos generales y borrar la
/// factura. El servicio ya comprobó que la factura existe y que no está timbrada ni cancelada.
/// </summary>
public sealed partial class DocumentoGatewayContpaqi
{
    private const string CampoObservacionesDelDocumento = "COBSERVACIONES";
    private const string CampoUnidadesCapturadas = "CUNIDADESCAPTURADAS";

    public Task<IReadOnlyList<Movimiento>> ListarMovimientosAsync(Documento documento, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => ListarMovimientos(documento.Id)));

    public Task<ResultadoEdicion> AgregarMovimientoAsync(Documento documento, NuevaPartida movimiento, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => AgregarMovimiento(documento, movimiento)));

    public Task<ResultadoEdicion> ActualizarMovimientoAsync(Documento documento, int idMovimiento, CambiosMovimiento cambios, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => ActualizarMovimiento(documento, idMovimiento, cambios)));

    public Task<ResultadoEdicion> EliminarMovimientoAsync(Documento documento, int idMovimiento, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => EliminarMovimiento(documento, idMovimiento)));

    public Task<ResultadoEdicion> ActualizarAsync(Documento documento, CambiosDocumento cambios, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => ActualizarDocumento(documento, cambios)));

    public Task<ResultadoEdicion> EliminarAsync(Documento documento, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => EliminarDocumento(documento)));

    /// <summary>
    /// <c>fSetFiltroMovimiento</c> con el id del documento, recorrido con <c>fPosPrimerMovimiento</c> y
    /// <c>fPosSiguienteMovimiento</c> y, siempre, <c>fCancelaFiltroMovimiento</c>. Los códigos de producto se leen al final,
    /// porque <c>fBuscaIdProducto</c> no debe mover el recorrido.
    /// </summary>
    private IReadOnlyList<Movimiento> ListarMovimientos(int idDocumento)
    {
        IReadOnlyList<MovimientoLeido> leidos = [];
        try
        {
            var filtro = traza.Llamar($"fSetFiltroMovimiento({idDocumento})", () => SdkNative.fSetFiltroMovimiento(idDocumento));
            if (filtro != 0)
            {
                throw new InvalidOperationException($"fSetFiltroMovimiento = {filtro}: {SdkNative.Mensaje(filtro)}");
            }

            traza.Llamar(
                $"recorrer movimientos del documento {idDocumento} (fPosPrimerMovimiento/fPosSiguienteMovimiento)",
                () =>
                {
                    leidos = RecorridoDeMovimientos.DelDocumento(
                        idDocumento,
                        SdkNative.fPosPrimerMovimiento,
                        SdkNative.fPosSiguienteMovimiento,
                        SdkNative.fPosMovimientoEOF,
                        LeerMovimientoSinTraza);
                    return 0;
                },
                valor: () => $"{leidos.Count} movimientos");
        }
        finally
        {
            traza.Llamar("fCancelaFiltroMovimiento()", SdkNative.fCancelaFiltroMovimiento);
        }

        var codigos = new Dictionary<int, string>();
        foreach (var idProducto in leidos.Select(leido => leido.IdProducto).Distinct())
        {
            codigos[idProducto] = CodigoDeProducto(idProducto);
        }

        return leidos.Select(leido => leido.Movimiento with { ProductoCodigo = codigos[leido.IdProducto] }).ToList();
    }

    /// <summary>
    /// Revisa el producto, el concepto, los decimales de la empresa y el máximo de movimientos como al crear; luego
    /// <c>fBuscarIdDocumento</c>, <c>fAltaMovimiento</c> y los mismos datos que en la creación. Si falla después del alta, quita
    /// el movimiento con <c>fBorraMovimiento</c> para no dejarlo a medias.
    /// </summary>
    private ResultadoEdicion AgregarMovimiento(Documento documento, NuevaPartida partida)
    {
        var existentes = ListarMovimientos(documento.Id);
        var problemaDeLaPartida = RevisarProductos([partida]) ?? RevisarImportesEnElConcepto([partida], documento.Concepto);
        if (problemaDeLaPartida is not null)
        {
            return new ResultadoEdicion(TipoResultadoDocumento.Invalido, Mensaje: problemaDeLaPartida.Mensaje, CodigoSdk: problemaDeLaPartida.Codigo);
        }

        var maximoMovimientos = MaximoMovimientosDelConcepto();
        if (maximoMovimientos > 0 && existentes.Count + 1 > maximoMovimientos)
        {
            return new ResultadoEdicion(
                TipoResultadoDocumento.Invalido,
                Mensaje: $"El concepto {documento.Concepto} admite hasta {maximoMovimientos} movimientos por documento y la factura ya tiene {existentes.Count}. Cree otra factura o aumente el número máximo de movimientos del concepto en CONTPAQi Comercial.");
        }

        var ubicacion = UbicarDocumento(documento);
        if (ubicacion is not null)
        {
            return ubicacion;
        }

        var estructura = new TMovimiento
        {
            aCodProdSer = partida.ProductoCodigo,
            aUnidades = (double)partida.Unidades,
            aPrecio = (double)partida.Precio,
            aCodAlmacen = partida.Almacen ?? string.Empty,
        };
        var idMovimiento = 0;
        var alta = traza.Llamar(
            $"fAltaMovimiento(doc={documento.Id},'{partida.ProductoCodigo}',x{partida.Unidades})",
            () => SdkNative.fAltaMovimiento(documento.Id, ref idMovimiento, ref estructura));
        if (alta != 0)
        {
            return ErrorDeEdicion(Problema("fAltaMovimiento", alta));
        }

        var problemaDelMovimiento = AsignarDatosAlMovimiento(partida, "movimiento nuevo");
        if (problemaDelMovimiento is not null)
        {
            var situacion = QuitarMovimientoIncompleto(documento.Id, idMovimiento);
            return ErrorDeEdicion(problemaDelMovimiento with { Mensaje = $"{problemaDelMovimiento.Mensaje} {situacion}" });
        }

        return new ResultadoEdicion(TipoResultadoDocumento.Hecho, documento, MovimientoGuardado(idMovimiento));
    }

    private string QuitarMovimientoIncompleto(int idDocumento, int idMovimiento)
    {
        var borrado = traza.Llamar($"fBorraMovimiento({idDocumento},{idMovimiento})", () => SdkNative.fBorraMovimiento(idDocumento, idMovimiento));
        if (borrado != 0)
        {
            return $"El movimiento {idMovimiento} quedó incompleto en la factura y no se pudo quitar ({borrado}: {SdkNative.Mensaje(borrado)}); elimínelo antes de reintentar.";
        }

        return "El movimiento no se agregó.";
    }

    /// <summary>
    /// <c>fBuscarIdMovimiento</c>, comprueba que sea de la factura, revisa los impuestos del concepto y los decimales con el
    /// resultado del cambio, y edita solo los campos que se piden. El producto no se cambia. Las unidades se asignan también en
    /// CUNIDADESCAPTURADAS, de donde Comercial recalcula CUNIDADES al guardar; al final se compara lo guardado con lo pedido.
    /// </summary>
    private ResultadoEdicion ActualizarMovimiento(Documento documento, int idMovimiento, CambiosMovimiento cambios)
    {
        var ubicacion = UbicarMovimiento(documento, idMovimiento);
        if (ubicacion is not null)
        {
            return ubicacion;
        }

        var resultante = new NuevaPartida(
            string.Empty,
            cambios.Unidades ?? Decimal(CampoDelMovimiento("CUNIDADES")),
            cambios.Precio ?? Decimal(CampoDelMovimiento("CPRECIO")),
            null,
            cambios.IvaPorcentaje,
            cambios.RetencionIvaPorcentaje,
            cambios.IepsPorcentaje,
            cambios.Observaciones);
        var problemaDelCambio = RevisarImportesEnElConcepto([resultante], documento.Concepto);
        if (problemaDelCambio is not null)
        {
            return new ResultadoEdicion(TipoResultadoDocumento.Invalido, Mensaje: problemaDelCambio.Mensaje, CodigoSdk: problemaDelCambio.Codigo);
        }

        ubicacion = UbicarMovimiento(documento, idMovimiento);
        if (ubicacion is not null)
        {
            return ubicacion;
        }

        var datos = new List<DatoDelMovimiento>();
        if (cambios.Unidades is { } unidades)
        {
            var textoUnidades = unidades.ToString(CultureInfo.InvariantCulture);
            datos.Add(new DatoDelMovimiento(CampoUnidadesCapturadas, textoUnidades));
            datos.Add(new DatoDelMovimiento("CUNIDADES", textoUnidades));
        }

        if (cambios.Precio is { } precio)
        {
            datos.Add(new DatoDelMovimiento("CPRECIO", precio.ToString(CultureInfo.InvariantCulture)));
        }

        datos.AddRange(DatosDelMovimiento.PorAsignar(resultante));
        var problemaDeLaEdicion = EditarMovimiento(datos, $"movimiento {idMovimiento}");
        if (problemaDeLaEdicion is not null)
        {
            return ErrorDeEdicion(problemaDeLaEdicion);
        }

        var guardado = MovimientoGuardado(idMovimiento);
        if (guardado is null)
        {
            return new ResultadoEdicion(TipoResultadoDocumento.Hecho, documento);
        }

        var sinAplicar = CambiosSinAplicar.Revisar(cambios, guardado);
        if (sinAplicar is not null)
        {
            return new ResultadoEdicion(TipoResultadoDocumento.ErrorSdk, documento, guardado, sinAplicar);
        }

        return new ResultadoEdicion(TipoResultadoDocumento.Hecho, documento, guardado);
    }

    /// <summary><c>fBuscarIdMovimiento</c>, comprueba que sea de la factura y <c>fBorraMovimiento</c>.</summary>
    private ResultadoEdicion EliminarMovimiento(Documento documento, int idMovimiento)
    {
        var ubicacion = UbicarMovimiento(documento, idMovimiento);
        if (ubicacion is not null)
        {
            return ubicacion;
        }

        var borrado = traza.Llamar($"fBorraMovimiento({documento.Id},{idMovimiento})", () => SdkNative.fBorraMovimiento(documento.Id, idMovimiento));
        if (borrado != 0)
        {
            return ErrorDeEdicion(Problema("fBorraMovimiento", borrado));
        }

        return new ResultadoEdicion(TipoResultadoDocumento.Hecho, documento);
    }

    /// <summary>
    /// <c>fBuscarIdDocumento</c>, <c>fEditarDocumento</c>, un <c>fSetDatoDocumento</c> por cada dato pedido y
    /// <c>fGuardaDocumento</c>. Si algo falla, <c>fCancelarModificacionDocumento</c>.
    /// </summary>
    private ResultadoEdicion ActualizarDocumento(Documento documento, CambiosDocumento cambios)
    {
        var ubicacion = UbicarDocumento(documento);
        if (ubicacion is not null)
        {
            return ubicacion;
        }

        var edicion = traza.Llamar("fEditarDocumento()", SdkNative.fEditarDocumento);
        if (edicion != 0)
        {
            return ErrorDeEdicion(Problema("fEditarDocumento", edicion));
        }

        foreach (var (campo, valor) in DatosDelDocumento(cambios))
        {
            var asignacion = traza.Llamar($"fSetDatoDocumento('{campo}','{valor}')", () => SdkNative.fSetDatoDocumento(campo, valor));
            if (asignacion != 0)
            {
                Cancelar();
                return ErrorDeEdicion(Problema($"fSetDatoDocumento({campo})", asignacion));
            }
        }

        var guardado = traza.Llamar("fGuardaDocumento()", SdkNative.fGuardaDocumento);
        if (guardado != 0)
        {
            Cancelar();
            return ErrorDeEdicion(Problema("fGuardaDocumento", guardado));
        }

        return new ResultadoEdicion(TipoResultadoDocumento.Hecho, documento);
    }

    private static List<(string Campo, string Valor)> DatosDelDocumento(CambiosDocumento cambios)
    {
        var datos = new List<(string Campo, string Valor)>();
        if (cambios.Referencia is { } referencia)
        {
            datos.Add(("CREFERENCIA", referencia));
        }

        if (cambios.Fecha is { } fecha)
        {
            datos.Add(("CFECHA", fecha.ToString(FormatoFecha, CultureInfo.InvariantCulture)));
        }

        if (cambios.FormaPago is { } formaPago)
        {
            datos.Add((CampoFormaPago, formaPago));
        }

        if (cambios.MetodoPago is { } metodoPago)
        {
            datos.Add((CampoParcialidades, ParcialidadesDe(metodoPago)));
        }

        if (cambios.Observaciones is { } observaciones)
        {
            datos.Add((CampoObservacionesDelDocumento, observaciones));
        }

        return datos;
    }

    /// <summary><c>fBuscarIdDocumento</c> y <c>fBorraDocumento</c>.</summary>
    private ResultadoEdicion EliminarDocumento(Documento documento)
    {
        var ubicacion = UbicarDocumento(documento);
        if (ubicacion is not null)
        {
            return ubicacion;
        }

        var borrado = traza.Llamar("fBorraDocumento()", SdkNative.fBorraDocumento);
        if (borrado != 0)
        {
            return ErrorDeEdicion(Problema("fBorraDocumento", borrado));
        }

        return new ResultadoEdicion(TipoResultadoDocumento.Hecho, documento);
    }

    /// <summary>Posiciona el SDK en la factura; <c>null</c> si lo logró, o el resultado que se responde si no.</summary>
    private ResultadoEdicion? UbicarDocumento(Documento documento)
    {
        var busqueda = traza.Llamar($"fBuscarIdDocumento({documento.Id})", () => SdkNative.fBuscarIdDocumento(documento.Id));
        if (busqueda == SdkNative.NoEncontrado)
        {
            return new ResultadoEdicion(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {Descripcion(documento)}.");
        }

        if (busqueda != 0)
        {
            return ErrorDeEdicion(Problema("fBuscarIdDocumento", busqueda));
        }

        return null;
    }

    /// <summary>
    /// Posiciona el SDK en el movimiento y comprueba que sea de la factura; <c>null</c> si lo es, o el resultado que se responde
    /// si no.
    /// </summary>
    private ResultadoEdicion? UbicarMovimiento(Documento documento, int idMovimiento)
    {
        var busqueda = traza.Llamar($"fBuscarIdMovimiento({idMovimiento})", () => SdkNative.fBuscarIdMovimiento(idMovimiento));
        if (busqueda == SdkNative.NoEncontrado)
        {
            return MovimientoAjeno(documento, idMovimiento);
        }

        if (busqueda != 0)
        {
            return ErrorDeEdicion(Problema("fBuscarIdMovimiento", busqueda));
        }

        if (Entero(CampoDelMovimiento("CIDDOCUMENTO")) != documento.Id)
        {
            return MovimientoAjeno(documento, idMovimiento);
        }

        return null;
    }

    /// <summary>El movimiento como quedó guardado, con el código de su producto; <c>null</c> si no se pudo volver a leer.</summary>
    private Movimiento? MovimientoGuardado(int idMovimiento)
    {
        var busqueda = traza.Llamar($"fBuscarIdMovimiento({idMovimiento})", () => SdkNative.fBuscarIdMovimiento(idMovimiento));
        if (busqueda != 0)
        {
            return null;
        }

        var leido = RecorridoDeMovimientos.Leido(CampoDelMovimiento);
        return leido.Movimiento with { ProductoCodigo = CodigoDeProducto(leido.IdProducto) };
    }

    private string CodigoDeProducto(int idProducto)
    {
        if (idProducto <= 0)
        {
            return string.Empty;
        }

        var busqueda = traza.Llamar($"fBuscaIdProducto({idProducto})", () => SdkNative.fBuscaIdProducto(idProducto));
        if (busqueda != 0)
        {
            return string.Empty;
        }

        var codigo = new StringBuilder(128);
        var lectura = traza.Llamar(
            "fLeeDatoProducto('CCODIGOPRODUCTO')",
            () => SdkNative.fLeeDatoProducto("CCODIGOPRODUCTO", codigo, codigo.Capacity),
            valor: () => codigo.ToString().Trim());
        if (lectura != 0)
        {
            return string.Empty;
        }

        return codigo.ToString().Trim();
    }

    private string CampoDelMovimiento(string campo)
    {
        var valor = new StringBuilder(1024);
        var lectura = traza.Llamar(
            $"fLeeDatoMovimiento('{campo}')",
            () => SdkNative.fLeeDatoMovimiento(campo, valor, valor.Capacity),
            valor: () => valor.ToString().Trim());
        if (lectura != 0)
        {
            return string.Empty;
        }

        return valor.ToString().Trim();
    }

    private static string LeerMovimientoSinTraza(string campo)
    {
        var valor = new StringBuilder(1024);
        if (SdkNative.fLeeDatoMovimiento(campo, valor, valor.Capacity) != 0)
        {
            return string.Empty;
        }

        return valor.ToString().Trim();
    }

    private static ResultadoEdicion ErrorDeEdicion(ProblemaSdk problema) =>
        new(TipoResultadoDocumento.ErrorSdk, Mensaje: problema.Mensaje, CodigoSdk: problema.Codigo);

    private static ResultadoEdicion MovimientoAjeno(Documento documento, int idMovimiento) =>
        new(TipoResultadoDocumento.NoEncontrado, Mensaje: $"La factura {Descripcion(documento)} no tiene el movimiento {idMovimiento}.");

    private static string Descripcion(Documento documento)
    {
        if (string.IsNullOrWhiteSpace(documento.Serie))
        {
            return $"{documento.Concepto} {documento.Folio}";
        }

        return $"{documento.Concepto} {documento.Serie} {documento.Folio}";
    }
}
